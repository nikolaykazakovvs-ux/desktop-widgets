using System;
using System.Collections.Generic;
using System.IO;
using DesktopWidgets.Limits.Platform;
using DesktopWidgets.Limits.Core;
using DesktopWidgets.Limits.Core.Codex;
using DesktopWidgets.Limits.Providers;
using Xunit;

namespace DesktopWidgets.Limits.Tests
{
    public class CodexCollectorTests
    {
        const string Initialized = """{"id":1,"result":{}}""";
        const string SignedIn = """{"id":2,"result":{"account":{"type":"chatgpt","planType":"pro","email":"synthetic@example.test"},"requiresOpenaiAuth":true}}""";
        const string Weekly = """
            {"id":3,"result":{"rateLimitsByLimitId":{"codex":{"limitId":"codex","planType":"pro",
            "primary":{"usedPercent":4,"windowDurationMins":10080,"resetsAt":1893456000},"secondary":null}}}}
            """;
        static readonly DateTime Measured = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

        [Theory]
        [InlineData(0)]
        [InlineData(4)]
        public void UsesTheSameWeeklyObservationForCardAndSnapshot(int used)
        {
            string quotaReply = Weekly.Replace('\n', ' ').Replace("\"usedPercent\":4", "\"usedPercent\":" + used);
            var runner = new FakeRunner(Initialized, SignedIn, """{"method":"account/rateLimits/updated","params":{}}""", quotaReply);
            var clock = new Queue<DateTime>(new[] { Measured, Measured.AddSeconds(1) });
            var snap = new CodexCollector(runner, runner, clock.Dequeue).Collect(ServiceConfig.CodexDefaults(), 1);

            Assert.Equal(new[] { "initialize", "initialized", "account/read", "account/rateLimits/read", "account/usage/read" }, runner.Calls);
            Assert.True(runner.Disposed);
            Assert.Equal(SvcStatus.Ok, snap.Status);
            Assert.Equal("Pro", snap.Plan);
            Assert.Equal(Measured, snap.DataTime);
            Assert.Equal(Measured.AddSeconds(1), snap.LastAttemptAt);
            var bar = Assert.Single(snap.Bars);
            Assert.Equal(used, bar.Used);
            Assert.Equal("seven_day", bar.Quota.WindowId);
            Assert.Equal(Measured, bar.Quota.MeasuredAt);
            Assert.Equal(1893456000, new DateTimeOffset(bar.ResetsAt.Value).ToUnixTimeSeconds());

            object provider = Project(snap);
            object window = OnlyWindow(provider);
            Assert.Equal("ok", Json.Get(provider, "status"));
            Assert.Equal(used, Json.Num(Json.Get(window, "used_percent")));
            Assert.Equal(100 - used, Json.Num(Json.Get(window, "remaining_percent")));
            Assert.Equal(QuotasProjection.Stamp(Measured), Json.Get(window, "measured_at"));
            Assert.DoesNotContain("synthetic@example.test", Json.Serialize(provider, false));
        }

        [Theory]
        [InlineData("""{"account":null,"requiresOpenaiAuth":true}""", "нужен вход", "error")]
        [InlineData("""{"account":null,"requiresOpenaiAuth":false}""", "подписка недоступна", "unavailable")]
        [InlineData("""{"account":{"type":"apiKey"},"requiresOpenaiAuth":true}""", "подписка недоступна", "unavailable")]
        [InlineData("""{"account":null}""", "вход не проверен", "error")]
        public void StopsAfterConfirmedMissingSubscriptionOrUnconfirmedSignIn(string account, string status, string projected)
        {
            var runner = new FakeRunner(Initialized, $$"""{"id":2,"result":{{account}}}""");
            var snap = new CodexCollector(runner, runner, () => Measured).Collect(ServiceConfig.CodexDefaults(), 1);

            Assert.Equal(new[] { "initialize", "initialized", "account/read" }, runner.Calls);
            Assert.Equal(status, snap.StatusText);
            Assert.Empty(snap.Bars);
            Assert.Null(snap.DataTime);
            Assert.Equal(projected, Json.Get(Project(snap), "status"));
        }

