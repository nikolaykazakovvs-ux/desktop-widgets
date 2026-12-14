using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DesktopWidgets.Limits.Core;
using DesktopWidgets.Limits.Core.Antigravity;
using DesktopWidgets.Limits.Core.Claude;
using DesktopWidgets.Limits.Providers;
using Xunit;

namespace DesktopWidgets.Limits.Tests
{
    public class AntigravityCollectorTests
    {
        static readonly DateTime Now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        const string Usage = """
            {"status":"SUCCESS","num_turns":0,"command":{"name":"usage","data":{"groups":[
              {"name":"Gemini Models","buckets":[{"window":"weekly","remaining_fraction":0.8},{"window":"5h","remaining_fraction":1}]},
              {"name":"Claude and GPT models","buckets":[{"window":"weekly","reset_time":"2030-01-01T00:00:00Z"},{"window":"5h","remaining_fraction":null}]}
            ]}}}
            """;
        const string Credits = """
            {"status":"SUCCESS","num_turns":0,"command":{"name":"credits","data":{"remaining_credits":0}}}
            """;

        [Fact]
        public void UsesStructuredReceiptTimeForDisplayAndTelemetryAndKeepsZeroCreditsPrivate()
        {
            var runner = new FakeRunner { Usage = Success(Usage), Credits = Success(Credits) };
            var collector = new AntigravityCollector(runner, runner, () => Now);
            var snapshot = collector.Collect(Config(), 1);

            Assert.Equal(new[] { "--version", "/usage", "/credits" }, runner.Calls);
            Assert.Equal(SvcStatus.Ok, snapshot.Status);
            Assert.Equal(Now, snapshot.DataTime);
            Assert.Equal(Now, snapshot.LastAttemptAt);
            Assert.Equal(0, snapshot.Bars[0].Used);
            Assert.Null(snapshot.Bars[2].Used);
            Assert.Equal(100, snapshot.Bars[3].Used);
            Assert.Empty(snapshot.Extras);

            object provider = QuotasProjection.ProjectProvider(snapshot);
            var windows = Json.Arr(Json.Get(provider, "pools")).SelectMany(pool => Json.Arr(Json.Get(pool, "windows"))).ToArray();
            Assert.Equal("partial", Json.Get(provider, "status"));
            Assert.Equal(4, windows.Length);
            Assert.Contains(windows, w => Json.Num(Json.Get(w, "used_percent")) == 0 && (string)Json.Get(w, "measured_at") == QuotasProjection.Stamp(Now));
            Assert.Contains(windows, w => Json.Num(Json.Get(w, "used_percent")) == 100 && Json.Num(Json.Get(w, "remaining_percent")) == 0);
            Assert.Contains(windows, w => Json.Get(w, "used_percent") == null && Json.Get(w, "measured_at") == null);
            Assert.DoesNotContain("AI-кредиты", Json.Serialize(provider, false));
        }

        [Theory]
        [InlineData(0, "ok")]
        [InlineData(0.1, "partial")]
        public void DisabledFiveHourBucketIsInformationalOnlyWhenTheSamePoolExhaustsItsWeek(double remaining, string status)
        {
            var usage = """
                {"status":"SUCCESS","num_turns":0,"command":{"name":"usage","data":{"groups":[
                {"name":"Gemini Models","buckets":[{"window":"5h","remaining_fraction":1}]},
                {"name":"Claude and GPT models","buckets":[{"window":"5h","disabled":true},{"window":"weekly","remaining_fraction":0}]}
                ]}}}
                """.Replace("\"remaining_fraction\":0", "\"remaining_fraction\":" + Json.Serialize(remaining, false));
            var runner = new FakeRunner { Usage = Success(usage) };
            var antigravity = new AntigravityCollector(runner, runner, () => Now).Collect(Config(), 1);
            var disabled = Assert.Single(antigravity.Bars, b => b.Note == "отключено");
            Assert.Null(disabled.Used);
            Assert.Equal(remaining == 0, disabled.Informational);
            var provider = QuotasProjection.ProjectProvider(antigravity);
            Assert.Equal(status, provider["status"]);
            var pools = Json.Arr(provider["pools"]);
            var claudeGpt = Assert.Single(pools, p => Json.Str(Json.Get(p, "pool_id")) == "subscription.claude_gpt");
            Assert.Equal(remaining == 0 ? 1 : 2, Json.Arr(Json.Get(claudeGpt, "windows")).Count);

            if (remaining != 0) return;
            var claude = new ServiceSnapshot { Id = "claude", Status = SvcStatus.Ok, LastAttemptAt = Now, Plan = "Max" };
            Assert.True(ClaudeParser.FillFromUsage(claude, Json.Parse("""
                {"rate_limits":{"five_hour":null,"seven_day":{"utilization":100},
                   "model_scoped":[{"display_name":"Fable","utilization":25}],
                   "maple_sundial":{"state":"available","used_dollars":154.84,"limit_dollars":500}}}
                """), Now));
            Assert.Single(claude.Bars, b => b.Quota != null).Quota.MeasuredAt = Now;
            string[] providers = [Json.Serialize(QuotasProjection.ProjectProvider(claude), false), Json.Serialize(provider, false)];
            string wire = QuotasProjection.Serialize(providers, 300000, "fixture", Now.AddSeconds(1));
            Assert.Equal("ok", Json.Get(Json.Parse(wire), "status"));
            Assert.DoesNotContain("Fable", wire);
            Assert.DoesNotContain("Max", wire);
            Assert.DoesNotContain("Duet", wire);
            string directory = Environment.GetEnvironmentVariable("XPLAT_CONTRACT_OUT");
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(Path.Combine(directory, "stage1-exhausted-week.json"), wire);
            }
        }

