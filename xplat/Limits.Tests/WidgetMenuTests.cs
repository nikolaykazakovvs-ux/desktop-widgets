using System;
using System.Collections.Generic;
using System.Linq;
using DesktopWidgets.Limits.Menu;
using Xunit;

namespace DesktopWidgets.Limits.Tests;

public class WidgetMenuTests
{
    static readonly KeyValuePair<string, string>[] Pages = { new("Claude — страница лимитов", "https://claude.ai/settings/usage") };

    static WidgetMenuEntry[] Compact(bool tray, bool updateAvailable = true, bool hasCustomOrder = true, bool hasUpdateError = true) =>
        WidgetMenu.Build(tray, true, true, true, connections: true, pages: Pages,
            updateAvailable: updateAvailable, hasCustomOrder: hasCustomOrder, hasUpdateError: hasUpdateError);

    [Fact]
    public void CardMenuStartsWithConnectionsAndDropsTheHeaderAndSettingsWindowDuplicates()
    {
        var card = Compact(false);
        Assert.Equal([
            WidgetCommand.Subscriptions, WidgetCommand.Separator,
            WidgetCommand.LockPosition, WidgetCommand.Compact, WidgetCommand.ResetOrder, WidgetCommand.Separator,
            WidgetCommand.Opacity, WidgetCommand.Scale, WidgetCommand.Separator,
            WidgetCommand.LaunchAtLogin, WidgetCommand.OpenConfig, WidgetCommand.OpenFolder, WidgetCommand.Separator,
            WidgetCommand.Updates, WidgetCommand.AppVersion, WidgetCommand.Separator, WidgetCommand.Quit], Commands(card));
        Assert.Equal("Подключения и подписки…", card[0].Label);
        var all = Flatten(card).ToArray();
        Assert.DoesNotContain(WidgetCommand.Refresh, all);
        Assert.DoesNotContain(WidgetCommand.AlwaysOnTop, all);
        Assert.DoesNotContain(WidgetCommand.Theme, all);
        Assert.DoesNotContain(WidgetCommand.OpenPage, all);
        Assert.DoesNotContain(WidgetCommand.Settings, all);
        Assert.DoesNotContain(WidgetCommand.ShowHide, all);
    }

    [Fact]
    public void TrayMenuKeepsVisibilityFirstAndTheHeaderCommandsTheCardMenuDropped()
    {
        var tray = Compact(true);
        Assert.Equal(WidgetCommand.ShowHide, tray[0].Command);
        Assert.Equal([
            WidgetCommand.ShowHide, WidgetCommand.Separator,
            WidgetCommand.Refresh, WidgetCommand.Subscriptions, WidgetCommand.Separator,
            WidgetCommand.AlwaysOnTop, WidgetCommand.LockPosition, WidgetCommand.Compact, WidgetCommand.ResetOrder, WidgetCommand.Theme,
            WidgetCommand.Separator, WidgetCommand.Opacity, WidgetCommand.Scale, WidgetCommand.Separator,
            WidgetCommand.LaunchAtLogin, WidgetCommand.OpenConfig, WidgetCommand.OpenFolder, WidgetCommand.Separator,
            WidgetCommand.Updates, WidgetCommand.AppVersion, WidgetCommand.Separator, WidgetCommand.Quit], Commands(tray));
        Assert.Equal("Скрыть виджет", tray[0].Label);
        Assert.Equal("Показать виджет", WidgetMenu.Build(true, false, true, true, connections: true)[0].Label);
        Assert.DoesNotContain(WidgetCommand.OpenPage, Flatten(tray));
        Assert.DoesNotContain(WidgetCommand.Settings, Flatten(tray));
    }

    [Fact]
    public void CardAndTrayShareTheBottomPartAndEveryCommandIsUnique()
    {
        var card = Compact(false);
        var tray = Compact(true);
        var cardBottom = Commands(card).SkipWhile(c => c != WidgetCommand.Opacity).ToArray();
        var trayBottom = Commands(tray).SkipWhile(c => c != WidgetCommand.Opacity).ToArray();
        Assert.Equal(cardBottom, trayBottom);
        Assert.Equal(["Прозрачность", "Размер"], card.Where(e => e.Stepper).Select(e => e.Label));
        foreach (var menu in new[] { card, tray })
        {
            var commands = Flatten(menu).Where(c => c != WidgetCommand.Separator).ToArray();
            Assert.Equal(commands.Length, commands.Distinct().Count());
        }
        Assert.Equal(Enum.GetValues<WidgetCommand>().Except([WidgetCommand.Separator, WidgetCommand.Settings, WidgetCommand.OpenPage]).Order(),
            Flatten(tray).Concat(Flatten(card)).Where(c => c != WidgetCommand.Separator).Distinct().Order());
    }