        [Fact]
        public void MissingCliPublishesUnavailableWithoutOpeningAProcess()
        {
            var runner = new FakeRunner { Exe = null };
            var snap = new CodexCollector(runner, runner, () => Measured).Collect(ServiceConfig.CodexDefaults(), 1);

            Assert.False(snap.ForgetLastGood);
            Assert.False(runner.Started);
            Assert.Equal("нет CLI", snap.StatusText);
            Assert.Equal("unavailable", Json.Get(Project(snap), "status"));
            Assert.Equal(Measured, snap.LastAttemptAt);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void MissingUsageOrUnconfirmedTimeDoesNotPublishUsageAsMeasured(bool clockWentBack)
        {
            string quotaReply = clockWentBack ? Weekly : Weekly.Replace("\"usedPercent\":4", "\"usedPercent\":null");
            var runner = new FakeRunner(Initialized, SignedIn, quotaReply.Replace('\n', ' '));
            var completion = Measured.AddSeconds(clockWentBack ? -1 : 1);
            var clock = new Queue<DateTime>(new[] { Measured, completion });
            var snap = new CodexCollector(runner, runner, clock.Dequeue).Collect(ServiceConfig.CodexDefaults(), 1);

            Assert.True(snap.ObservationTimeUnknown);
            Assert.Null(snap.DataTime);
            Assert.Equal(clockWentBack ? "время неизвестно" : "нет значений", snap.StatusText);
            object provider = Project(snap);
            object window = OnlyWindow(provider);
            Assert.Equal("partial", Json.Get(provider, "status"));
            Assert.Equal("unknown", Json.Get(window, "status"));
            Assert.Null(Json.Get(window, "used_percent"));
            Assert.Null(Json.Get(window, "measured_at"));
        }

        [Fact]
        public void PublishesQuotaBeforeActivityAndKeepsBothTimestampsIndependent()
        {
            var runner = new FakeRunner(Initialized, SignedIn, WeeklyWithReset("""
                {"availableCount":2,"credits":[{"status":"available","expiresAt":1893456000,"title":"private-claim"},
                {"status":"redeemed","expiresAt":1850000000}]}
                """), """
                {"id":4,"result":{"summary":{"lifetimeTokens":123456789,"peakDailyTokens":null,
                "currentStreakDays":0,"longestStreakDays":64,"longestRunningTurnSec":54009},
                "dailyUsageBuckets":[{"startDate":"2025-12-30","tokens":400},{"startDate":"2026-01-01","tokens":0}]}}
                """);
            ServiceSnapshot quota = null;
            var clock = new Queue<DateTime>(new[] { Measured, Measured.AddSeconds(1), Measured.AddSeconds(2) });
            runner.BeforeWrite = message =>
            {
                if (Json.Get(message, "method") as string != "account/usage/read") return;
                Assert.NotNull(quota);
                Assert.Null(quota.Activity);
                Assert.Empty(Json.Obj(Json.Get(message, "params")));
            };
            var collector = new CodexCollector(runner, runner, clock.Dequeue);
            var full = collector.Collect(ServiceConfig.CodexDefaults(), 2, value => quota = value, null);

            Assert.Equal(full.LastAttemptAt, quota.LastAttemptAt);
            Assert.Equal(full.DataTime, quota.DataTime);
            Assert.InRange(runner.ActivityWait.Value, 1, 5000);
            Assert.Equal(2, full.Generation);
            Assert.Equal(Measured.AddSeconds(2), full.Activity.MeasuredAt);
            Assert.Equal(123456789L, full.Activity.LifetimeTokens);
            Assert.Null(full.Activity.PeakDailyTokens);
            Assert.Equal(0L, full.Activity.CurrentStreakDays);
            Assert.Equal(64L, full.Activity.LongestStreakDays);
            Assert.Equal(54009L, full.Activity.LongestRunningTurnSec);
            var days = full.Activity.LastWeek(Measured.Date);
            Assert.Equal(7, days.Count);
            Assert.Equal(400L, days[4].Tokens);
            Assert.Null(days[5].Tokens);
            Assert.Equal(0L, days[6].Tokens);
            var reset = Assert.Single(full.Extras);
            Assert.Equal("2", reset.Value);
            Assert.Contains("2030", reset.Detail);
            Assert.Null(reset.ExpiresAt);
            string projection = Json.Serialize(Project(full), false);
            Assert.Equal(Json.Serialize(Project(quota), false), projection);
            foreach (string privateValue in new[] { "123456789", "private-claim", "Бесплатный", "activity", "credits" })
                Assert.DoesNotContain(privateValue, projection);
        }

        [Fact]
        public void ActivityFailureFollowsSuccessfulQuotaAndMarksOnlyOlderActivityStale()
        {
            var previous = CodexTokenActivity.Parse(Json.Parse("""{"summary":{"lifetimeTokens":98}}"""), Measured.AddDays(-1));
            var runner = new FakeRunner(Initialized, SignedIn, Weekly, """{"id":4,"error":{"code":-32601,"message":"private-provider-error"}}""");
            ServiceSnapshot quota = null;
            var full = new CodexCollector(runner, runner, () => Measured).Collect(ServiceConfig.CodexDefaults(), 3, snapshot => quota = snapshot,
                new ServiceSnapshot { AccountScope = ProviderAccount.Codex(Json.Get(Json.Parse(SignedIn), "result.account")), Activity = previous });

            Assert.Equal(SvcStatus.Ok, full.Status);
            Assert.Same(previous, quota.Activity);
            Assert.False(previous.Stale);
            Assert.True(full.Activity.Stale);
            Assert.Equal(previous.MeasuredAt, full.Activity.MeasuredAt);
            Assert.Equal(98L, full.Activity.LifetimeTokens);
            Assert.Equal(full.DataTime, quota.DataTime);
            Assert.Equal(full.LastAttemptAt, quota.LastAttemptAt);
            Assert.Empty(runner.Logs);
        }

        [Theory]
        [InlineData("null", null)]
        [InlineData("{\"credits\":[{\"status\":\"available\"}]}", "1")]
        [InlineData("{\"availableCount\":0,\"credits\":[{\"status\":\"available\",\"expiresAt\":1893456000}]}", null)]
        [InlineData("{\"availableCount\":1,\"credits\":null}", "1")]
        public void ResetCountIsAuthoritativeAndExpiryCanBeUnknown(string allowance, string value)
        {
            var runner = new FakeRunner(Initialized, SignedIn, WeeklyWithReset(allowance));
            var snap = new CodexCollector(runner, runner, () => Measured).Collect(ServiceConfig.CodexDefaults(), 1);

            if (value == null) Assert.Empty(snap.Extras);
            else
            {
                var extra = Assert.Single(snap.Extras);
                Assert.Equal(value, extra.Value);
                Assert.Null(extra.Detail);
                Assert.Null(extra.ExpiresAt);
            }
        }

        [Fact]
        public void VerifiedAccountCanRestoreUnexpiredWindowsAcrossRestartButLogoutClearsThem()
        {
            string current = SignedIn;
            string failure = """{"id":3,"error":{"message":"test"}}""";
            ServiceSnapshot Read(string reply, DateTime time)
            {
                var runner = new FakeRunner(Initialized, current, reply);
                return new CodexCollector(runner, runner, () => time).Collect(ServiceConfig.CodexDefaults(), 1);
            }
            var dir = Directory.CreateTempSubdirectory("limits-last-good-");
            try
            {
                var fresh = Read(Weekly, Measured);
                var log = new FakeRunner();
                new LastGoodQuotaCache(dir.FullName, log).Apply(fresh);
                var file = Assert.Single(dir.GetFiles());
                Assert.DoesNotContain("synthetic@example.test", File.ReadAllText(file.FullName));
                if (!OperatingSystem.IsWindows())
                    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file.FullName));
                var cache = new LastGoodQuotaCache(dir.FullName, log);
                var failed = Read(failure, Measured.AddHours(1));
                cache.Apply(failed);
                Assert.Equal(SvcStatus.Stale, failed.Status);
                Assert.Equal(Measured, failed.DataTime);
                Assert.Equal(4, Assert.Single(failed.Bars).Used);
                Assert.Equal("partial", Json.Get(Project(failed), "status"));
                Assert.Equal("collection_failed", Json.Get(Project(failed), "reason"));
                Assert.Equal(QuotasProjection.Stamp(Measured), Json.Get(Project(failed), "measured_at"));
                var expired = Read(failure, Measured.AddDays(8));
                cache.Apply(expired);
                Assert.Empty(expired.Bars);
                current = SignedIn.Replace("synthetic@", "different@");
                var other = Read(failure, Measured.AddHours(1));
                cache.Apply(other);
                Assert.Empty(other.Bars);
                current = SignedIn.Replace("pro", "team");
                var ambiguous = Read(failure, Measured.AddHours(1));
                Assert.Null(ambiguous.AccountScope);
                cache.Apply(ambiguous);
                Assert.Empty(ambiguous.Bars);
                current = """{"id":2,"result":{"account":null,"requiresOpenaiAuth":true}}""";
                var loggedOut = Read(failure, Measured.AddHours(1));
                Assert.Equal("codex-login", loggedOut.ActionId);
                cache.Apply(loggedOut);
                Assert.Empty(dir.GetFiles());
                Assert.Empty(loggedOut.Bars);
            }
            finally { dir.Delete(true); }
        }

