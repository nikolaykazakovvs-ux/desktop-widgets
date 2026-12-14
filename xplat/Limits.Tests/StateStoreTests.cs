using System;
using System.Collections.Generic;
using System.IO;
using DesktopWidgets.Limits.App;
using DesktopWidgets.Limits.Core;
using DesktopWidgets.Limits.Menu;
using Xunit;

namespace DesktopWidgets.Limits.Tests;

public class StateStoreTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ClaudeDesktopOptInRoundTripsAndLegacyWritesKeepIt(bool optedIn)
    {
        var directory = Directory.CreateTempSubdirectory("limits-desktop-opt-in-");
        try
        {
            var state = new StateStore(directory.FullName);
            Assert.Null(state.Preferences("claude").AllowDesktopSession);
            var preferences = new Dictionary<string, ProviderPreferences>
            {
                ["claude"] = new(true, true, null, null, null, AllowDesktopSession: optedIn),
                ["codex"] = new(true, true, null, null, null, AllowDesktopSession: true)
            };
            Assert.True(state.TryApplySettings("auto", .95, 1, false, null, preferences));
            state = new StateStore(directory.FullName);
            Assert.Equal(optedIn, state.Preferences("claude").AllowDesktopSession);
            var claude = ServiceConfig.ClaudeDefaults();
            state.ApplyServiceSettings(claude);
            Assert.Equal(optedIn, claude.AllowDesktopSession);

            preferences["claude"] = new(true, false, "Team", null, null, "claude-test");
            Assert.True(state.TryApplySettings("dark", .95, 1, false, null, preferences));
            var document = Json.Parse(File.ReadAllText(state.ConfigPath));
            Assert.Equal(optedIn, Json.Bool(Json.Get(document, "services.claude.allowDesktopSession")));
            Assert.Null(Json.Get(document, "services.codex.allowDesktopSession"));
            var stored = new StateStore(directory.FullName).Preferences("claude");
            Assert.Equal(optedIn, stored.AllowDesktopSession);
            Assert.Equal("claude-test", stored.Command);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void UnreadableStartupDoesNotApplyFallbackPlacementAfterFileIsReleased()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(dir.FullName, "state.json");
            const string original = """{"left":87,"top":23,"theme":"dark","checkUpdates":false,"autoInstallUpdates":true,"future":{"key":7},"services":{"kimi":{"enabled":true}}}""";
            File.WriteAllText(path, original);
            StateStore state;
            using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                state = new StateStore(dir.FullName);
                Assert.Null(state.Left);
            }
            state.SavePosition(0, 0);
            Assert.Equal(original, File.ReadAllText(path));
            string backup = Path.Combine(dir.FullName, "state.prev.json");
            Assert.False(File.Exists(backup));
            Assert.False(state.CheckUpdates);
            Assert.True(state.AutoInstallUpdates);
            Assert.Equal(87, state.Left);
            Assert.Equal(23, state.Top);
            Assert.True(state.Preferences("kimi").Enabled);
            state.SavePosition(21, 42);
            var next = new StateStore(dir.FullName);
            Assert.Equal(original, File.ReadAllText(backup));
            var migrated = Json.Parse(File.ReadAllText(path));
            Assert.Equal(1, Json.Num(Json.Get(migrated, "schemaVersion")));
            Assert.Equal(7, Json.Num(Json.Get(Json.Get(migrated, "future"), "key")));
            Assert.Equal(21, next.Left);
            Assert.Equal("dark", next.Theme);
            Assert.True(next.Preferences("kimi").Enabled);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void CleanInstallRequiresExplicitProvidersAcrossFirstSaveAndOldMacDefaultsArePreserved()
    {
        var temp = Directory.CreateTempSubdirectory("limits-provider-defaults-");
        try
        {
            string path = Path.Combine(temp.FullName, "widget");
            var fresh = new StateStore(path);
            string[] ids = ["claude", "codex", "kimi", "antigravity"];
            Assert.All(ids, id => Assert.False(fresh.Preferences(id).Enabled));
            fresh.Save();
            var restarted = new StateStore(path);
            Assert.All(ids, id => Assert.False(restarted.Preferences(id).Enabled));
            Assert.True(restarted.Preferences("claude", fixture: true).Enabled);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(fresh.ConfigPath));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(path));
            }

            File.WriteAllText(fresh.ConfigPath, """{"theme":"dark","services":{"codex":{"enabled":false}}}""");
            var legacy = new StateStore(path);
            Assert.True(legacy.Preferences("claude").Enabled);
            Assert.Equal(OperatingSystem.IsMacOS(), legacy.Preferences("kimi").Enabled);
            Assert.Equal(OperatingSystem.IsMacOS(), legacy.Preferences("antigravity").Enabled);
            Assert.False(legacy.Preferences("codex").Enabled);
            legacy.SavePosition(12, 12);
            Assert.True(new StateStore(path).Preferences("claude").Enabled);
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public void LegacyLayoutsOpenAsTabsAndRememberOnlyExplicitProviderChoices()
    {
        var directory = Directory.CreateTempSubdirectory("limits-layout-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "state.json"), """{"compact":true,"futureOption":21}""");
            var state = new StateStore(directory.FullName);
            Assert.Equal(WidgetLayout.Tabs, state.Layout);
            Assert.Null(state.SelectedProvider);
            state.SelectProvider("kimi");
            state.SetLayout(WidgetLayout.Feed);
            var restored = new StateStore(directory.FullName);
            Assert.True(restored.Compact);
            Assert.Equal(WidgetLayout.Feed, restored.Layout);
            Assert.Equal("kimi", restored.SelectedProvider);
            Assert.Equal(21, Json.Get(Json.Parse(File.ReadAllText(state.ConfigPath)), "futureOption"));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void SavingSubscriptionsWithoutAnIntervalOverridePreservesTheLaunchDefault()
    {
        var directory = Directory.CreateTempSubdirectory("limits-interval-");
        try
        {
            var state = new StateStore(directory.FullName);
            var provider = new Dictionary<string, ProviderPreferences> { ["kimi"] = new(true, true, "Max", null, null) };
            Assert.True(state.TryApplySettings(state.Theme, .95, 1, false, null, provider));
            var keys = Json.Obj(Json.Parse(File.ReadAllText(state.ConfigPath)));
            Assert.False(keys.ContainsKey("refreshSeconds"));
            Assert.Null(new StateStore(directory.FullName).RefreshSeconds);

            Assert.True(state.TryApplySettings(state.Theme, .95, 1, false, 120, provider));
            Assert.Equal(120, new StateStore(directory.FullName).RefreshSeconds);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void WidgetSavesPreserveManualEditsToKnownAndUnknownFields()
    {
        var directory = Directory.CreateTempSubdirectory("limits-state-");
        try
        {
            var state = new StateStore(directory.FullName);
            state.Save();
            File.WriteAllText(state.ConfigPath, """
                { "theme": "dark", "futureFlag": true, "services": { "kimi": { "otherOption": "keep" } } }
                """);

            state.SavePosition(21, 34);
            var provider = new Dictionary<string, ProviderPreferences> { ["kimi"] = new(true, false, "Max", null, null) };
            Assert.True(state.TryApplySettings(state.Theme, .85, 1, true, 120, provider));
            state.Save();

            var doc = Json.Parse(File.ReadAllText(state.ConfigPath));
            Assert.Equal("dark", Json.Get(doc, "theme"));
            Assert.Equal(true, Json.Get(doc, "futureFlag"));
            Assert.Equal("keep", Json.Get(doc, "services.kimi.otherOption"));
            Assert.Equal("Max", Json.Get(doc, "services.kimi.plan"));
            Assert.Equal(21, Json.Get(doc, "left"));

            File.WriteAllText(state.ConfigPath, "{");
            state.SavePosition(99, 99);
            Assert.Equal("{", File.ReadAllText(state.ConfigPath));
            var restarted = new StateStore(directory.FullName);
            Assert.Equal("{", File.ReadAllText(Assert.Single(Directory.GetFiles(directory.FullName, "state.json.corrupt-*"))));
            restarted.SavePosition(99, 99);
            Assert.Equal(99, new StateStore(directory.FullName).Left);
        }
        finally { directory.Delete(true); }
    }
}
