using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DesktopWidgets.Limits.Core;
using DesktopWidgets.Limits.Core.Claude;
using DesktopWidgets.Limits.Platform;
using Xunit;

namespace DesktopWidgets.Limits.Tests
{
    sealed class NullLog : ILog { public readonly List<string> Lines = new List<string>(); public void Write(string line) { lock (Lines) Lines.Add(line); } }

    public class TrayPromotionTests
    {
        [Fact]
        public void SelectsOnlyTheInstalledExecutablesExactPath()
        {
            if (!OperatingSystem.IsWindows()) return;
            const string own = @"D:\test build\LimitsXplat.exe";
            Assert.True(WindowsTrayPromotion.MatchesExecutable(own.ToUpperInvariant(), own));
            Assert.False(WindowsTrayPromotion.MatchesExecutable(@"D:\other\LimitsXplat.exe", own));
            Assert.False(WindowsTrayPromotion.MatchesExecutable(null, own));
            Assert.False(WindowsTrayPromotion.MatchesExecutable(@"D:\dotnet.exe", @"D:\dotnet.exe"));
        }
    }

    public class ProcessRunnerTests
    {
        static (string Exe, string[] Args) Shell(string script) => OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe", new[] { "/d", "/c", script })
            : ("/bin/sh", new[] { "-c", script });

        [Fact]
        public void ResolvesSystemShellAndMissesUnknownCli()
        {
            var r = new ProcessRunner(new NullLog());
            Assert.NotNull(r.Resolve(null, OperatingSystem.IsWindows() ? "cmd" : "sh"));
            Assert.Null(r.Resolve(null, "definitely-not-a-cli-" + Guid.NewGuid().ToString("N")));
            Assert.Null(r.Resolve("/no/such/path/claude", "claude"));
        }

        [Fact]
        public void WindowsBatchShimSupportsBothOneShotAndDuplexRequests()
        {
            if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires Windows process APIs."); return; }
            var directory = Directory.CreateTempSubdirectory("limits-windows-shim-");
            try
            {
                string shim = Path.Combine(directory.FullName, "test & provider %TEMP%!.cmd");
                File.WriteAllText(shim, "@echo off\r\nif \"%1\"==\"--version\" (echo VersionOK&exit /b 0)\r\nset /p data=\r\necho %data%\r\n");
                var runner = new ProcessRunner(new NullLog());
                CliResult version = runner.Run(new CliRequest { Exe = shim, Args = new[] { "--version" }, TimeoutMs = 5000 });
                Assert.True(version.Ok, version.Describe());
                Assert.Equal("VersionOK", version.StdOut.Trim());
                using var session = runner.Start(new CliRequest { Exe = shim, Args = new[] { "app-server" }, TimeoutMs = 5000 });
                session.WriteLine("Probe");
                Assert.Equal("Probe", session.ReadLine(5000, out bool timedOut));
                Assert.False(timedOut);
            }
            finally { directory.Delete(recursive: true); }
        }

        [Fact]
        public void WindowsJobHonoursTheConfiguredChildProcessLimit()
        {
            Assert.Equal(1, ServiceConfig.AntigravityDefaults().MaxProcesses);
            if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires Windows process APIs."); return; }
            var directory = Directory.CreateTempSubdirectory("limits-windows-job-");
            try
            {
                const string marker = "child-ran.txt";
                string parent = Path.Combine(directory.FullName, "parent.cmd");
                File.WriteAllText(Path.Combine(directory.FullName, "child.cmd"), "@echo off\r\necho ok>" + marker + "\r\n");
                File.WriteAllText(parent, "@echo off\r\n\"%ComSpec%\" /d /c child.cmd\r\necho done\r\n");
                var runner = new ProcessRunner(new NullLog());
                foreach (int limit in new[] { 1, 0, 2 })
                {
                    File.Delete(Path.Combine(directory.FullName, marker));
                    using var session = runner.Start(new CliRequest { Exe = parent, WorkingDirectory = directory.FullName, MaxProcesses = limit });
                    Assert.Equal("done", session.ReadLine(10000, out _));
                    Assert.Equal(limit != 1, File.Exists(Path.Combine(directory.FullName, marker)));
                }
            }
            finally { directory.Delete(recursive: true); }
        }