        [Fact]
        public void PersistedBalanceHistoryResumesOnlyForTheVerifiedAccount()
        {
            var directory = Directory.CreateTempSubdirectory("limits-credits-");
            try
            {
                var store = new LastGoodQuotaCache(directory.FullName, new FakeRunner());
                ServiceSnapshot Read(string account, DateTime at, int balance)
                {
                    var reply = Json.Parse(Weekly);
                    Json.Obj(Json.Get(reply, "result.rateLimitsByLimitId.codex"))["credits"] = new Dictionary<string, object>
                        { ["hasCredits"] = true, ["balance"] = balance };
                    var runner = new FakeRunner(Initialized, account, Json.Serialize(reply, false));
                    var collector = new CodexCollector(runner, runner, () => at, store.ReadCodexCreditHistory);
                    return collector.Collect(ServiceConfig.CodexDefaults(), 1);
                }

                var first = Read(SignedIn, Measured, 1500);
                store.Apply(first);
                var continued = Read(SignedIn, Measured.AddHours(2), 1450);
                Assert.Equal(2, continued.CreditHistory.Count);
                Assert.Contains("−50", Assert.Single(continued.Extras).Detail);
                store.Apply(continued);
                var switched = Read(SignedIn.Replace("synthetic@", "alternate@"), Measured.AddHours(3), 1400);
                Assert.Single(switched.CreditHistory);
                Assert.DoesNotContain("−", Assert.Single(switched.Extras).Detail);
                var old = Read(SignedIn, Measured.AddDays(9), 1300);
                Assert.Single(old.CreditHistory);

                string wire = Json.Serialize(Project(continued), false);
                Assert.DoesNotContain("1500", wire);
                Assert.DoesNotContain(continued.AccountScope, wire);
                store.Forget("codex");
                Assert.Null(store.ReadCodexCreditHistory(continued.AccountScope));
                Assert.Empty(directory.GetFiles());
            }
            finally { directory.Delete(true); }
        }

