using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DesktopWidgets.Limits.App;
using DesktopWidgets.Limits.Platform;
using DesktopWidgets.Limits.Core;
using DesktopWidgets.Limits.Core.Claude;
using Xunit;

namespace DesktopWidgets.Limits.Tests
{
    public class ClaudeCollectorTests
    {
        static readonly DateTime Now = new DateTime(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc);

        [Fact]
        public void LoggedOutIsReportedEvenWhenAuthStatusExitsWithError()
        {
            var runner = new Runner {
                Auth = new CliResult { ExitCode = 1, StdOut = "{\"loggedIn\":false}" }
            };
            var snapshot = Collect(runner, new TestLog());

            Assert.Equal(SvcStatus.Error, snapshot.Status);
            Assert.Equal("нужен вход", snapshot.StatusText);
            Assert.Equal(ClaudeCollector.LoginAction, snapshot.ActionId);
            Assert.All(snapshot.Bars, bar => Assert.Null(bar.Used));
            Assert.DoesNotContain(runner.Requests, request => request.Args.Contains("/usage"));
            Assert.Equal("error", QuotasProjection.ProjectProvider(snapshot)["status"]);
        }

        [Fact]
        public void UsageWithoutTimestampDisplaysValueButDoesNotPublishItAsConfirmed()
        {
            var runner = new Runner {
                UsageResponse = """
                    {"type":"control_response","response":{"request_id":"lw-usage","subtype":"success",
                    "response":{"rate_limits":{"seven_day":{"utilization":40,"resets_at":"2026-11-30T17:00:00Z"}}}}}
                    """
            };
            var snapshot = Collect(runner, new TestLog());

            var bar = Assert.Single(snapshot.Bars);
            Assert.Equal(40, bar.Used);
            Assert.True(snapshot.ObservationTimeUnknown);
            Assert.Null(snapshot.DataTime);
            Assert.Equal(Now, snapshot.LastAttemptAt);
            Assert.Null(bar.Quota.MeasuredAt);

            var provider = QuotasProjection.ProjectProvider(snapshot);
            var pool = Assert.Single(Assert.IsType<List<object>>(provider["pools"]));
            var window = Assert.Single(Assert.IsType<List<object>>(Json.Get(pool, "windows")));
            Assert.Equal("partial", provider["status"]);
            Assert.Equal("unknown", Json.Get(window, "status"));
            Assert.Equal("seven_day", Json.Get(window, "window_id"));
            Assert.Equal("2026-11-30T17:00:00.000000Z", Json.Get(window, "resets_at"));
            Assert.Null(Json.Get(window, "used_percent"));
        }

        [Fact]
        public void SupplementalRowsKeepUnknownSpendingUnknownAndIgnoreExpiredGrants()
        {
            var snap = new ServiceSnapshot();
            Assert.True(ClaudeParser.FillFromUsage(snap, Json.Parse("""
                {"rate_limits":{
                "seven_day":{"utilization":57},"iguana_necktie":{"limit_dollars":50},
                "cinder_cove":{"limit_dollars":10,"remaining_dollars":7.5},
                "extra_usage":{"is_enabled":true},
                "seven_day_breakdown":{"rows":[{"key":"chat"},{"key":"cowork","percent":100}]},
                "cedar_ember":{"grants":[{"resets_left":5,"ends_at":"2020-01-01T00:00:00Z"},{"resets_left":1,"ends_at":"2030-01-01T00:00:00Z"}]}}}
                """), Now));
            Assert.Collection(snap.Extras, credit => Assert.Equal("$7.50 из $10", credit.Value),
                spend => { Assert.Equal("нет данных", spend.Value); Assert.Null(spend.Fill); },
                split => Assert.Equal("cowork", Assert.Single(split.Parts).Key),
                reset => Assert.Equal("1", reset.Value));
            var wire = Json.Serialize(QuotasProjection.ProjectProvider(snap), false);
            Assert.DoesNotContain("cinder", wire);
            Assert.DoesNotContain("Usage credits", wire);
        }

