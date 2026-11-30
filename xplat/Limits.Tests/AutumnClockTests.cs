using System;
using System.IO;
using DesktopWidgets.Limits.Core;
using DesktopWidgets.Limits.Platform;
using Xunit;

namespace DesktopWidgets.Limits.Tests;

[CollectionDefinition(DisableParallelization = true)]
public sealed class LocalClockCollection { }

[Collection(typeof(LocalClockCollection))]
public sealed class AutumnClockTests
{
    [Fact]
    public void SnapshotAndLastGoodFollowUtcWhileTheLocalClockRunsBackwards()
    {
        // TZ is process-local on Unix. Windows resolves Local from the OS, which the test never edits.
        string saved = Environment.GetEnvironmentVariable("TZ");
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                Environment.SetEnvironmentVariable("TZ", "Europe/Kyiv");
                TimeZoneInfo.ClearCachedData();
            }
            var first = new DateTimeOffset(2026, 10, 25, 3, 59, 0, TimeSpan.FromHours(3));
            var second = new DateTimeOffset(2026, 10, 25, 3, 1, 0, TimeSpan.FromHours(2));
            if (OperatingSystem.IsWindows() && first.LocalDateTime <= second.LocalDateTime)
                Assert.Skip("Windows local zone has no autumn overlap at these instants. Unix CI runs this case under Europe/Kyiv.");
            Assert.True(first.LocalDateTime > second.LocalDateTime);
            Assert.True(first.UtcDateTime < second.UtcDateTime);

            static string Provider(string id, DateTimeOffset time)
            {
                var provider = QuotasProjection.EmptyProvider(id);
                provider["measured_at"] = provider["last_attempt_at"] = QuotasProjection.Stamp(time.UtcDateTime);
                return Json.Serialize(provider, false);
            }
            var snapshot = Json.Parse(QuotasProjection.Serialize([Provider("kimi", first), Provider("codex", second)],
                60000, "live", second.UtcDateTime));
            Assert.Equal("2026-10-25T01:01:00.000000Z", Json.Get(snapshot, "measured_at"));
            Assert.Equal(Json.Get(snapshot, "measured_at"), Json.Get(snapshot, "last_attempt_at"));

            var cache = new LastGoodQuotaCache(dir.FullName, new NullLog());
            var collected = new ServiceSnapshot { Id = "kimi", AccountScope = "test", LastAttemptAt = second.LocalDateTime, Status = SvcStatus.Ok };
            var quota = QuotaObservation.Create("kimi", "subscription.code", "five_hour", 18000, 12, null);
            quota.MeasuredAt = first.LocalDateTime;
            collected.Bars.Add(new LimitBar { Label = "fixture", Quota = quota });
            cache.Apply(collected);
            var failed = new ServiceSnapshot { Id = "kimi", AccountScope = "test", LastAttemptAt = second.LocalDateTime, Status = SvcStatus.Error };
            cache.Apply(failed);
            Assert.Equal(first.UtcDateTime, Assert.Single(failed.Bars).Quota.MeasuredAt);
        }
        finally
        {
            if (!OperatingSystem.IsWindows()) { Environment.SetEnvironmentVariable("TZ", saved); TimeZoneInfo.ClearCachedData(); }
            dir.Delete(true);
        }
    }
}