        [Theory]
        [InlineData("connection refused", true)]
        [InlineData("429 rate limit after connection reset", false)]
        [InlineData("401 not logged in; error sending request", false)]
        [InlineData("unknown protocol", false)]
        public void DistinguishesNetworkFailuresForRetryWithoutExposingDiagnostics(string reason, bool network)
        {
            var runner = new FakeRunner(Initialized, SignedIn,
                Json.Serialize(new Dictionary<string, object> { ["id"] = 3, ["error"] = new Dictionary<string, object> { ["message"] = reason } }, false));
            var failed = new CodexCollector(runner, runner, () => Measured).Collect(ServiceConfig.CodexDefaults(), 1);
            Assert.Equal(network, failed.NetworkFailure);
            Assert.DoesNotContain(reason, failed.Message);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void QuotaFailureCarriesActivityOnlyForSameAccount(bool same)
        {
            var first = new FakeRunner(Initialized, SignedIn, Weekly, """{"id":4,"result":{"summary":{"lifetimeTokens":15}}}""");
            var previous = new CodexCollector(first, first, () => Measured).Collect(ServiceConfig.CodexDefaults(), 1);
            var second = new FakeRunner(Initialized, same ? SignedIn : SignedIn.Replace("synthetic@", "new@"),
                """{"id":3,"error":{"message":"fixture error"}}""");
            var result = new CodexCollector(second, second, () => Measured).Collect(ServiceConfig.CodexDefaults(), 2, null, previous);
            Assert.Equal(SvcStatus.Error, result.Status);
            if (same)
            {
                Assert.True(result.Activity.Stale);
                Assert.Equal(15L, result.Activity.LifetimeTokens);
            }
            else Assert.Null(result.Activity);
        }

        [Fact]
        public void AccountSwitchDoesNotCarryPriorActivityOrCreditHistory()
        {
            var first = new FakeRunner(Initialized, SignedIn, Weekly, """{"id":4,"result":{"summary":{"lifetimeTokens":15}}}""");
            var previous = new CodexCollector(first, first, () => Measured).Collect(ServiceConfig.CodexDefaults(), 1);
            Assert.Equal(15L, previous.Activity.LifetimeTokens);
            string head = """
                {"id":3,"result":{"ordinaryUsageAllowed":false,"rateLimits":{"planType":"plus","primary":{"usedPercent":100,"windowDurationMins":10080},
                "credits":{"hasCredits":true,"balance":"125"},"individualLimit":{"used":7,"limit":21},"rateLimitReachedType":"workspace_member_usage_limit_reached"}}}
                """;
            var second = new FakeRunner(Initialized, SignedIn.Replace("synthetic@", "new@"), head);
            ServiceSnapshot early = null;
            var next = new CodexCollector(second, second, () => Measured).Collect(ServiceConfig.CodexDefaults(), 2, quota => early = quota, previous);
            Assert.Null(early.Activity);
            Assert.Null(next.Activity);
            Assert.Collection(next.Extras, credits => Assert.Equal("125", credits.Value), limit => Assert.Equal("7 из 21", limit.Value));
            Assert.Equal("Достигнут ваш лимит в рабочей области.", next.Message);
            Assert.Single(next.CreditHistory);
            Assert.DoesNotContain("125", Json.Serialize(Project(next), false));
        }

        [Fact]
        public void DuplicateBucketOverflowStaysUnknownInsteadOfBecomingZeroOrWrapped()
        {
            var payload = Json.Parse("""
                {"dailyUsageBuckets":[{"startDate":"2026-01-01","tokens":9007199254740991},
                {"startDate":"2026-01-01","tokens":2},{"startDate":"2026-01-01","tokens":1},
                {"startDate":"2025-12-31","tokens":100},{"startDate":"2025-12-31","tokens":200}]}
                """);
            var days = CodexTokenActivity.Parse(payload, Measured).LastWeek(Measured);
            Assert.Equal(300L, days[5].Tokens);
            Assert.Null(days[6].Tokens);
        }

        static string WeeklyWithReset(string allowance)
        {
            object reply = Json.Parse(Weekly);
            Json.Obj(Json.Get(reply, "result"))["rateLimitResetCredits"] = Json.Parse(allowance);
            return Json.Serialize(reply, false);
        }

        static object Project(ServiceSnapshot snapshot) => Json.Parse(Json.Serialize(QuotasProjection.ProjectProvider(snapshot), false));

        static object OnlyWindow(object provider)
        {
            object pool = Assert.Single(Json.Arr(Json.Get(provider, "pools")));
            return Assert.Single(Json.Arr(Json.Get(pool, "windows")));
        }

        sealed class FakeRunner(params string[] replies) : IProcessRunner, ICliSession, ILog
        {
            readonly Queue<string> lines = new Queue<string>(replies);
            public readonly List<string> Calls = new List<string>();
            public readonly List<string> Logs = new List<string>();
            public Action<object> BeforeWrite;
            public string Exe = "fixture:codex";
            public bool Started, Disposed;
            public int? ActivityWait;

            public string Resolve(string configured, string name) => Exe;
            public CliResult Run(CliRequest request) => throw new InvalidOperationException();

            public ICliSession Start(CliRequest request)
            {
                Started = true;
                Assert.Equal("app-server", Assert.Single(request.Args));
                return this;
            }

            public void WriteLine(string text)
            {
                object request = Json.Parse(text);
                BeforeWrite?.Invoke(request);
                Calls.Add((string)Json.Get(request, "method"));
            }

            public string ReadLine(int timeoutMs, out bool timedOut)
            {
                if (Calls.Count > 0 && Calls[^1] == "account/usage/read") ActivityWait = timeoutMs;
                timedOut = false;
                return lines.Count > 0 ? lines.Dequeue() : null;
            }

            public string StdErrHint() => throw new InvalidOperationException();
            public void Write(string line) => Logs.Add(line);
            public void Dispose() => Disposed = true;
        }
    }
}
