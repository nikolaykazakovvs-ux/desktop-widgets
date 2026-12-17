using System;
using System.IO;
using System.Text;

namespace DesktopWidgets.Limits.Platform;

public sealed partial class ClaudeDesktopDuetReader
{
    const int MaxShardBytes = 128 * 1024 * 1024;

    static bool IsShard(string name) => name.StartsWith("sqldb", StringComparison.Ordinal)
        && name.Length > 5 && !name.AsSpan(5).ContainsAnyExceptInRange('0', '9');

    // Chromium SQLCacheWal3: the index and -shm contain no response bodies.
    // SQLite rebuilds its own -shm from the copied database and its committed WAL frames.
    static void ReadShard(FileInfo shard, Scan scan)
    {
        try
        {
            var temp = Directory.CreateTempSubdirectory("limits-duet-");
            try
            {
                string copy = Path.Combine(temp.FullName, shard.Name);
                if (!CopySource(shard.FullName, copy, scan, optional: false)
                    || !CopySource(shard.FullName + "-wal", copy + "-wal", scan, optional: true)) return;
                using var db = new CacheSqlite(copy);
                using var rows = db.Query("""
                    SELECT res_id, last_used, cache_key FROM resources
                    WHERE doomed = 0 AND typeof(cache_key) = 'text' AND typeof(last_used) = 'integer'
                      AND instr(cache_key, 'https://claude.ai/api/organizations/') > 0
                    ORDER BY last_used DESC
                    """);
                while (rows.Next())
                {
                    long micros = rows.Number(1);
                    if (micros <= 0 || micros > DateTime.MaxValue.ToFileTimeUtc() / 10) continue;
                    var time = DateTime.FromFileTimeUtc(micros * 10);
                    if (time <= scan.Latest) break;
                    if (!IsUsageKey(Encoding.UTF8.GetString(rows.Data(2, MaxKeyBytes)))) continue;
                    if (scan.Consider(time, ReadChunks(db, rows.Number(0)))) break;
                }
                scan.Readable = true;
            }
            finally { temp.Delete(recursive: true); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or TypeInitializationException or DllNotFoundException or EntryPointNotFoundException)
        {
            // A damaged shard or unavailable system SQLite must not hide other profiles or imply a lock.
        }
    }

    static bool CopySource(string source, string destination, Scan scan, bool optional)
    {
        FileStream input;
        try
        {
            if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0) return false;
            input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (FileNotFoundException) { return optional; }
        catch (DirectoryNotFoundException) { return false; }
        catch (Exception ex) when (IsLocked(ex))
        {
            scan.Locked = true;
            return false;
        }
        using (input)
        {
            long size = input.Length;
            if (size > MaxShardBytes || (!optional && size == 0)) return false;
            using var output = PrivateFile.CreateNew(destination);
            byte[] buffer = new byte[81920];
            while (output.Position < size)
            {
                int count;
                try { count = input.Read(buffer, 0, (int)Math.Min(size - output.Position, buffer.Length)); }
                catch (Exception ex) when (IsLocked(ex))
                {
                    scan.Locked = true;
                    return false;
                }
                if (count == 0) return false;
                output.Write(buffer, 0, count);
            }
            return input.Length == size;
        }
    }

    // Only sharing / byte-range lock violations or access denial allow a saved credit.
    // A missing file, disk error or failure writing the temporary copy is not a lock.
    static bool IsLocked(Exception ex) => ex is UnauthorizedAccessException
        || ex is IOException && (!OperatingSystem.IsWindows() || (ex.HResult & 0xffff) is 32 or 33);

    static byte[] ReadChunks(CacheSqlite db, long id)
    {
        using var chunks = db.Query(FormattableString.Invariant($"""
            SELECT CASE WHEN typeof(start)='integer' THEN start ELSE -1 END,
                   CASE WHEN typeof(end)='integer' THEN end ELSE -1 END,
                   CASE WHEN typeof(blob)='blob' THEN blob END
            FROM blobs WHERE res_id = {id} ORDER BY start
            """));
        using var body = new MemoryStream();
        while (chunks.Next())
        {
            long start = chunks.Number(0), end = chunks.Number(1);
            if (start != body.Length || end <= start || end > MaxBodyBytes) return null;
            var data = chunks.Data(2, MaxBodyBytes);
            if (data.Length != end - start) return null;
            body.Write(data);
        }
        return body.Length == 0 ? null : body.ToArray();
    }
}