        [Fact]
        public void UnknownCliMissIsCachedNotResearchedEveryPoll()
        {
            var r = new ProcessRunner(new NullLog());
            string name = "missing-" + Guid.NewGuid().ToString("N");
            r.Resolve(null, name); r.Resolve(null, name); r.Resolve(null, name);
            Assert.Equal(1, r.Searches);
        }

        [Fact]
        public void WindowsPathIncludesCurrentMachineAndUserPaths()
        {
            var paths = ProcessRunner.PathValues(target => target.ToString(), windows: true);
            Assert.Equal(new[] { "Process", "Machine", "User" }, paths);
        }

        [Fact]
        public void InstalledCliInANewUserPathIsAvailableAfterACachedMiss()
        {
            if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires Windows process APIs."); return; }
            var bin = Directory.CreateTempSubdirectory();
            try
            {
                string userPath = null;
                using var runner = new ProcessRunner(new NullLog(), target => target == EnvironmentVariableTarget.User ? userPath : null);
                string name = "test-provider-" + Guid.NewGuid().ToString("N");
                Assert.Null(runner.Resolve(null, name));
                var cli = Path.Combine(bin.FullName, name + ".cmd");
                var tools = Directory.CreateDirectory(Path.Combine(bin.FullName, "helpers"));
                File.WriteAllText(Path.Combine(tools.FullName, "path-test-helper.cmd"), "@echo off\r\necho found-helper\r\n");
                File.WriteAllText(cli, "@echo off\r\ncall path-test-helper.cmd\r\n");
                userPath = bin.FullName + Path.PathSeparator + tools.FullName;
                Assert.Equal(cli, runner.Resolve(null, name));
                var reply = runner.Run(new CliRequest { Exe = cli });
                Assert.True(reply.Ok);
                Assert.Equal("found-helper", reply.StdOut.Trim());
            }
            finally { bin.Delete(true); }
        }

        [Fact]
        public void TaskManagerDisabledRegistrationIsRecognized()
        {
            Assert.True(WindowsLoginItem.DisabledByExplorer(new byte[] { 3, 0, 0, 0 }));
            Assert.False(WindowsLoginItem.DisabledByExplorer(new byte[] { 2, 0, 0, 0 }));
            Assert.False(WindowsLoginItem.DisabledByExplorer(null));
        }

        [Fact]
        public void FinderLookupAndTerminalUseThePollingProfile()
        {
            var home = Directory.CreateTempSubdirectory();
            try
            {
                string bin = Path.Combine(home.FullName, ".nvm", "versions", "node", "v20.1.0", "bin");
                Directory.CreateDirectory(bin);
                Assert.Contains(bin, ProcessRunner.ManagerDirectories(home.FullName));
                Assert.Contains("unset -m 'CLAUDE*' 'ANTHROPIC*'", MacCliLogin.ProfileSetup("claude", _ => "ignored"));
                Assert.Equal("unset CODEX_HOME\n", MacCliLogin.ProfileSetup("codex", _ => null));
                Assert.Equal("export KIMI_CODE_HOME='/tmp/with space'\n", MacCliLogin.ProfileSetup("kimi", _ => "/tmp/with space"));
                Assert.True(AppPaths.WithinUnixRoot("/Users/me/TELEMETRY/test", "/Users/me/telemetry", mac: true));
                Assert.False(AppPaths.WithinUnixRoot("/Users/me/telemetry2", "/Users/me/telemetry", mac: true));
            }
            finally { home.Delete(true); }
        }

