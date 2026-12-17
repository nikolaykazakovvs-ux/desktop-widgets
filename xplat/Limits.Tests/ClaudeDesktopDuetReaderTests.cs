using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using DesktopWidgets.Limits.App;
using DesktopWidgets.Limits.Core;
using DesktopWidgets.Limits.Core.Claude;
using DesktopWidgets.Limits.Platform;
using Xunit;
using ZstdSharp;

namespace DesktopWidgets.Limits.Tests;

public class ClaudeDesktopDuetReaderTests
{
    const string UsageUrl = "https://claude.ai/api/organizations/01234567-0000-4000-a000-89abcdef0123/usage?fixture=true";
    const string Promotion = """
        {"state":"running_low","used_dollars":154.84,"limit_dollars":500,"remaining_dollars":345.16,
         "utilization":30.968,"resets_at":"2026-12-20T12:00:00Z","ends_at":"2026-12-30T12:00:00Z",
         "breakdown":{"rows":[{"key":"messages","percent":16},{"key":"morning_summary","percent":9},
                              {"key":"check_ins","percent":5},{"key":"canary-private","percent":1}]}}
        """;
    static readonly DateTime Now = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void OrdersSqlWalShardsAndLegacyProfilesByUsageTimeAndRejectsCorruption()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string first = Path.Combine(root.FullName, "one"), second = Path.Combine(root.FullName, "two");
            string key = "1/0/" + UsageUrl;
            byte[] Body(int used) => Encode("{\"maple_sundial\":" + Promotion.Replace("154.84", used.ToString()) + "}", "zstd");
            var reader = new ClaudeDesktopDuetReader(() => [first, second]);
            var newer = Now.AddMinutes(1);
            byte[] bad = Body(99);
            string wal = ClaudeSqlFixture.Write(first, 1,
                ClaudeSqlFixture.Row(1, Now, key, Body(42))
                + ClaudeSqlFixture.Row(2, newer, "", bad)
                + ClaudeSqlFixture.Row(3, newer, key.Replace("claude.ai/", "claude.ai.example/"), bad)
                + ClaudeSqlFixture.Row(4, newer, key, bad, gap: 1)
                + ClaudeSqlFixture.Row(5, newer, key, bad, gap: -1)
                + ClaudeSqlFixture.Row(6, newer, key, bad, doomed: 1)
                + ClaudeSqlFixture.Row(7, newer, key.Replace("/usage", "/usage/extra"), bad)
                + ClaudeSqlFixture.Row(8, newer, key, bad) + "UPDATE resources SET cache_key=cache_key||char(0)||'bad' WHERE res_id=8;"
                + ClaudeSqlFixture.Row(9, newer, key, bad) + "UPDATE blobs SET end=end+1 WHERE res_id=9 AND start>0;",
                wal: true);
            ClaudeSqlFixture.Write(first, 0, ClaudeSqlFixture.Row(1, Now.AddMinutes(-2), key, Body(2)));
            ClaudeSqlFixture.Write(second, 12, ClaudeSqlFixture.Row(1, Now.AddMinutes(-1), key, Body(3)));
            string legacy = Path.Combine(second, "Cache", "Cache_Data", "0000000000000001_0");
            WriteEntry(legacy, key, Body(4));
            File.SetLastWriteTimeUtc(legacy, Now.AddSeconds(-30));
            byte[] before = File.ReadAllBytes(wal + "-wal");
            Assert.Equal(42, reader.Read(Now)?.Used);
            Assert.Equal(before, File.ReadAllBytes(wal + "-wal"));
            Assert.False(File.Exists(wal + "-shm"));
            File.SetLastWriteTimeUtc(legacy, newer);
            Assert.Equal(4, reader.Read(Now)?.Used);
            File.Delete(wal + "-wal");
            File.SetLastWriteTimeUtc(legacy, Now.AddMinutes(-3));
            Assert.Equal(3, reader.Read(Now)?.Used);
            ClaudeSqlFixture.Write(first, 2, ClaudeSqlFixture.Row(1, newer, key, Encode("{\"promo_credits\":[]}", "gzip")));
            Assert.Null(reader.Read(Now));
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LockedSourceIsDistinctFromAnEmptyOrCorruptShard(bool lockWal)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var reader = new ClaudeDesktopDuetReader(() => [root.FullName]);
            string file = ClaudeSqlFixture.Write(root.FullName, 0, "INSERT INTO resources VALUES(1,1,0,'');", wal: true);
            using (File.Open(lockWal ? file + "-wal" : file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var locked = reader.ReadWithStatus(Now);
                Assert.True(locked.CacheLocked);
                Assert.Null(locked.Credit);
            }
            Assert.Equal(new ClaudeDuetReadResult(null), reader.ReadWithStatus(Now));
            File.WriteAllText(file, "corrupt");
            Assert.False(reader.ReadWithStatus(Now).CacheLocked);
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("raw", "")]
    [InlineData("zstd", "1/0/_dk_https://claude.ai https://claude.ai ")]
    [InlineData("br", "0/0/")]
    [InlineData("gzip", "")]
    public void ReadsOnlyUsageStreamWhileCacheFileIsOpen(string encoding, string cacheKeyPrefix)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string cache = Directory.CreateDirectory(Path.Combine(root.FullName, "Cache", "Cache_Data")).FullName;
            byte[] body = Encode("{\"maple_sundial\":" + Promotion + ",\"account_id\":\"canary-account\"}", encoding);
            string file = Path.Combine(cache, "0123456789abcdef_0");
            WriteEntry(file, cacheKeyPrefix + UsageUrl, body, keySha: encoding != "raw");
            string unrelated = Path.Combine(cache, "0123456789abcdef_1");
            WriteEntry(unrelated, UsageUrl, Encode("{\"maple_sundial\":" + Promotion.Replace("154.84", "230") + "}", "raw"));
            WriteEntry(Path.Combine(cache, "0123456789abcdff_0"), UsageUrl.Replace("/usage", "/profile"), body);
            using var writer = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            var reader = new ClaudeDesktopDuetReader(() => new[] { root.FullName });