        [Fact]
        public void BareTableKeepsValuesAndResetsButCannotProveObservationTime()
        {
            var runner = new FakeRunner { Usage = Success("Gemini Models\tweekly\t70%\t2030-01-01T00:00:00Z") };
            var snapshot = new AntigravityCollector(runner, runner, () => Now).Collect(Config(), 1);

            var bar = Assert.Single(snapshot.Bars);
            Assert.Equal(30, bar.Used.Value, 9);
            Assert.NotNull(bar.ResetsAt);
            Assert.Null(bar.Quota.MeasuredAt);
            Assert.True(snapshot.ObservationTimeUnknown);
            Assert.Equal("время неизвестно", snapshot.StatusText);
            Assert.Equal("partial", Json.Get(QuotasProjection.ProjectProvider(snapshot), "status"));
        }

        [Fact]
        public void EpochResetIsUnknownWhileZeroUsageRemainsMeasured()
        {
            var runner = new FakeRunner { Usage = Success("""
                {"status":"SUCCESS","num_turns":0,"command":{"name":"usage","data":{"groups":[
                  {"name":"Claude and GPT models","buckets":[
                    {"window":"5h","remaining_fraction":1,"reset_time":0},
                    {"window":"weekly","remaining_fraction":1,"reset_time":"1970-01-01T00:00:00Z"}]}
                ]}}}
                """) };
            var snapshot = new AntigravityCollector(runner, runner, () => Now).Collect(Config(), 1);
            Assert.Equal(2, snapshot.Bars.Count);
            Assert.All(snapshot.Bars, bar =>
            {
                Assert.Equal(0, bar.Used);
                Assert.Null(bar.ResetsAt);
                Assert.Equal("время сброса неизвестно", bar.Note);
            });
            var provider = QuotasProjection.ProjectProvider(snapshot);
            var pool = Assert.Single(Json.Arr(Json.Get(provider, "pools")));
            Assert.All(Json.Arr(Json.Get(pool, "windows")), window =>
            {
                Assert.Null(Json.Get(window, "resets_at"));
                Assert.Equal(QuotasProjection.Stamp(Now), Json.Get(window, "measured_at"));
            });
        }

        [Theory]
        [InlineData(false, "нет CLI")]
        [InlineData(true, "нужен вход")]
        public void MissingCliAndExplicitAuthenticationFailureKeepQuotaUnavailable(bool hasExe, string status)
        {
            var runner = new FakeRunner
            {
                Exe = hasExe ? "fixture:agy" : null,
                Usage = new CliResult { ExitCode = 1, StdOut = """{"status":"ERROR","error":"authentication required: canary@example.test"}""" }
            };
            var snapshot = new AntigravityCollector(runner, runner, () => Now).Collect(Config(), 1);

            Assert.Equal(status, snapshot.StatusText);
            Assert.Empty(snapshot.Bars);
            Assert.Equal("unavailable", Json.Get(QuotasProjection.ProjectProvider(snapshot), "status"));
            Assert.DoesNotContain("canary", snapshot.Message);
            Assert.Equal(hasExe ? new[] { "--version", "/usage" } : Array.Empty<string>(), runner.Calls);
        }

        [Fact]
        public void OldCliCannotReceivePotentialModelPrompt()
        {
            var runner = new FakeRunner { Version = Success("1.1.10"), Usage = Success(Usage) };
            var snapshot = new AntigravityCollector(runner, runner, () => Now).Collect(Config(), 1);
            Assert.Equal("версия CLI не подходит", snapshot.StatusText);
            Assert.Equal("--version", Assert.Single(runner.Calls));
        }