        [Fact]
        public void MissingCliWithDesktopHistoryKeepsTheOriginalTimestamp()
        {
            string path = Path.GetTempFileName();
            try
            {
                DateTime observed = Now.AddMinutes(-6);
                File.WriteAllText(path, "{\"samples\":[{\"t\":" + new DateTimeOffset(observed).ToUnixTimeMilliseconds() + ",\"u\":{\"sd\":30}}]}");
                var runner = new Runner { Executable = null };
                var collector = new ClaudeCollector(runner, new TestPaths { History = path }, new TestLog(), () => Now);
                var snapshot = collector.Collect(ServiceConfig.ClaudeDefaults(), 1);

                var bar = Assert.Single(snapshot.Bars);
                Assert.Equal(30, bar.Used);
                Assert.Equal(observed, snapshot.DataTime);
                Assert.Equal(observed, bar.Quota.MeasuredAt);
                Assert.Equal(Now, snapshot.LastAttemptAt);
                Assert.Contains("CLI не найден", snapshot.Message);
                Assert.Empty(runner.Requests);
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Fact]
        public void ProviderProcessTextIsExcludedFromDiagnostics()
        {
            const string canary = "sensitive-output@example.test";
            var runner = new Runner {
                UsageResponse = "{\"type\":\"control_response\",\"response\":{\"request_id\":\"lw-usage\",\"subtype\":\"error\",\"error\":\"" + canary + "\"}}",
                Auth = new CliResult { ExitCode = 2, StdErr = canary },
                TextUsage = new CliResult { ExitCode = 3, StdErr = canary },
            };
            var log = new TestLog();
            var snapshot = Collect(runner, log);

            Assert.Equal(SvcStatus.Error, snapshot.Status);
            Assert.Null(snapshot.ActionId);
            Assert.DoesNotContain(canary, snapshot.Message);
            Assert.DoesNotContain(log.Lines, line => line.Contains(canary, StringComparison.Ordinal));
        }

        [Fact]
        public void VerifiedCliStateTimestampPublishesConfirmedQuota()
        {
            const string canary = "secret-oauth-token-canary";
            DateTime fetched = Now.AddSeconds(-2);
            long fetchedMs = new DateTimeOffset(fetched).ToUnixTimeMilliseconds();
            string statePath = Path.GetTempFileName();
            try
            {
                File.WriteAllText(statePath,
                    "{\"oauthAccount\":{\"token\":\"" + canary + "\"},\"cachedUsageUtilization\":{\"fetchedAtMs\":" + fetchedMs
                    + ",\"utilization\":{\"seven_day\":{\"utilization\":42,\"resets_at\":\"2026-11-30T17:00:00.431459+00:00\"}}}}");
                var runner = new Runner {
                    UsageResponse = """
                        {"type":"control_response","response":{"request_id":"lw-usage","subtype":"success",
                        "response":{"rate_limits":{"seven_day":{"utilization":42,"resets_at":"2026-11-30T17:00:00.431459+00:00"}}}}}
                        """
                };
                var log = new TestLog();
                var snapshot = new ClaudeCollector(runner, new TestPaths { CliState = statePath }, log, () => Now)
                    .Collect(ServiceConfig.ClaudeDefaults(), 1);

                var bar = Assert.Single(snapshot.Bars);
                Assert.False(snapshot.ObservationTimeUnknown);
                Assert.Equal(fetched, snapshot.DataTime);
                Assert.Equal(fetched, bar.Quota.MeasuredAt);
                Assert.Equal(Fmt.Clock(fetched.ToLocalTime()), snapshot.StatusText);

                var provider = QuotasProjection.ProjectProvider(snapshot);
                var pool = Assert.Single(Assert.IsType<List<object>>(provider["pools"]));
                var window = Assert.Single(Assert.IsType<List<object>>(Json.Get(pool, "windows")));
                Assert.Equal("ok", provider["status"]);
                Assert.Equal("ok", Json.Get(window, "status"));
                Assert.Equal(42d, Json.Get(window, "used_percent"));
                Assert.Equal(58d, Json.Get(window, "remaining_percent"));
                Assert.Equal(QuotasProjection.Stamp(fetched), Json.Get(window, "measured_at"));
                Assert.DoesNotContain(canary, snapshot.Message ?? string.Empty);
                Assert.DoesNotContain(canary, snapshot.Source ?? string.Empty);
                Assert.DoesNotContain(canary, Json.Serialize(provider, false));
                Assert.DoesNotContain(log.Lines, line => line.Contains(canary, StringComparison.Ordinal));
            }
            finally { File.Delete(statePath); }
        }

        [Fact]
        public void CachedCliStateKeepsOriginalFetchedTimestamp()
        {
            DateTime fetched = Now.AddSeconds(-45);
            long fetchedMs = new DateTimeOffset(fetched).ToUnixTimeMilliseconds();
            string statePath = Path.GetTempFileName();
            try
            {
                File.WriteAllText(statePath,
                    "{\"cachedUsageUtilization\":{\"fetchedAtMs\":" + fetchedMs
                    + ",\"utilization\":{\"five_hour\":{\"utilization\":15,\"resets_at\":\"2026-11-28T13:00:00Z\"},\"seven_day\":{\"utilization\":42,\"resets_at\":\"2026-11-30T17:00:00Z\"}}}}");
                var runner = new Runner {
                    UsageResponse = """
                        {"type":"control_response","response":{"request_id":"lw-usage","subtype":"success",
                        "response":{"rate_limits":{"five_hour":{"utilization":15,"resets_at":"2026-11-28T13:00:00Z"},"seven_day":{"utilization":42,"resets_at":"2026-11-30T17:00:00Z"}}}}}
                        """
                };
                var snapshot = new ClaudeCollector(runner, new TestPaths { CliState = statePath }, new TestLog(), () => Now)
                    .Collect(ServiceConfig.ClaudeDefaults(), 1);

                Assert.False(snapshot.ObservationTimeUnknown);
                Assert.Equal(fetched, snapshot.DataTime);
                Assert.All(snapshot.Bars, bar => Assert.Equal(fetched, bar.Quota.MeasuredAt));
            }
            finally { File.Delete(statePath); }
        }

        [Fact]
        public void MismatchedCliStateFailsClosed()
        {
            long fetchedMs = new DateTimeOffset(Now.AddSeconds(-5)).ToUnixTimeMilliseconds();
            string singleWindowUsage = """
                {"type":"control_response","response":{"request_id":"lw-usage","subtype":"success",
                "response":{"rate_limits":{"seven_day":{"utilization":42,"resets_at":"2026-11-30T17:00:00Z"}}}}}
                """;
            string twoWindowUsage = """
                {"type":"control_response","response":{"request_id":"lw-usage","subtype":"success",
                "response":{"rate_limits":{"five_hour":{"utilization":15,"resets_at":"2026-11-28T13:00:00Z"},"seven_day":{"utilization":42,"resets_at":"2026-11-30T17:00:00Z"}}}}}
                """;
            (string Usage, string State)[] cases = {
                (singleWindowUsage, "{\"cachedUsageUtilization\":{\"fetchedAtMs\":" + fetchedMs + ",\"utilization\":{\"seven_day\":{\"utilization\":41,\"resets_at\":\"2026-11-30T17:00:00Z\"}}}}"),
                (singleWindowUsage, "{\"cachedUsageUtilization\":{\"fetchedAtMs\":" + fetchedMs + ",\"utilization\":{\"seven_day\":{\"utilization\":42,\"resets_at\":\"2026-11-30T17:00:10Z\"}}}}"),
                (singleWindowUsage, "{\"cachedUsageUtilization\":{\"fetchedAtMs\":" + fetchedMs + ",\"utilization\":{\"seven_day\":{\"utilization\":42}}}}"),
                (singleWindowUsage, "{\"cachedUsageUtilization\":{\"fetchedAtMs\":" + fetchedMs + ",\"utilization\":{\"five_hour\":{\"utilization\":10,\"resets_at\":\"2026-11-28T13:00:00Z\"},\"seven_day\":{\"utilization\":42,\"resets_at\":\"2026-11-30T17:00:00Z\"}}}}"),
                (twoWindowUsage, "{\"cachedUsageUtilization\":{\"fetchedAtMs\":" + fetchedMs + ",\"utilization\":{\"seven_day\":{\"utilization\":42,\"resets_at\":\"2026-11-30T17:00:00Z\"}}}}")
            };
            foreach (var c in cases)
            {
                string statePath = Path.GetTempFileName();
                try
                {
                    File.WriteAllText(statePath, c.State);
                    var snapshot = new ClaudeCollector(new Runner { UsageResponse = c.Usage }, new TestPaths { CliState = statePath }, new TestLog(), () => Now)
                        .Collect(ServiceConfig.ClaudeDefaults(), 1);

                    Assert.True(snapshot.ObservationTimeUnknown);
                    Assert.Null(snapshot.DataTime);
                    Assert.All(snapshot.Bars, bar => Assert.Null(bar.Quota.MeasuredAt));
                    var provider = QuotasProjection.ProjectProvider(snapshot);
                    Assert.Equal("partial", provider["status"]);
                    foreach (var pool in Assert.IsType<List<object>>(provider["pools"]))
                        foreach (var window in Assert.IsType<List<object>>(Json.Get(pool, "windows")))
                        {
                            Assert.Equal("unknown", Json.Get(window, "status"));
                            Assert.Null(Json.Get(window, "used_percent"));
                        }
                }
                finally { File.Delete(statePath); }
            }
        }

        [Fact]
        public void FutureMalformedOrMissingCliStateFailsClosed()
        {
            const string canary = "secret-oauth-token-canary";
            long futureMs = new DateTimeOffset(Now.AddSeconds(5)).ToUnixTimeMilliseconds();
            string usageJson = """
                {"type":"control_response","response":{"request_id":"lw-usage","subtype":"success",
                "response":{"rate_limits":{"seven_day":{"utilization":42,"resets_at":"2026-11-30T17:00:00Z"}}}}}
                """;
            string[] badStates = {
                "{\"oauthAccount\":{\"token\":\"" + canary + "\"},\"cachedUsageUtilization\":{\"fetchedAtMs\":" + futureMs + ",\"utilization\":{\"seven_day\":{\"utilization\":42,\"resets_at\":\"2026-11-30T17:00:00Z\"}}}}",
                "{\"cachedUsageUtilization\":{\"fetchedAtMs\":1000,\"utilization\":{\"seven_day\":{\"utilization\":42,\"resets_at\":\"2026-11-30T17:00:00Z\"}}}}",
                "{\"cachedUsageUtilization\":{\"fetchedAtMs\":" + new DateTimeOffset(Now.AddSeconds(-5)).ToUnixTimeMilliseconds() + ",\"utilization\":{}}}",
                "{not-valid-json " + canary
            };
            foreach (string content in badStates)
            {
                string statePath = Path.GetTempFileName();
                try
                {
                    File.WriteAllText(statePath, content);
                    var log = new TestLog();
                    var snapshot = new ClaudeCollector(new Runner { UsageResponse = usageJson }, new TestPaths { CliState = statePath }, log, () => Now)
                        .Collect(ServiceConfig.ClaudeDefaults(), 1);

                    Assert.True(snapshot.ObservationTimeUnknown);
                    Assert.Null(snapshot.DataTime);
                    Assert.DoesNotContain(canary, snapshot.Message ?? string.Empty);
                    Assert.DoesNotContain(canary, snapshot.Source ?? string.Empty);
                    Assert.DoesNotContain(canary, Json.Serialize(QuotasProjection.ProjectProvider(snapshot), false));
                    Assert.DoesNotContain(log.Lines, line => line.Contains(canary, StringComparison.Ordinal));
                }
                finally { File.Delete(statePath); }
            }

            string missingPath = Path.Combine(Path.GetTempPath(), "missing-claude-" + Guid.NewGuid().ToString("N") + ".json");
            var missingSnap = new ClaudeCollector(new Runner { UsageResponse = usageJson }, new TestPaths { CliState = missingPath }, new TestLog(), () => Now)
                .Collect(ServiceConfig.ClaudeDefaults(), 1);
            Assert.True(missingSnap.ObservationTimeUnknown);
            Assert.Null(missingSnap.DataTime);
        }

        [Fact]
        public void FixtureExecutableIgnoresCliState()
        {
            DateTime fetched = Now.AddSeconds(-2);
            long fetchedMs = new DateTimeOffset(fetched).ToUnixTimeMilliseconds();
            string statePath = Path.GetTempFileName();
            try
            {
                File.WriteAllText(statePath,
                    "{\"cachedUsageUtilization\":{\"fetchedAtMs\":" + fetchedMs
                    + ",\"utilization\":{\"seven_day\":{\"utilization\":42,\"resets_at\":\"2026-11-30T17:00:00Z\"}}}}");
                var runner = new Runner {
                    Executable = "fixture:claude",
                    UsageResponse = """
                        {"type":"control_response","response":{"request_id":"lw-usage","subtype":"success",
                        "response":{"rate_limits":{"seven_day":{"utilization":42,"resets_at":"2026-11-30T17:00:00Z"}}}}}
                        """
                };
                var snapshot = new ClaudeCollector(runner, new TestPaths { CliState = statePath }, new TestLog(), () => Now)
                    .Collect(ServiceConfig.ClaudeDefaults(), 1);

                var bar = Assert.Single(snapshot.Bars);
                Assert.True(snapshot.ObservationTimeUnknown);
                Assert.Null(snapshot.DataTime);
                Assert.Null(bar.Quota.MeasuredAt);
            }
            finally { File.Delete(statePath); }
        }

        [Fact]
        public void UnverifiedModelScopedWindowStaysUnknownWhenTopLevelMatches()
        {
            DateTime fetched = Now.AddSeconds(-2);
            long fetchedMs = new DateTimeOffset(fetched).ToUnixTimeMilliseconds();
            string statePath = Path.GetTempFileName();
            try
            {
                File.WriteAllText(statePath,
                    "{\"cachedUsageUtilization\":{\"fetchedAtMs\":" + fetchedMs
                    + ",\"utilization\":{\"seven_day\":{\"utilization\":42,\"resets_at\":\"2026-11-30T17:00:00Z\"}}}}");
                var runner = new Runner {
                    UsageResponse = """
                        {"type":"control_response","response":{"request_id":"lw-usage","subtype":"success",
                        "response":{"rate_limits":{"seven_day":{"utilization":42,"resets_at":"2026-11-30T17:00:00Z"},
                        "model_scoped":[{"display_name":"Opus","key":"seven_day_opus","utilization":12,"resets_at":"2026-11-30T17:00:00Z"}]}}}}
                        """
                };
                var snapshot = new ClaudeCollector(runner, new TestPaths { CliState = statePath }, new TestLog(), () => Now)
                    .Collect(ServiceConfig.ClaudeDefaults(), 1);

                Assert.Equal(2, snapshot.Bars.Count);
                Assert.Equal(fetched, snapshot.Bars[0].Quota.MeasuredAt);
                Assert.Null(snapshot.Bars[1].Quota.MeasuredAt);

                var provider = QuotasProjection.ProjectProvider(snapshot);
                Assert.Equal("partial", provider["status"]);
                var pools = Assert.IsType<List<object>>(provider["pools"]);
                var generalWindow = Assert.Single(Assert.IsType<List<object>>(Json.Get(pools.Single(p => (string)Json.Get(p, "pool_id") == "subscription.general"), "windows")));
                var opusWindow = Assert.Single(Assert.IsType<List<object>>(Json.Get(pools.Single(p => (string)Json.Get(p, "pool_id") == "subscription.opus"), "windows")));
                Assert.Equal("ok", Json.Get(generalWindow, "status"));
                Assert.Equal("unknown", Json.Get(opusWindow, "status"));
                Assert.Null(Json.Get(opusWindow, "used_percent"));
            }
            finally { File.Delete(statePath); }
        }

        [Fact]
        public void ClockRollbackBetweenVerificationAndAttemptFailsClosed()
        {
            DateTime fetched = Now.AddSeconds(-2);
            long fetchedMs = new DateTimeOffset(fetched).ToUnixTimeMilliseconds();
            string statePath = Path.GetTempFileName();
            try
            {
                File.WriteAllText(statePath,
                    "{\"cachedUsageUtilization\":{\"fetchedAtMs\":" + fetchedMs
                    + ",\"utilization\":{\"seven_day\":{\"utilization\":42,\"resets_at\":\"2026-11-30T17:00:00Z\"}}}}");
                var runner = new Runner {
                    UsageResponse = """
                        {"type":"control_response","response":{"request_id":"lw-usage","subtype":"success",
                        "response":{"rate_limits":{"seven_day":{"utilization":42,"resets_at":"2026-11-30T17:00:00Z"}}}}}
                        """
                };
                int calls = 0;
                DateTime Clock() => ++calls <= 2 ? Now : Now.AddSeconds(-10);
                var snapshot = new ClaudeCollector(runner, new TestPaths { CliState = statePath }, new TestLog(), Clock)
                    .Collect(ServiceConfig.ClaudeDefaults(), 1);

                var bar = Assert.Single(snapshot.Bars);
                Assert.True(snapshot.ObservationTimeUnknown);
                Assert.Null(snapshot.DataTime);
                Assert.Equal("время неизвестно", snapshot.StatusText);
                Assert.Null(bar.Quota.MeasuredAt);
            }
            finally { File.Delete(statePath); }
        }

        static ServiceSnapshot Collect(Runner runner, TestLog log)
            => new ClaudeCollector(runner, new TestPaths(), log, () => Now).Collect(ServiceConfig.ClaudeDefaults(), 1);

        [Fact]
        public async Task ReenablingProviderDuringPollDiscardsOldResultAndPollsAgain()
        {
            string dir = Directory.CreateTempSubdirectory().FullName;
            try
            {
                var paths = new AppPaths(Path.Combine(dir, "telemetry"), Path.Combine(dir, "state"), claudeCliStatePath: "");
                var state = new StateStore(paths.ConfigDirectory);
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var release = new ManualResetEventSlim();
                int polls = 0;
                var runner = new Runner { UsageResponse = """
                    {"type":"control_response","response":{"request_id":"lw-usage","subtype":"success",
                     "response":{"rate_limits":{"seven_day":{"utilization":40}}}}}
                    """, BeforeUsage = () =>
                    {
                        if (Interlocked.Increment(ref polls) == 1)
                        {
                            entered.SetResult();
                            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                        }
                    }
                };
                using var controller = new Controller(new Options { FixtureUsage = "fixture" }, paths, state, runner);
                var polling = controller.RefreshAsync();
                try
                {
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                    foreach (bool enabled in new[] { false, true })
                    {
                        var preferences = new Dictionary<string, ProviderPreferences> {
                            ["claude"] = new(enabled, true, null, null, null)
                        };
                        Assert.True(state.TryApplySettings("auto", 1, 1, false, 300, preferences));
                        Assert.Equal(enabled, controller.ApplySettings(state));
                    }
                    await controller.RefreshAsync();
                }
                finally { release.Set(); }
                await polling.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                Assert.Equal(2, polls);
                Assert.Equal(1, controller.Collections);
                Assert.Equal(2, controller.Last("claude").Generation);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task IntermediateQuotaKeepsLastPlanUntilTheNextAccountReply()
        {
            var dir = Directory.CreateTempSubdirectory();
            try
            {
                var paths = new AppPaths(Path.Combine(dir.FullName, "telemetry"), Path.Combine(dir.FullName, "config"), claudeCliStatePath: "");
                var runner = new Runner { UsageResponse = """
                    {"type":"control_response","response":{"request_id":"lw-usage","subtype":"success",
                    "response":{"rate_limits":{"seven_day":{"utilization":40}}}}}
                    """, Auth = new CliResult { ExitCode = 0, StdOut = """{"loggedIn":true,"subscriptionType":"max"}""" } };
                using var controller = new Controller(new Options { FixtureUsage = "fixture" }, paths, new StateStore(paths.ConfigDirectory), runner);
                await controller.RefreshAsync();
                string previous = controller.Last("claude").AutoPlan;
                Assert.False(string.IsNullOrWhiteSpace(previous));
                ServiceSnapshot intermediate = null;
                runner.BeforeAuth = () => intermediate = controller.Last("claude");
                runner.Auth.StdOut = """{"loggedIn":true,"subscriptionType":"pro"}""";
                await controller.RefreshAsync();
                Assert.Equal(previous, intermediate.AutoPlan);
                Assert.NotEqual(previous, controller.Last("claude").AutoPlan);
            }
            finally { dir.Delete(true); }
        }

        sealed class Runner : IProcessRunner
        {
            public readonly List<CliRequest> Requests = new List<CliRequest>();
            public string Executable = "claude";
            public string UsageResponse;
            public Action BeforeUsage, BeforeAuth;
            public CliResult Auth = new CliResult { ExitCode = 0, StdOut = "{\"loggedIn\":true}" };
            public CliResult TextUsage = new CliResult { ExitCode = 0 };
            public string Resolve(string configured, string name) => Executable;
            public CliResult Run(CliRequest request)
            {
                Requests.Add(request);
                if (request.Args.Contains("auth")) BeforeAuth?.Invoke();
                return request.Args.Contains("/usage") ? TextUsage : Auth;
            }
            public ICliSession Start(CliRequest request)
            {
                BeforeUsage?.Invoke();
                Requests.Add(request);
                return new Session(UsageResponse);
            }
        }

        sealed class Session : ICliSession
        {
            string response;
            public Session(string response) { this.response = response; }
            public void WriteLine(string line) { }
            public string ReadLine(int timeoutMs, out bool timedOut)
            {
                timedOut = false;
                string next = response;
                response = null;
                return next;
            }
            public string StdErrHint() => throw new InvalidOperationException("Raw diagnostics should stay outside the collector.");
            public void Dispose() { }
        }

        sealed class TestPaths : IAppPaths
        {
            public string History;
            public string CliState;
            public string ConfigDirectory => throw new NotSupportedException();
            public string TelemetryDirectory => throw new NotSupportedException();
            public IEnumerable<string> ClaudeDesktopHistoryCandidates() => History == null ? Array.Empty<string>() : new[] { History };
            public string ClaudeCliStatePath() => CliState;
        }

        sealed class TestLog : ILog
        {
            public readonly List<string> Lines = new List<string>();
            public void Write(string line) => Lines.Add(line);
        }
    }
}