            var credit = reader.Read(Now);
            Assert.NotNull(credit);
            Assert.Equal(ClaudeDuetState.RunningLow, credit.State);
            Assert.Equal(154.84, credit.Used);
            Assert.Equal(345.16, credit.Remaining);
            Assert.Equal(500, credit.Limit);
            Assert.Equal(30.968, credit.Utilization);
            Assert.Equal(Now.AddDays(7), credit.ResetsAt?.ToUniversalTime());
            Assert.Equal(Now.AddDays(17), credit.EndsAt?.ToUniversalTime());
            Assert.Equal(new[] { ClaudeDuetCategory.Messages, ClaudeDuetCategory.MorningBrief, ClaudeDuetCategory.CheckIns },
                credit.Parts.Select(p => p.Category));
            Assert.Null(reader.Read(Now.AddDays(8)));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void SkipsIncompleteEntriesAndDoesNotReviveAnExpiredLatestWindow()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string cache = Directory.CreateDirectory(Path.Combine(root.FullName, "Cache", "Cache_Data")).FullName;
            var reader = new ClaudeDesktopDuetReader(() => new[] { root.FullName });
            string old = Path.Combine(cache, "0123456789abcdef_0");
            WriteEntry(old, UsageUrl, Encode("{\"maple_sundial\":" + Promotion + "}", "raw"));
            File.SetLastWriteTimeUtc(old, Now.AddMinutes(-5));
            string latest = Path.Combine(cache, "0123456789abcdff_0");
            byte[] content = Encode("{\"maple_sundial\":" + Promotion.Replace("2026-12-20", "2026-12-12") + "}", "raw");
            WriteEntry(latest, UsageUrl, content);
            File.SetLastWriteTimeUtc(latest, Now);
            Assert.Null(reader.Read(Now));
            using (var file = File.OpenWrite(latest)) file.SetLength(file.Length - 10);
            Assert.Equal(154.84, reader.Read(Now)?.Used);
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("../other/")]
    [InlineData("../../other/organizations/")]
    public void RejectsUsageKeysWithUnexpectedNormalizedPath(string relativePath)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string cache = Directory.CreateDirectory(Path.Combine(root.FullName, "Cache", "Cache_Data")).FullName;
            string key = UsageUrl.Replace("/organizations/", "/organizations/" + relativePath);
            WriteEntry(Path.Combine(cache, "0123456789abcdef_0"), key, Encode("{\"maple_sundial\":" + Promotion + "}", "raw"));

            Assert.Null(new ClaudeDesktopDuetReader(() => new[] { root.FullName }).Read(Now));
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("maple_sundial")]
    [InlineData("kumquat_keel")]
    [InlineData("amber_ladder")]
    [InlineData("tangelo")]
    [InlineData("promo_credits")]
    public void ParsesCliPromotionVariantsAndDisplaysTheAllowlistedParts(string key)
    {
        string field = key == "promo_credits"
            ? "\"promo_credits\":[{\"key\":\"unrelated\",\"limit_dollars\":500},{\"id\":\"claude_duet\"," + Promotion[1..] + "]"
            : "\"" + key + "\":" + Promotion;
        var snap = new ServiceSnapshot { Id = "claude" };
        Assert.True(ClaudeParser.FillFromUsage(snap, Json.Parse("{\"rate_limits\":{\"seven_day\":{\"utilization\":25}," + field + "}}"), Now));
        Assert.Empty(snap.Extras);
        var duet = Assert.Single(snap.Bars, b => b.Chip == "Duet");
        Assert.Equal("duet", duet.DetailsKey);
        Assert.Equal("$154.84 / $500", duet.Value);
        Assert.Equal(30.968, duet.Used);
        Assert.Equal(new[] { "Сообщения", "Утренняя сводка", "Check-ins" }, duet.Parts.Select(p => p.Name));
        Assert.Equal(Now.AddDays(7), duet.ResetsAt?.ToUniversalTime());
        Assert.True(duet.Informational);
        Assert.Null(duet.Quota);
    }

    [Fact]
    public void UsesNewWindowsHistoryLocationBeforeLegacyCandidates()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string local = Path.Combine(root.FullName, "Local");
            string roaming = Path.Combine(root.FullName, "Roaming");
            string modern = Path.Combine(local, "Claude-Data", "claude_fixture", "plan-usage-history.json");
            string legacy = Path.Combine(local, "Packages", "Claude_fixture", "LocalCache", "Roaming", "Claude", "plan-usage-history.json");
            foreach (string path in new[] { modern, legacy })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, "{}");
            }
            File.SetLastWriteTimeUtc(modern, Now.AddDays(-1));
            File.SetLastWriteTimeUtc(legacy, Now);
            Assert.Equal(new[] { modern, legacy, Path.Combine(roaming, "Claude", "plan-usage-history.json") },
                AppPaths.WindowsClaudeHistoryCandidates(local, roaming));
            Assert.Equal(new[] { Path.GetDirectoryName(modern), Path.Combine(local, "Claude"),
                Path.GetDirectoryName(legacy), Path.Combine(roaming, "Claude") },
                ClaudeDesktopDuetReader.WindowsDesktopProfiles(local, roaming));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void ReadsDesktopOptInFromStateConfiguration()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var config = ServiceConfig.ClaudeDefaults();
            new StateStore(root.FullName).ApplyServiceSettings(config);
            Assert.False(config.AllowDesktopSession);
            File.WriteAllText(Path.Combine(root.FullName, "state.json"), """{"services":{"claude":{"allowDesktopSession":true}}}""");
            new StateStore(root.FullName).ApplyServiceSettings(config);
            Assert.True(config.AllowDesktopSession);
        }
        finally { root.Delete(recursive: true); }
    }

    static byte[] Encode(string text, string encoding)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        if (encoding == "raw") return bytes;
        if (encoding == "zstd")
        {
            using var compressor = new Compressor();
            return compressor.Wrap(bytes).ToArray();
        }
        using var output = new MemoryStream();
        using (Stream compressor = encoding == "br"
            ? new BrotliStream(output, CompressionLevel.Optimal, leaveOpen: true)
            : new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            compressor.Write(bytes);
        return output.ToArray();
    }

    static void WriteEntry(string path, string key, byte[] body, bool keySha = false)
    {
        byte[] keyBytes = Encoding.UTF8.GetBytes(key);
        byte[] metadata = "content-type: application/json\0set-cookie: canary-cookie"u8.ToArray();
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write(0xfcfb6d1ba7725c30UL);
        writer.Write(5);
        writer.Write(keyBytes.Length);
        writer.Write(0L);
        writer.Write(keyBytes);
        writer.Write(body);
        WriteEof(0, 0);
        writer.Write(metadata);
        if (keySha) writer.Write(System.Security.Cryptography.SHA256.HashData(keyBytes));
        WriteEof(keySha ? 2 : 0, metadata.Length);

        void WriteEof(int flags, int size)
        {
            writer.Write(0xf4fa6f45970d41d8UL);
            writer.Write(flags);
            writer.Write(0);
            writer.Write(size);
            writer.Write(0);
        }
    }
}