    [Fact]
    public void MenuIsFlatWithInlineSteppersAndOnlyUpdatesNested()
    {
        var menu = Compact(false);
        Assert.Equal([WidgetCommand.Updates], menu.Where(e => e.Children.Length > 0 && !e.Stepper).Select(e => e.Command));
        var opacity = menu.Single(e => e.Command == WidgetCommand.Opacity);
        Assert.True(opacity.Stepper);
        Assert.Equal([WidgetCommand.OpacityLess, WidgetCommand.OpacityMore], opacity.Children.Select(c => c.Command));
        var scale = menu.Single(e => e.Command == WidgetCommand.Scale);
        Assert.True(scale.Stepper);
        Assert.Equal([WidgetCommand.ScaleLess, WidgetCommand.ScaleMore], scale.Children.Select(c => c.Command));
        Assert.Equal(["Запускать при входе", "Файл настроек", "Папка виджета", "Обновления", "Версия приложения", "Выход"],
            menu.Where(e => e.Command is WidgetCommand.LaunchAtLogin or WidgetCommand.Updates or WidgetCommand.OpenConfig or
                WidgetCommand.OpenFolder or WidgetCommand.Quit or WidgetCommand.AppVersion).Select(e => e.Label));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompactMenuGroupsVersionAndUpdatesAndHasNoStraySeparatorsForAnyFlags(bool tray)
    {
        for (int flags = 0; flags < 64; flags++)
        {
            bool Has(int bit) => (flags & (1 << bit)) != 0;
            var menu = WidgetMenu.Build(tray, cardVisible: Has(0), supportsLaunchAtLogin: Has(1),
                supportsUpdates: Has(2), connections: true, updateAvailable: Has(3),
                hasCustomOrder: Has(4), hasUpdateError: Has(5));
            var commands = Commands(menu);
            WidgetCommand[] expected = Has(2)
                ? [WidgetCommand.OpenFolder, WidgetCommand.Separator, WidgetCommand.Updates,
                    WidgetCommand.AppVersion, WidgetCommand.Separator, WidgetCommand.Quit]
                : [WidgetCommand.OpenFolder, WidgetCommand.Separator, WidgetCommand.AppVersion,
                    WidgetCommand.Separator, WidgetCommand.Quit];
            Assert.Equal(expected, commands[^expected.Length..]);
            AssertNoStrayRulers(menu);
            foreach (var entry in menu.Where(e => e.Children.Length > 0))
                AssertNoStrayRulers(entry.Children);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResetOrderAppearsOnlyWhenTheOrderWasChanged(bool tray)
    {
        Assert.Contains(WidgetCommand.ResetOrder, Flatten(Compact(tray, hasCustomOrder: true)));
        Assert.DoesNotContain(WidgetCommand.ResetOrder, Flatten(Compact(tray, hasCustomOrder: false)));
        AssertNoStrayRulers(Compact(tray, hasCustomOrder: false));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void UpdatesSubmenuShowsInstallAndStatusOnlyWhenTheyHaveSomethingToSay(bool available, bool error)
    {
        var menu = Compact(false, updateAvailable: available, hasUpdateError: error);
        var updates = menu.Single(e => e.Command == WidgetCommand.Updates);
        var expected = new List<WidgetCommand>();
        if (available) expected.Add(WidgetCommand.InstallUpdate);
        expected.AddRange([WidgetCommand.CheckUpdate, WidgetCommand.ArchiveUpdate, WidgetCommand.Separator,
            WidgetCommand.CheckAutomatically, WidgetCommand.InstallAutomatically]);
        if (error) expected.AddRange([WidgetCommand.Separator, WidgetCommand.UpdateStatus]);
        Assert.Equal(expected, updates.Children.Select(c => c.Command));
        Assert.Equal(["Проверить сейчас", "Установить из архива…", "Проверять автоматически", "Устанавливать автоматически"],
            updates.Children.Where(c => c.Command is WidgetCommand.CheckUpdate or WidgetCommand.ArchiveUpdate or
                WidgetCommand.CheckAutomatically or WidgetCommand.InstallAutomatically).Select(c => c.Label));
        Assert.DoesNotContain(updates.Children, c => c.Command == WidgetCommand.AppVersion);
        Assert.DoesNotContain(updates.Children, c => c.Label != null && c.Label.StartsWith("Версия", StringComparison.Ordinal));
        AssertNoStrayRulers(updates.Children);
        AssertNoStrayRulers(menu);
    }

    [Fact]
    public void CompactMenuIgnoresQuotaPagesBecauseTheyLiveInTheConnectionsWindow()
    {
        Assert.DoesNotContain(WidgetCommand.OpenPage, Flatten(WidgetMenu.Build(false, true, true, true, connections: true, pages: Pages)));
    }

    [Fact]
    public void ClassicHostKeepsItsMenuUnchangedWhateverTheCompactFlagsSay()
    {
        var expectedCard = new[]
        {
            WidgetCommand.Refresh, WidgetCommand.Separator,
            WidgetCommand.AlwaysOnTop, WidgetCommand.LockPosition, WidgetCommand.Compact, WidgetCommand.ResetOrder, WidgetCommand.Theme,
            WidgetCommand.Subscriptions, WidgetCommand.Settings, WidgetCommand.Separator,
            WidgetCommand.Opacity, WidgetCommand.Scale, WidgetCommand.Separator,
            WidgetCommand.LaunchAtLogin, WidgetCommand.Updates, WidgetCommand.OpenConfig, WidgetCommand.OpenFolder, WidgetCommand.Separator,
            WidgetCommand.Quit
        };
        var classic = WidgetMenu.Build(false, true, true, true);
        Assert.Equal(expectedCard, Commands(classic));
        Assert.Equal(Commands(classic), Commands(WidgetMenu.Build(false, true, true, true, updateAvailable: false, hasCustomOrder: false, hasUpdateError: true)));
        Assert.Equal(Commands(classic), Commands(WidgetMenu.Build(false, true, true, true, connections: false, pages: null,
            updateAvailable: true, hasCustomOrder: false, hasUpdateError: false)));

        var updates = classic.Single(e => e.Command == WidgetCommand.Updates);
        Assert.Equal([WidgetCommand.CheckUpdate, WidgetCommand.InstallUpdate, WidgetCommand.ArchiveUpdate, WidgetCommand.Separator,
            WidgetCommand.CheckAutomatically, WidgetCommand.InstallAutomatically, WidgetCommand.Separator, WidgetCommand.UpdateStatus],
            updates.Children.Select(c => c.Command));
        Assert.Equal("Версия приложения", updates.Children.Last().Label);
        Assert.DoesNotContain(WidgetCommand.AppVersion, Flatten(classic));

        var tray = WidgetMenu.Build(true, true, true, true, connections: false,
            updateAvailable: true, hasCustomOrder: false, hasUpdateError: true);
        Assert.Equal([WidgetCommand.ShowHide, WidgetCommand.Separator], Commands(tray).Take(2));
        Assert.Equal(expectedCard, Commands(tray).Skip(2));
        Assert.Contains(classic, e => e.Command == WidgetCommand.Subscriptions && e.Label == "Подписки…");
        Assert.Contains(classic, e => e.Command == WidgetCommand.Settings);
        Assert.Equal("Непрозрачность фона", classic.Single(e => e.Command == WidgetCommand.Opacity).Label);
    }

    [Fact]
    public void QuotaPagesBecomeOpenPageRowsWithTheirAddress()
    {
        var menu = WidgetMenu.Build(false, true, false, pages: Pages.Append(new("Без ссылки", null)));
        var page = Assert.Single(menu, e => e.Command == WidgetCommand.OpenPage);
        Assert.Equal("https://claude.ai/settings/usage", page.Argument);
        Assert.Equal("Непрозрачность фона · 95 % — меньше", WidgetMenu.StepLabel("Непрозрачность фона", "95 %", false));
    }

    [Fact]
    public void VisibilityAndLoginItemFollowTheHost()
    {
        Assert.Equal("Показать виджет", WidgetMenu.Build(true, false, false)[0].Label);
        Assert.Equal("Скрыть виджет", WidgetMenu.Build(true, true, false)[0].Label);
        Assert.DoesNotContain(WidgetCommand.Updates, Flatten(WidgetMenu.Build(true, false, true)));
        Assert.DoesNotContain(WidgetCommand.LaunchAtLogin, Flatten(WidgetMenu.Build(false, true, false)));
        Assert.DoesNotContain(WidgetCommand.Updates, Flatten(WidgetMenu.Build(true, false, true, connections: true)));
        Assert.DoesNotContain(WidgetCommand.LaunchAtLogin, Flatten(WidgetMenu.Build(false, true, false, true, connections: true)));
    }

    static void AssertNoStrayRulers(IEnumerable<WidgetMenuEntry> entries)
    {
        var commands = entries.Select(e => e.Command).ToArray();
        Assert.NotEqual(WidgetCommand.Separator, commands.First());
        Assert.NotEqual(WidgetCommand.Separator, commands.Last());
        for (int i = 1; i < commands.Length; i++)
            Assert.False(commands[i] == WidgetCommand.Separator && commands[i - 1] == WidgetCommand.Separator, "два разделителя подряд");
    }

    static WidgetCommand[] Commands(IEnumerable<WidgetMenuEntry> entries) => entries.Select(e => e.Command).ToArray();

    static IEnumerable<WidgetCommand> Flatten(IEnumerable<WidgetMenuEntry> entries) =>
        entries.SelectMany(entry => Flatten(entry.Children).Prepend(entry.Command));
}