        [Fact]
        public void GuiPathIncludesUserCliDirectories()
        {
            if (OperatingSystem.IsWindows()) { Assert.Skip("Requires Unix filesystem or PATH semantics."); return; }
            var dirs = ProcessRunner.SearchDirectories();
            Assert.Contains(Path.Combine(Os.Home, ".local", "bin"), dirs);
            Assert.Contains("/opt/homebrew/bin", dirs);
        }

        [Fact]
        public void RunCapturesOutputAndDropsClaudeEnvironment()
        {
            Environment.SetEnvironmentVariable("CLAUDE_XPLAT_CANARY", "leak");
            var (exe, args) = Shell(OperatingSystem.IsWindows() ? "echo hello& set" : "echo hello; env");
            var res = new ProcessRunner(new NullLog()).Run(new CliRequest { Exe = exe, Args = args, TimeoutMs = 10000, DropEnvPrefixes = new[] { "CLAUDE" } });
            Assert.True(res.Ok, res.Describe());
            Assert.Contains("hello", res.StdOut);
            Assert.DoesNotContain("CLAUDE_XPLAT_CANARY", res.StdOut);
        }

        [Fact]
        public void TimeoutKillsWholeProcessTree()
        {
            var temp = Directory.CreateTempSubdirectory("limits-process-tree-");
            try
            {
                var (exe, args) = OperatingSystem.IsWindows()
                    ? Shell("ping -n 30 127.0.0.1 >nul")
                    : Shell("""sleep 30 & first=$!; sleep 31 & second=$!; echo "$first" > owned-pids; echo "$second" >> owned-pids; wait""");
                var sw = Stopwatch.StartNew();
                var res = new ProcessRunner(new NullLog()).Run(new CliRequest { Exe = exe, Args = args,
                    WorkingDirectory = temp.FullName, TimeoutMs = 700 });
                Assert.True(res.TimedOut);
                Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), sw.Elapsed.ToString());
                if (!OperatingSystem.IsWindows())
                {
                    var ids = File.ReadAllLines(Path.Combine(temp.FullName, "owned-pids")).Select(int.Parse).ToArray();
                    Assert.Equal(2, ids.Length);
                    Assert.True(SpinWait.SpinUntil(() => ids.All(IsGone), TimeSpan.FromSeconds(3)));
                }
            }
            finally { temp.Delete(true); }

