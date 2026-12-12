using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DesktopWidgets.Limits.App;
using DesktopWidgets.Limits.Core;
using DesktopWidgets.Limits.Platform;
using Xunit;

namespace DesktopWidgets.Limits.Tests;

// Подключение CLI к виджету: новое устройство с уже авторизованным CLI не должно оставаться пустым.
public class ConnectionTests
{
    sealed class Runner(bool loggedIn) : IProcessRunner
    {
        public int Sessions;
        public string Resolve(string configured, string name) => configured ?? (name == "claude" ? "/fake/claude" : null);
        public CliResult Run(CliRequest r) => new CliResult
        {
            ExitCode = 0,
            StdOut = string.Join(" ", r.Args) switch
            {
                "auth status --json" => loggedIn ? "{\"loggedIn\":true,\"subscriptionType\":\"max\"}" : "{\"loggedIn\":false}",
                "auth status" => loggedIn ? "{\"loggedIn\":true}" : "{\"loggedIn\":false}",
                _ => loggedIn ? "Current session: 5% used" : "Total cost: $0.00"
            }
        };
        public ICliSession Start(CliRequest r) { Sessions++; return new Session(loggedIn); }

        sealed class Session(bool loggedIn) : ICliSession
        {
            string line = loggedIn
                ? "{\"type\":\"control_response\",\"response\":{\"request_id\":\"lw-usage\",\"subtype\":\"success\",\"response\":{\"rate_limits\":{\"five_hour\":{\"utilization\":10},\"seven_day\":{\"utilization\":20}}}}}"
                : null;
            public void WriteLine(string l) { }
            public string ReadLine(int t, out bool timedOut) { timedOut = false; var x = line; line = null; return x; }
            public string StdErrHint() => null;
            public void Dispose() { }
        }
    }

    static (Controller Controller, StateStore State, DirectoryInfo Dir) Create(Runner runner)
    {
        var dir = Directory.CreateTempSubdirectory();
        var paths = new AppPaths(Path.Combine(dir.FullName, "telemetry"), dir.FullName, claudeCliStatePath: "");
        var state = new StateStore(dir.FullName);
        return (new Controller(new Options(), paths, state, runner), state, dir);
    }

    [Fact]
    public async Task FreshDeviceConnectsAuthorizedCliAutomatically()
    {
        var (controller, state, dir) = Create(new Runner(loggedIn: true));
        try
        {
            Assert.Empty(controller.Services);   // новое устройство: явного выбора ещё нет
            var results = await controller.DiscoverAsync(state);
            Assert.Equal(CliConnectionState.Connected, results.Single(r => r.Id == "claude").State);
            Assert.All(results.Where(r => r.Id != "claude"), r => Assert.Equal(CliConnectionState.NotFound, r.State));
            Assert.Equal(["claude"], controller.Services.Select(s => s.Id));
            Assert.True(state.HasProviderChoice("claude"));
            Assert.False(state.HasProviderChoice("codex"));   // не найденный CLI ищется снова при следующем запуске
            Assert.True(new StateStore(dir.FullName).Preferences("claude").Enabled);   // выбор сохранён в state.json
        }
        finally { controller.Dispose(); dir.Delete(true); }
    }

    [Fact]
    public async Task CliWithoutLoginIsReportedButNotConnected()
    {
        var (controller, state, dir) = Create(new Runner(loggedIn: false));
        try
        {
            var result = (await controller.DiscoverAsync(state)).Single(r => r.Id == "claude");
            Assert.Equal(CliConnectionState.NeedsLogin, result.State);
            Assert.Equal("/fake/claude", result.Executable);
            Assert.Empty(controller.Services);
            Assert.False(state.HasProviderChoice("claude"));
        }
        finally { controller.Dispose(); dir.Delete(true); }
    }

    [Fact]
    public async Task ExplicitlyDisconnectedServiceStaysDisconnected()
    {
        var runner = new Runner(loggedIn: true);
        var (controller, state, dir) = Create(runner);
        try
        {
            Assert.True(state.TrySetProviders(new Dictionary<string, bool?> { ["claude"] = false }));
            await controller.DiscoverAsync(state);
            Assert.Equal(0, runner.Sessions);   // выбор пользователя не перепроверяется при запуске
            Assert.Empty(controller.Services);
            var all = await controller.DiscoverAsync(state, includeDecided: true);   // «Найти CLI снова» показывает статус
            Assert.Equal(CliConnectionState.Connected, all.Single(r => r.Id == "claude").State);
            Assert.Empty(controller.Services);
        }
        finally { controller.Dispose(); dir.Delete(true); }
    }

    [Fact]
    public void ExplicitPathIsSavedAndClearedPerService()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var state = new StateStore(dir.FullName);
            Assert.True(state.TrySetProviders(new Dictionary<string, bool?> { ["kimi"] = true },
                commands: new Dictionary<string, string> { ["kimi"] = "/opt/kimi/bin/kimi" }));
            var next = new StateStore(dir.FullName);
            Assert.Equal("/opt/kimi/bin/kimi", next.ProviderCommand("kimi"));
            Assert.True(next.TrySetProviders(new Dictionary<string, bool?>(), commands: new Dictionary<string, string> { ["kimi"] = "" }));
            Assert.Null(new StateStore(dir.FullName).ProviderCommand("kimi"));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(SvcStatus.NoData, "нет CLI", null, CliConnectionState.NotFound)]
    [InlineData(SvcStatus.Error, "нужен вход", "codex-login", CliConnectionState.NeedsLogin)]
    [InlineData(SvcStatus.Ok, "12:00", null, CliConnectionState.Connected)]
    [InlineData(SvcStatus.Error, "ошибка", null, CliConnectionState.Failed)]
    public void SnapshotMapsToConnectionState(SvcStatus status, string text, string action, CliConnectionState expected)
    {
        var s = new ServiceSnapshot { Id = "codex", Status = status, StatusText = text, ActionId = action };
        Assert.Equal(expected, Controller.Classify("codex", "/x/codex", s).State);
    }
}
