using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DesktopWidgets.Limits.App;
using DesktopWidgets.Limits.Core;
using DesktopWidgets.Limits.Platform;
using Xunit;

namespace DesktopWidgets.Limits.Tests;

public class ControllerNetworkTests
{
    sealed class RecordingRunner(IProcessRunner successful = null) : IProcessRunner
    {
        public readonly ConcurrentDictionary<string, int> Attempts = new();
        public bool Fail = successful == null;
        public Action<int> OnResolve { get; init; }

        public string Resolve(string configured, string name)
        {
            int attempt = Attempts.AddOrUpdate(name, 1, (_, count) => count + 1);
            OnResolve?.Invoke(attempt);
            return Fail ? throw new IOException("Synthetic failed poll") : successful.Resolve(configured, name);
        }

        public CliResult Run(CliRequest request) => successful.Run(request);
        public ICliSession Start(CliRequest request) => successful.Start(request);
    }

    [Fact]
    public async Task PreviousObservationKeepsRecoveryArmedUntilFreshDataArrives()
    {
        var dir = Directory.CreateTempSubdirectory("limits-recovery-success-");
        try
        {
            string usage = Path.Combine(dir.FullName, "usage.json");
            File.WriteAllText(usage, """{"rate_limits":{"five_hour":{"utilization":10},"seven_day":{"utilization":20}}}""");
            var runner = new RecordingRunner(new FixtureRunner(usage));
            var state = new StateStore(dir.FullName);
            Assert.True(state.TrySetProviders(new Dictionary<string, bool?> { ["claude"] = true }));
            var paths = new AppPaths(Path.Combine(dir.FullName, "telemetry"), dir.FullName, claudeCliStatePath: "");
            using var controller = new Controller(new Options(), paths, state, runner, () => false,
                new WakeDetector(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20), startTimer: false));
            await controller.PollScheduledAsync();
            Assert.Equal(SvcStatus.Ok, controller.Last("claude").Status);
            runner.Fail = true;
            await controller.PollScheduledAsync();
            Assert.Equal(SvcStatus.Error, controller.Last("claude").Status);
            await controller.RetryNetworkAsync();
            Assert.Equal(3, runner.Attempts["claude"]);

            runner.Fail = false;
            await controller.RetryNetworkAsync();
            Assert.Equal(SvcStatus.Ok, controller.Last("claude").Status);
            await controller.RetryNetworkAsync();
            Assert.Equal(4, runner.Attempts["claude"]);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OfflineScheduledAndWakePollsDeferAllProvidersUntilRecovery(bool slept, bool wakeTimerFirst)
    {
        var dir = Directory.CreateTempSubdirectory("limits-offline-poll-");
        try
        {
            var now = DateTime.UtcNow;
            bool offline = true;
            using var wake = new WakeDetector(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20), () => now, startTimer: false);
            var runner = new RecordingRunner();
            using var controller = Create(dir.FullName, runner, () => offline, wake);
            int woke = 0;
            controller.WokeUp += _ => woke++;
            if (slept) now = now.AddHours(1);
            if (wakeTimerFirst) wake.Tick();

            await controller.PollScheduledAsync();
            Assert.Equal(slept ? 1 : 0, woke);
            Assert.Empty(runner.Attempts);
            Assert.Equal(0, controller.Collections);

            offline = false;
            now = now.AddSeconds(45);
            await controller.RetryNetworkAsync();
            Assert.Equal(controller.Services.Count, controller.Collections);
            AssertEachProviderPolled(controller, runner, 1);
            await controller.RetryNetworkAsync();
            AssertEachProviderPolled(controller, runner, 1);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlineWakeSchedulesOnePollAndUnclassifiedErrorsRetryWithinWakeWindow(bool wakeTimerFirst)
    {
        var dir = Directory.CreateTempSubdirectory("limits-wake-poll-");
        try
        {
            long ticks = DateTime.UtcNow.Ticks;
            using var wake = new WakeDetector(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20),
                () => new DateTime(Interlocked.Read(ref ticks), DateTimeKind.Utc), startTimer: false);
            var runner = new RecordingRunner();
            using var controller = Create(dir.FullName, runner, () => false, wake);
            Interlocked.Add(ref ticks, TimeSpan.FromHours(1).Ticks);
            if (wakeTimerFirst) wake.Tick();
            await controller.PollScheduledAsync();
            var token = TestContext.Current.CancellationToken;
            async Task WaitForWakePoll()
            {
                while (controller.IsRefreshing) await Task.Delay(10, token);
            }
            await WaitForWakePoll().WaitAsync(TimeSpan.FromSeconds(3), token);
            Assert.Equal(1, wake.WakeCount);
            AssertEachProviderPolled(controller, runner, 1);

            // Leave the 45-second window before retrying. The first attempt already armed recovery.
            Interlocked.Add(ref ticks, TimeSpan.FromSeconds(45).Ticks);
            await controller.RetryNetworkAsync();
            AssertEachProviderPolled(controller, runner, 2);
            await controller.RetryNetworkAsync();
            AssertEachProviderPolled(controller, runner, 2);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("antigravity")]
    [InlineData("kimi")]
    public void EmptyResponsesAndUnclassifiedErrorsAreRetryCandidates(string id)
    {
        var snapshot = new ServiceSnapshot { Id = id, Status = SvcStatus.NoData };
        snapshot.Bars.Add(new LimitBar { Placeholder = true });
        Assert.True(Controller.IsNetworkRetryCandidate(snapshot));
        snapshot.Bars.Add(new LimitBar { Used = 0 });
        Assert.False(Controller.IsNetworkRetryCandidate(snapshot));
        snapshot.Status = SvcStatus.Error;
        Assert.True(Controller.IsNetworkRetryCandidate(snapshot));
    }

    [Theory]
    [InlineData("claude-login", null)]
    [InlineData("codex-login", null)]
    [InlineData("kimi-login", null)]
    [InlineData(null, "нет CLI")]
    public void LoginActionsAndMissingCliAreNotRetriedEvenOnError(string actionId, string statusText)
    {
        var snapshot = new ServiceSnapshot { Status = SvcStatus.Error, StatusText = statusText, ActionId = actionId };
        Assert.False(Controller.IsNetworkRetryCandidate(snapshot));
    }

    [Theory]
    [InlineData("antigravity", "нет CLI")]
    [InlineData("antigravity", "нужен вход")]
    [InlineData("antigravity", "нет входа в CLI")]
    [InlineData("antigravity", "версия CLI не подходит")]
    [InlineData("codex", "подписка недоступна")]
    [InlineData("kimi", "сервер отключён")]
    public void DeterministicNoDataWithoutAnActionDoesNotArmRecovery(string id, string statusText)
    {
        var snapshot = new ServiceSnapshot { Id = id, Status = SvcStatus.NoData, StatusText = statusText, ActionId = null };
        Assert.False(Controller.IsNetworkRetryCandidate(snapshot));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangingClaudeDesktopSessionRequestsRefreshAndDiscardsInFlightResult(bool initiallyAllowed)
    {
        var dir = Directory.CreateTempSubdirectory("limits-desktop-session-");
        try
        {
            string usage = Path.Combine(dir.FullName, "usage.json");
            File.WriteAllText(usage, """{"rate_limits":{"five_hour":{"utilization":10}}}""");
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            var runner = new RecordingRunner(new FixtureRunner(usage))
            {
                OnResolve = attempt =>
                {
                    if (attempt != 1) return;
                    entered.SetResult();
                    if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                }
            };
            var paths = new AppPaths(Path.Combine(dir.FullName, "telemetry"), dir.FullName, claudeCliStatePath: "");
            var state = new StateStore(dir.FullName);
            bool SaveDesktopSession(bool allow) => state.TryApplySettings("auto", 1, 1, false, 300,
                new Dictionary<string, ProviderPreferences> { ["claude"] = new(true, true, null, null, null, AllowDesktopSession: allow) });
            Assert.True(SaveDesktopSession(initiallyAllowed));
            using var controller = new Controller(new Options { FixtureUsage = usage }, paths, state, runner,
                () => false, new WakeDetector(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20), startTimer: false));
            Assert.Equal(initiallyAllowed, Assert.Single(controller.Services).AllowDesktopSession);
            Assert.False(controller.ApplySettings(state));

            var polling = controller.RefreshAsync();
            var token = TestContext.Current.CancellationToken;
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                Assert.True(SaveDesktopSession(!initiallyAllowed));
                Assert.True(controller.ApplySettings(state));
                Assert.Equal(!initiallyAllowed, Assert.Single(controller.Services).AllowDesktopSession);
                Assert.False(controller.ApplySettings(state));
                await controller.RefreshAsync();
            }
            finally { release.Set(); }
            await polling.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(2, runner.Attempts["claude"]);
            Assert.Equal(1, controller.Collections);
            Assert.Equal(2, controller.Last("claude").Generation);
        }
        finally { dir.Delete(true); }
    }

    static Controller Create(string dir, RecordingRunner runner, Func<bool> offline, WakeDetector wake)
    {
        var state = new StateStore(dir);
        var enabled = new Dictionary<string, bool?> { ["claude"] = true, ["codex"] = true, ["antigravity"] = true, ["kimi"] = true };
        Assert.True(state.TrySetProviders(enabled));
        var controller = new Controller(new Options(), new AppPaths(Path.Combine(dir, "telemetry"), dir, claudeCliStatePath: ""),
            state, runner, offline, wake);
        Assert.Equal(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? 4 : 2, controller.Services.Count);
        return controller;
    }

    static void AssertEachProviderPolled(Controller controller, RecordingRunner runner, int count)
    {
        Assert.Equal(controller.Services.Count, runner.Attempts.Count);
        Assert.All(controller.Services.Select(service => service.Id), id =>
        {
            Assert.Equal(count, runner.Attempts[Controller.ExecutableName(id)]);
            Assert.Equal(SvcStatus.Error, controller.Last(id).Status);
        });
    }
}