            static bool IsGone(int pid)
            {
                try { using var child = Process.GetProcessById(pid); return child.HasExited; }
                catch (ArgumentException) { return true; }
            }
        }

        [Fact]
        public void StartErrorIsReported()
        {
            var res = new ProcessRunner(new NullLog()).Run(new CliRequest { Exe = Path.Combine(Path.GetTempPath(), "no-such-exe-" + Guid.NewGuid().ToString("N")) });
            Assert.NotNull(res.StartError);
            Assert.False(res.Ok);
        }
    }

    public class CollectorTests
    {
        sealed class FakeRunner : IProcessRunner
        {
            public string Exe = "/fake/claude", UsageResponse, UsageText = "", AuthStatus = "{\"loggedIn\":true}", AuthJson = "{\"loggedIn\":true,\"subscriptionType\":\"pro\"}";
            public readonly List<string> Calls = new List<string>();
            public string Resolve(string configured, string name) => Exe;
            public CliResult Run(CliRequest r)
            {
                string a = string.Join(" ", r.Args);
                Calls.Add(a);
                if (a.StartsWith("-p /usage")) return new CliResult { ExitCode = 0, StdOut = UsageText };
                if (a == "auth status --json") return new CliResult { ExitCode = 0, StdOut = AuthJson };
                if (a == "auth status") return new CliResult { ExitCode = 0, StdOut = AuthStatus };
                return new CliResult { StartError = "unexpected" };
            }
            public ICliSession Start(CliRequest r) { Calls.Add("session"); return new S(UsageResponse); }
            sealed class S : ICliSession
            {
                string line;
                public S(string usage) => line = usage == null ? null : "{\"type\":\"control_response\",\"response\":{\"request_id\":\"lw-usage\",\"subtype\":\"success\",\"response\":" + usage + "}}";
                public void WriteLine(string l) { }
                public string ReadLine(int t, out bool timedOut) { timedOut = false; var x = line; line = null; return x; }
                public string StdErrHint() => null;
                public void Dispose() { }
            }
        }

        sealed class Paths : IAppPaths
        {
            public string History;
            public string ConfigDirectory => Path.GetTempPath();
            public string TelemetryDirectory => Path.GetTempPath();
            public IEnumerable<string> ClaudeDesktopHistoryCandidates() => History == null ? Array.Empty<string>() : new[] { History };
        }

        static ServiceConfig Svc() { var s = ServiceConfig.ClaudeDefaults(); s.Enabled = true; return s; }

        [Fact]
        public void GetUsagePathWithAutomaticPlan()
        {
            var fake = new FakeRunner { UsageResponse = "{\"rate_limits\":{\"five_hour\":{\"utilization\":10},\"seven_day\":{\"utilization\":20}}}" };
            var c = new ClaudeCollector(fake, new Paths(), new NullLog());
            var s = c.Collect(Svc(), 1);
            Assert.Equal(SvcStatus.Ok, s.Status);
            Assert.Equal(2, s.Bars.Count);
            Assert.Equal("Pro", s.Plan);
            Assert.NotNull(s.LastAttemptAt);
            c.Collect(Svc(), 2);
            Assert.Equal(2, c.AuthQueries);   // get_usage не идентифицирует аккаунт; план повторно подтверждается
        }

        [Fact]
        public void FallsBackToUsageText()
        {
            var fake = new FakeRunner { UsageResponse = null, UsageText = "Current session: 5% used\nCurrent week (all models): 7% used" };
            var s = new ClaudeCollector(fake, new Paths(), new NullLog()).Collect(Svc(), 1);
            Assert.Equal(SvcStatus.Ok, s.Status);
            Assert.Contains(fake.Calls, x => x.StartsWith("-p /usage"));
            Assert.Equal(2, s.Bars.Count);
        }

        [Fact]
        public void MissingCliGivesPlaceholdersNotZero()
        {
            var fake = new FakeRunner { Exe = null };
            var s = new ClaudeCollector(fake, new Paths(), new NullLog()).Collect(Svc(), 1);
            Assert.Equal(SvcStatus.NoData, s.Status);
            Assert.All(s.Bars, b => { Assert.True(b.Placeholder); Assert.False(b.Used.HasValue); });
        }

        [Fact]
        public void LoggedOutUsesDesktopHistoryAndOffersLogin()
        {
            string hist = Path.Combine(Path.GetTempPath(), "hist-" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(hist, "{\"samples\":[{\"t\":" + DateTimeOffset.UtcNow.AddMinutes(-3).ToUnixTimeMilliseconds() + ",\"u\":{\"fh\":11,\"sd\":22}}]}");
            var fake = new FakeRunner { UsageResponse = null, UsageText = "Total cost: $0.00", AuthStatus = "{\"loggedIn\":false}" };
            var s = new ClaudeCollector(fake, new Paths { History = hist }, new NullLog()).Collect(Svc(), 1);
            Assert.Equal(ClaudeCollector.LoginAction, s.ActionId);
            Assert.Equal(SvcStatus.Ok, s.Status);
            Assert.Equal(new double?[] { 11, 22 }, s.Bars.Select(b => b.Used).ToArray());
            s.LastAttemptAt = DateTime.UtcNow;
            Assert.Equal("ok", QuotasProjection.ProjectProvider(s)["status"]);
        }
    }

    public class NetworkRecoveryTests
    {
        [Fact]
        public async Task OfflineRetryWaitsAndReconnectRunsThePendingCallback()
        {
            var checkedOffline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int offline = 1;
            using var recovery = new NetworkRecovery(() => fired.TrySetResult(),
                TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(70), () =>
                {
                    bool result = Volatile.Read(ref offline) != 0;
                    if (result) checkedOffline.TrySetResult();
                    return result;
                });
            var token = TestContext.Current.CancellationToken;
            recovery.SetFailures(true);
            await checkedOffline.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
            Assert.False(fired.Task.IsCompleted);
            Volatile.Write(ref offline, 0);
            recovery.NetworkMayBeBack();
            await fired.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
        }

        [Fact]
        public async Task ReconnectEventsCoalesceAndStopWhenTheFailureClears()
        {
            var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int calls = 0;
            using var recovery = new NetworkRecovery(() => { Interlocked.Increment(ref calls); fired.TrySetResult(); },
                TimeSpan.FromMilliseconds(80), TimeSpan.FromSeconds(30));
            recovery.NetworkMayBeBack();
            recovery.SetFailures(true);
            for (int i = 0; i < 8; i++) recovery.NetworkMayBeBack();
            await fired.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            recovery.NetworkMayBeBack();
            recovery.SetFailures(false);
            recovery.NetworkMayBeBack();
            await Task.Delay(150, TestContext.Current.CancellationToken);
            Assert.Equal(1, Volatile.Read(ref calls));
        }

        [Fact]
        public async Task PersistentFailureRetriesEvenWithoutAnOsNotification()
        {
            var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var recovery = new NetworkRecovery(() => fired.TrySetResult(), TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(50));
            recovery.SetFailures(true);
            await fired.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        }
    }

    public class WakeDetectorTests
    {
        [Fact]
        public void DetectsGapBetweenTicks()
        {
            var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var w = new WakeDetector(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20), () => now, startTimer: false);
            TimeSpan? slept = null;
            w.Woke += s => slept = s;
            now = now.AddSeconds(5); w.Tick();
            Assert.Null(slept);
            now = now.AddSeconds(14); w.Tick();   // задержка таймера под нагрузкой — не сон
            Assert.Null(slept);
            now = now.AddMinutes(30); w.Tick();
            Assert.NotNull(slept);
            Assert.Equal(1, w.WakeCount);
            Assert.True(w.WokeWithin(TimeSpan.FromSeconds(45)));
            now = now.AddSeconds(44);
            Assert.True(w.WokeWithin(TimeSpan.FromSeconds(45)));
            now = now.AddSeconds(1);
            Assert.False(w.WokeWithin(TimeSpan.FromSeconds(45)));
        }
    }

    [Collection(typeof(LocalClockCollection))]
    public class TelemetryWriterTests
    {
        static string NewDir() => Path.Combine(Path.GetTempPath(), "xplat-tele-" + Guid.NewGuid().ToString("N"));

        static bool WaitFor(Func<bool> cond, int ms = 5000)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms) { if (cond()) return true; Thread.Sleep(20); }
            return cond();
        }

        [Fact]
        public void PublishesPrivatelyAndAtomically()
        {
            string dir = NewDir();
            using var w = TelemetrySinks.Create(dir, fixture: true);
            w.Submit(t => "{\"n\":1}");
            Assert.True(WaitFor(() => w.PublishedCount == 1), w.LastError);
            w.Submit(t => "{\"n\":2}");
            Assert.True(WaitFor(() => w.PublishedCount == 2), w.LastError);   // не чаще раза в секунду, но доходит
            Assert.Equal("{\"n\":2}", File.ReadAllText(w.TargetPath));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(w.TargetPath));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir));
            }
        }

        [Fact]
        public void SecondWriterPublishesPendingValueAfterOwnerExits()
        {
            string dir = NewDir();
            using var a = TelemetrySinks.Create(dir, fixture: true);
            a.Submit(t => "{}");
            Assert.True(WaitFor(() => a.PublishedCount == 1), a.LastError);
            using var b = TelemetrySinks.Create(dir, fixture: true);
            b.Submit(_ => "{\"second\":true}");
            Assert.True(WaitFor(() => b.LastError == "writer_already_running"), b.LastError);
            a.Dispose();
            Assert.True(WaitFor(() => b.PublishedCount == 1), b.LastError);
            Assert.Equal("{\"second\":true}", File.ReadAllText(b.TargetPath));
        }

        [Fact]
        public void FixtureCannotWriteIntoLiveDirectory()
        {
            Assert.ThrowsAny<ArgumentException>(() => TelemetrySinks.Create(AppPaths.StandardTelemetryDirectory(), fixture: true));
            if (OperatingSystem.IsWindows())
            {
                const string variable = "DESKTOP_WIDGETS_TELEMETRY_DIR";
                var saved = Environment.GetEnvironmentVariable(variable);
                try
                {
                    Environment.SetEnvironmentVariable(variable, null);
                    Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "DesktopWidgets", "telemetry"), new AppPaths().TelemetryDirectory);
                }
                finally { Environment.SetEnvironmentVariable(variable, saved); }
            }
        }

        [Fact]
        public void UnixRefusesSharedDirectoryAndSymlinkTarget()
        {
            if (OperatingSystem.IsWindows()) { Assert.Skip("Requires Unix filesystem or PATH semantics."); return; }
            string dir = NewDir();
            Directory.CreateDirectory(dir);
            File.SetUnixFileMode(dir, (UnixFileMode)Convert.ToInt32("755", 8));
            using (var w = TelemetrySinks.Create(dir, fixture: true))
                Assert.True(WaitFor(() => w.LastError == "access_denied"), w.LastError);

            string dir2 = NewDir();
            Directory.CreateDirectory(dir2);
            File.SetUnixFileMode(dir2, (UnixFileMode)Convert.ToInt32("700", 8));
            string victim = Path.Combine(Path.GetTempPath(), "victim-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(victim, "keep");
            File.CreateSymbolicLink(Path.Combine(dir2, "quotas-snapshot.json"), victim);
            using (var w = TelemetrySinks.Create(dir2, fixture: true))
            {
                w.Submit(t => "{}");
                Assert.True(WaitFor(() => w.LastError == "access_denied"), w.LastError);
            }
            Assert.Equal("keep", File.ReadAllText(victim));
        }

        [Fact]
        public void InvalidTelemetryDirectoryLeavesAnObservableInactivePublisher()
        {
            var log = new NullLog();
            using var sink = TelemetrySinks.ForApp("relative", false, log);
            Assert.Equal("invalid_directory", sink.LastError);
            Assert.False(sink.Submit(_ => "{}"));
            var options = DesktopWidgets.Limits.App.Options.Parse(new[] { "--telemetry-dir", "" });
            using var empty = TelemetrySinks.ForApp(new AppPaths(options.TelemetryDir).TelemetryDirectory, false, log);
            Assert.Equal("invalid_directory", empty.LastError);
            Assert.Contains(log.Lines, line => line.Contains("invalid_directory"));
        }

        [Fact]
        public void PublisherHeartbeatEndToEndIsContractShaped()
        {
            string dir = NewDir();
            using var pub = new QuotasPublisher(TelemetrySinks.Create(dir, fixture: true), fixture: true, refreshSeconds: 300);
            pub.Configure(new[] { "claude" }, 300);
            Assert.True(WaitFor(() => File.Exists(Path.Combine(dir, "quotas-snapshot.json"))), pub.Sink.LastError);
            var doc = Json.Obj(Json.Parse(File.ReadAllText(Path.Combine(dir, "quotas-snapshot.json"))));
            Assert.Equal("1.0.0", doc["schemaVersion"]);
            Assert.Equal("fixture", doc["mode"]);
            Assert.Equal("limits-widget", doc["source_id"]);
            Assert.Equal(10000, doc["heartbeat_interval_ms"]);
        }
    }
}