        [Theory]
        [InlineData("ru-RU")]
        [InlineData("en-US")]
        public void GoogleCreditsUseTheSameGroupingInEveryLocale(string language)
        {
            var previous = System.Globalization.CultureInfo.CurrentCulture;
            try
            {
                System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo(language);
                var runner = new FakeRunner { Usage = Success(Usage), Credits = Success(Credits.Replace("credits\":0", "credits\":1234.4")) };
                runner.Usage.StdErr = "[mcp] provider not authenticated";
                var snapshot = new AntigravityCollector(runner, runner, () => Now).Collect(Config(), 1);
                Assert.Equal("1\u00a0234", Assert.Single(snapshot.Extras).Value);
            }
            finally { System.Globalization.CultureInfo.CurrentCulture = previous; }
        }

        [Fact]
        public void SuccessfulBalanceIsReadAgainBecauseTheUsageReplyDoesNotIdentifyTheAccount()
        {
            var runner = new FakeRunner { Usage = Success(Usage), Credits = Success(Credits) };
            var collector = new AntigravityCollector(runner, runner, () => Now);
            Assert.Empty(collector.Collect(Config(), 1).Extras);
            runner.Credits = Success(Credits.Replace("credits\":0", "credits\":9"));
            Assert.Equal("9", Assert.Single(collector.Collect(Config(), 2).Extras).Value);
        }

        [Fact]
        public void CreditsTimeoutLeavesUsageTimeAndBinaryProbeIsCachedUntilModification()
        {
            var runner = new FakeRunner { Usage = Success(Usage), Credits = new CliResult { TimedOut = true } };
            DateTime now = Now, modifiedAt = Now;
            var collector = new AntigravityCollector(runner, runner, () => now, _ => modifiedAt);

            var first = collector.Collect(Config(), 1);
            Assert.Equal(Now, first.DataTime);
            Assert.Equal(SvcStatus.Ok, first.Status);
            Assert.Empty(first.Extras);
            now = Now.AddMinutes(5);
            var second = collector.Collect(Config(), 2);
            Assert.Equal(now, second.DataTime);
            Assert.Equal(new[] { "--version", "/usage", "/credits", "/usage" }, runner.Calls);

            modifiedAt = now;
            collector.Collect(Config(), 3);
            Assert.Equal(new[] { "--version", "/usage", "/credits", "/usage", "--version", "/usage" }, runner.Calls);
        }

        [Fact]
        public void UnknownOrDisabledBucketsDoNotTurnMissingRatioIntoExhaustion()
        {
            var parsed = AntigravityUsage.Parse("""
                {"status":"SUCCESS","num_turns":0,"command":{"name":"usage","data":{"groups":[
                  {"name":"Gemini Models","buckets":[{"window":"5h","disabled":true},{"window":"yearly"}]},
                  {"name":"Future Models","buckets":[{"window":"weekly"}]}
                ]}}}
                """);
            Assert.Equal(3, parsed.Windows.Count);
            Assert.All(parsed.Windows, window => Assert.Null(window.Quota.UsedPercent));
        }

        static ServiceConfig Config() => new ServiceConfig { Id = "antigravity", Title = "Antigravity", TimeoutSeconds = 20, MaxProcesses = 1 };
        static CliResult Success(string text) => new CliResult { ExitCode = 0, StdOut = text };

        sealed class FakeRunner : IProcessRunner, ILog
        {
            public string Exe = "fixture:agy";
            public CliResult Version = Success("1.5.19");
            public CliResult Usage = new CliResult();
            public CliResult Credits = new CliResult();
            public readonly List<string> Calls = new List<string>();

            public string Resolve(string configured, string name)
            {
                Assert.Equal("agy", name);
                return Exe;
            }

            public CliResult Run(CliRequest request)
            {
                Assert.Equal(Exe, request.Exe);
                Assert.Equal(1, request.MaxProcesses);
                if (request.Args.SequenceEqual(new[] { "--version" }))
                {
                    Calls.Add("--version");
                    return Version;
                }
                string command = request.Args[1];
                Assert.Equal(new[] { "-p", command, "--output-format", "json" }, request.Args);
                Calls.Add(command);
                if (command == "/usage") return Usage;
                Assert.Equal("/credits", command);
                Assert.Equal(10000, request.TimeoutMs);
                return Credits;
            }

            public ICliSession Start(CliRequest request) => throw new InvalidOperationException();
            public void Write(string line) { }
        }
    }
}
