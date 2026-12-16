using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using DesktopWidgets.Limits.Core;
using DesktopWidgets.Limits.Core.Claude;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace DesktopWidgets.Limits.Platform;

public sealed partial class ClaudeDesktopDuetReader : IClaudeDuetReader
{
    const ulong HeaderMagic = 0xfcfb6d1ba7725c30;
    const ulong FooterMagic = 0xf4fa6f45970d41d8;
    const int RecordSize = 24;
    const int MaxKeyBytes = 16 * 1024;
    const int MaxBodyBytes = 2 * 1024 * 1024;
    const int MaxEntryBytes = 2 * MaxBodyBytes;

    readonly Func<IEnumerable<string>> profiles;

    public ClaudeDesktopDuetReader() : this(DesktopProfiles) { }

    internal ClaudeDesktopDuetReader(Func<IEnumerable<string>> profiles) => this.profiles = profiles;

    public ClaudeDuetCredit Read(DateTime now) => ReadWithStatus(now).Credit;

    public ClaudeDuetReadResult ReadWithStatus(DateTime now)
    {
        var scan = new Scan();
        var entries = profiles().SelectMany(Entries).ToArray();
        foreach (var shard in entries.Where(f => IsShard(f.Name)))
            ReadShard(shard, scan);
        foreach (var entry in entries.Where(f => f.Name.EndsWith("_0", StringComparison.Ordinal))
            .OrderByDescending(file => file.LastWriteTimeUtc))
        {
            if (entry.LastWriteTimeUtc <= scan.Latest) break;
            try
            {
                using var file = new FileStream(entry.FullName, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
                if (scan.Consider(entry.LastWriteTimeUtc, ReadUsageBody(file))) break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A legacy file may be unrelated or concurrently replaced.
            }
        }
        var credit = scan.Credit?.IsExpired(now) == true ? null : scan.Credit;
        if (scan.Latest != default && (credit != null || !scan.Locked))
            return new(credit);
        return new(null, CacheLocked: scan.Locked, CacheRead: scan.Readable && !scan.Locked);
    }

    // Keep only the newest decoded usage response across all profiles and formats.
    // An explicit negative response also supersedes earlier credits.
    sealed class Scan
    {
        public DateTime Latest;
        public ClaudeDuetCredit Credit;
        public bool Locked, Readable;

        public bool Consider(DateTime time, byte[] body)
        {
            if (body == null) return false;
            try
            {
                if (Json.Obj(Decode(body)) is not { } usage) return false;
                ClaudeDuetCredit.TryRead(usage, out Credit);
                Latest = time;
                return true;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ZstdException or InvalidOperationException)
            {
                return false;
            }
        }
    }

    static IEnumerable<string> DesktopProfiles()
    {
        if (OperatingSystem.IsWindows())
            return WindowsDesktopProfiles(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        if (OperatingSystem.IsMacOS() && !string.IsNullOrEmpty(Os.Home))
        {
            string root = AppPaths.MacClaudeProfile(Os.Home);
            return new[] { root }.Concat(AppPaths.ClaudeDirectories(Path.Combine(root, "Partitions"), "claude_*"));
        }
        return Array.Empty<string>();
    }

    internal static IEnumerable<string> WindowsDesktopProfiles(string local, string roaming)
    {
        foreach (var path in AppPaths.WindowsClaudeProfiles(local)) yield return path;
        if (!string.IsNullOrEmpty(local)) yield return Path.Combine(local, "Claude");
        foreach (var path in AppPaths.WindowsClaudeMsixProfiles(local)) yield return path;
        if (!string.IsNullOrEmpty(roaming)) yield return Path.Combine(roaming, "Claude");
    }

    static FileInfo[] Entries(string profile)
    {
        try
        {
            return new DirectoryInfo(Path.Combine(profile, "Cache", "Cache_Data")).GetFiles("*",
                new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint })
                .Where(f => IsShard(f.Name) || f.Name.EndsWith("_0", StringComparison.Ordinal)).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<FileInfo>(); }
    }

    static byte[] ReadUsageBody(FileStream file)
    {
        long length = file.Length;
        if (length <= 3 * RecordSize || length > MaxEntryBytes) return null;
        Span<byte> record = stackalloc byte[RecordSize];
        file.ReadExactly(record);
        uint keyLength = BinaryPrimitives.ReadUInt32LittleEndian(record[12..]);
        if (BinaryPrimitives.ReadUInt64LittleEndian(record) != HeaderMagic || keyLength is 0 or > MaxKeyBytes
            || RecordSize + keyLength >= length) return null;
        var key = new byte[keyLength];
        file.ReadExactly(key);
        if (!IsUsageKey(Encoding.UTF8.GetString(key))) return null;

        // Chromium stores the body before the stream 1 footer. Seek past stream 0
        // (HTTP metadata) using the size in the final footer without reading it.
        long bodyStart = file.Position;
        file.Position = length - RecordSize;
        file.ReadExactly(record);
        if (BinaryPrimitives.ReadUInt64LittleEndian(record) != FooterMagic) return null;
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(record[8..]);
        uint metadataSize = BinaryPrimitives.ReadUInt32LittleEndian(record[16..]);
        long bodyEnd = length - 2 * RecordSize - metadataSize - ((flags & 2) != 0 ? 32 : 0);
        long size = bodyEnd - bodyStart;
        if (size is <= 0 or > MaxBodyBytes) return null;
        file.Position = bodyEnd;
        file.ReadExactly(record);
        if (BinaryPrimitives.ReadUInt64LittleEndian(record) != FooterMagic) return null;

        var body = new byte[size];
        file.Position = bodyStart;
        file.ReadExactly(body);
        return file.Length == length ? body : null;
    }

    static bool IsUsageKey(string key)
    {
        if (string.IsNullOrEmpty(key) || key.Any(char.IsControl) || key.Contains('\uFFFD')) return false;
        // Chromium can prefix the URL with network partition information.
        ReadOnlySpan<char> urlKey = key;
        if (urlKey.Length > 2 && urlKey[0] is '0' or '1' && urlKey[1] == '/')
        {
            urlKey = urlKey[2..];
            int endOfUploadId = urlKey.IndexOf('/');
            if (endOfUploadId < 1 || !long.TryParse(urlKey[..endOfUploadId], out _)) return false;
            urlKey = urlKey[(endOfUploadId + 1)..];
        }
        if (urlKey.StartsWith("_dk_", StringComparison.Ordinal))
        {
            int separator = urlKey.LastIndexOf(' ');
            if (separator < 0) return false;
            urlKey = urlKey[(separator + 1)..];
        }
        if (urlKey.Contains(' ') || urlKey.Contains('\\') || urlKey.Contains('#')
            || !urlKey.StartsWith("https://claude.ai/api/organizations/", StringComparison.Ordinal)
            || !Uri.TryCreate(urlKey.ToString(), UriKind.Absolute, out var url)) return false;
        string[] path = url.AbsolutePath.Split('/');
        int query = urlKey.IndexOf('?');
        var rawPath = query < 0 ? urlKey : urlKey[..query];
        return path.Length == 5 && rawPath.SequenceEqual("https://claude.ai" + url.AbsolutePath)
            && path[1] == "api" && path[2] == "organizations" && Guid.TryParseExact(path[3], "D", out _)
            && (path[4] == "usage" || path[4].StartsWith("usage_", StringComparison.Ordinal)
                || path[4].StartsWith("usage-", StringComparison.Ordinal));
    }

    static object Decode(byte[] body)
    {
        var bytes = body.AsSpan();
        if (bytes.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
        while (!bytes.IsEmpty && bytes[0] is 9 or 10 or 13 or 32) bytes = bytes[1..];
        if (!bytes.IsEmpty && bytes[0] == '{' && Json.TryParse(Encoding.UTF8.GetString(bytes)) is { } raw)
            return raw;

        using var input = new MemoryStream(body);
        using Stream decoder = body.AsSpan().StartsWith(new byte[] { 0x28, 0xb5, 0x2f, 0xfd }) ? OpenZstd(input)
            : body.AsSpan().StartsWith(new byte[] { 0x1f, 0x8b }) ? new GZipStream(input, CompressionMode.Decompress)
            : new BrotliStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = decoder.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (output.Length + count > MaxBodyBytes) return null;
            output.Write(buffer, 0, count);
        }
        var json = output.GetBuffer().AsSpan(0, (int)output.Length);
        if (json.StartsWith("\uFEFF"u8)) json = json[3..];
        return Json.TryParse(Encoding.UTF8.GetString(json));
    }

    static DecompressionStream OpenZstd(Stream input)
    {
        var decoder = new DecompressionStream(input);
        decoder.SetParameter(ZSTD_dParameter.ZSTD_d_windowLogMax, 23);
        return decoder;
    }
}
