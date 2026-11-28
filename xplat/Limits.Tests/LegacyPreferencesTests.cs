using System.IO;
using DesktopWidgets.Limits.App;
using DesktopWidgets.Limits.Core;
using Xunit;

namespace DesktopWidgets.Limits.Tests;

public class LegacyPreferencesTests
{
    [Fact]
    public void ImportCopiesDisplayAndSourceChoicesOnlyAndNeverOverwritesAProfile()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string target = Path.Combine(root.FullName, "new");
            string config = """{"order":["kimi","codex"],"hotkey":"Ctrl+Shift+L","services":{"kimi":{"enabled":true,"title":"Kimi Code","command":"my-kimi","startServer":false,"timeoutSeconds":12,"plan":"Max","secret":"PRIVATE-CANARY"}}}""";
            string state = """{"left":12,"top":17,"theme":"dark","hidden":true,"cardOrder":[],"cache":{"kimi":"PRIVATE-CANARY"}}""";
            File.WriteAllText(Path.Combine(root.FullName, "config.json"), config);
            File.WriteAllText(Path.Combine(root.FullName, "state.json"), state);
            LegacyPreferences.Import(root.FullName, target);
            var store = new StateStore(target);
            Assert.Equal("Ctrl+Shift+L", store.Hotkey);
            Assert.True(store.Hidden);
            Assert.Equal(12, store.Left);
            Assert.Equal(new[] { "kimi", "codex" }, store.CardOrder);
            var kimi = ServiceConfig.KimiDefaults();
            store.ApplyServiceSettings(kimi);
            Assert.True(kimi.Enabled);
            Assert.Equal("my-kimi", kimi.Command);
            Assert.False(kimi.StartServer);
            Assert.Equal(12, kimi.TimeoutSeconds);
            Assert.False(store.Preferences("claude").Enabled);
            Assert.DoesNotContain("PRIVATE-CANARY", File.ReadAllText(store.ConfigPath));
            Assert.Throws<IOException>(() => LegacyPreferences.Import(root.FullName, target));
            Assert.Equal(state, File.ReadAllText(Path.Combine(root.FullName, "state.json")));
        }
        finally { root.Delete(true); }
    }
}
