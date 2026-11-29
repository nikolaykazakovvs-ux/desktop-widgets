using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopWidgets.Limits.Platform;

public sealed record ReleaseAsset(string Version, string Rid, string Name, string Url, string Sha256, long Size)
{
    public const string Repo = "https://github.com/nikolaykazakovvs-ux/desktop-widgets";
    public static string Download(string tag, string name) => $"{Repo}/releases/download/{tag}/{name}";
    public static bool IsHash(string value) => value?.Length == 64 && value.All(Uri.IsHexDigit);
    static readonly Regex Stable = new(@"\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z", RegexOptions.CultureInvariant);

    public static bool IsStable(string version) => version != null && Stable.IsMatch(version);

    // The feed publishes stable versions only. A stable version outranks its own prerelease.
    public static int Compare(string candidate, string current)
    {
        string core = current.Split('+')[0];
        var parts = core.Split('-', 2);
        if (!IsStable(candidate) || !IsStable(parts[0])) throw new InvalidDataException("Недопустимая версия.");
        string[] left = candidate.Split('.'), right = parts[0].Split('.');
        for (int i = 0; i < 3; i++)
        {
            int n = BigInteger.Parse(left[i], CultureInfo.InvariantCulture).CompareTo(BigInteger.Parse(right[i], CultureInfo.InvariantCulture));
            if (n != 0) return n;
        }
        return parts.Length == 2 ? 1 : 0;
    }

    public static ReleaseAsset Parse(string json, string rid, string expectedTag = null)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("product", out var product) || product.GetString() != "limits-xplat") return null;
        string version = root.GetProperty("version").GetString(), tag = root.GetProperty("tag").GetString();
        if (root.GetProperty("schemaVersion").GetInt32() != 1 || !IsStable(version) || tag != "v" + version ||
            (expectedTag != null && tag != expectedTag) || !root.GetProperty("publishedAt").TryGetDateTimeOffset(out _))
            throw new InvalidDataException("Некорректный манифест релиза.");
        if (!root.GetProperty("assets").TryGetProperty(rid, out var asset)) return null;
        string name = asset.GetProperty("name").GetString(), url = asset.GetProperty("url").GetString();
        string sha = asset.GetProperty("sha256").GetString();
        long size = asset.GetProperty("sizeBytes").GetInt64();
        if (name != $"Limits-{rid}.zip" || url != Download(tag, name) || size <= 0 || !IsHash(sha))
            throw new InvalidDataException("Некорректные сведения об архиве.");
        return new(version, rid, name, url, sha, size);
    }

    public static string Checksum(string sums, string name)
    {
        var entries = sums.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => Regex.Match(line, @"\A([0-9A-Fa-f]{64}) [ *](.+)\z")).ToList();
        var matches = entries.Where(m => m.Success && m.Groups[2].Value == name).ToList();
        if (entries.Any(m => !m.Success) || matches.Count != 1)
            throw new InvalidDataException("Некорректный SHA256SUMS.txt для " + name);
        return matches[0].Groups[1].Value;
    }
}

public sealed class ReleaseFeed(HttpClient client)
{
    public static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3), MaxResponseContentBufferSize = 8 << 20 };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DesktopWidgets-Limits-Updater/1");
        return http;
    }

    public async Task<string> OptionalText(string url, CancellationToken token)
    {
        using var response = await client.GetAsync(url, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
    }

    public async Task<ReleaseAsset> Find(string rid, string current, CancellationToken token)
    {
        string latest = await OptionalText(ReleaseAsset.Repo + "/releases/latest/download/release-manifest.json", token);
        var found = latest == null ? null : ReleaseAsset.Parse(latest, rid);
        if (found != null) return ReleaseAsset.Compare(found.Version, current) > 0 ? found : null;

        using var list = JsonDocument.Parse(await client.GetStringAsync(
            "https://api.github.com/repos/nikolaykazakovvs-ux/desktop-widgets/releases?per_page=100", token));
        var tags = new List<string>();
        foreach (var item in list.RootElement.EnumerateArray())
        {
            if (item.GetProperty("draft").GetBoolean() || item.GetProperty("prerelease").GetBoolean()) continue;
            string tag = item.GetProperty("tag_name").GetString();
            if (tag?.StartsWith('v') != true || !ReleaseAsset.IsStable(tag[1..]) || ReleaseAsset.Compare(tag[1..], current) <= 0) continue;
            if (item.GetProperty("assets").EnumerateArray().Any(a => a.GetProperty("name").GetString() == "release-manifest.json"))
                tags.Add(tag);
        }
        tags.Sort((a, b) => ReleaseAsset.Compare(b[1..], a[1..]));
        foreach (string tag in tags)
        {
            string json = await OptionalText(ReleaseAsset.Download(tag, "release-manifest.json"), token);
            if (json != null && ReleaseAsset.Parse(json, rid, tag) is {} match) return match;
        }
        return null;
    }
}
