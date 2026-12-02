using System;
using System.Collections.Generic;
using System.Linq;
using DesktopWidgets.Limits.Menu;
using Xunit;

namespace DesktopWidgets.Limits.Tests;

public class WidgetMenuTests
{
    static readonly KeyValuePair<string, string>[] Pages = { new("Claude — страница лимитов", "https://claude.ai/settings/usage") };

    [Fact]
    public void CardAndTrayExposeEveryCommandOnceExceptTheTrayVisibilityAction()
    {
        var card = WidgetMenu.Build(false, true, true, true, connections: true, pages: Pages);
        var tray = WidgetMenu.Build(true, true, true, true, connections: true, pages: Pages);
        Assert.Equal(WidgetCommand.ShowHide, tray[0].Command);
        Assert.Equal(Flatten(card), Flatten(tray.Skip(2)));
        Assert.Equal(Enum.GetValues<WidgetCommand>().Except([WidgetCommand.Separator, WidgetCommand.ShowHide, WidgetCommand.Settings]).Order(),
            Flatten(card).Where(x => x != WidgetCommand.Separator).Order());
    }

    [Fact]
    public void MenuIsFlatLike11WithInlineSteppersAndOnlyUpdatesNested()
    {
        var menu = WidgetMenu.Build(false, true, true, true, connections: true);
        Assert.Equal([WidgetCommand.Updates], menu.Where(e => e.Children.Length > 0 && !e.Stepper).Select(e => e.Command));
        var opacity = menu.Single(e => e.Command == WidgetCommand.Opacity);
        Assert.True(opacity.Stepper);
        Assert.Equal([WidgetCommand.OpacityLess, WidgetCommand.OpacityMore], opacity.Children.Select(c => c.Command));
        Assert.True(menu.Single(e => e.Command == WidgetCommand.Scale).Stepper);
        Assert.Equal("Подключения и подписки…", menu.Single(e => e.Command == WidgetCommand.Subscriptions).Label);
        Assert.DoesNotContain(menu, e => e.Command == WidgetCommand.Settings);
        Assert.Equal("Выход", menu.Last().Label);
    }

    [Fact]
    public void ClassicHostKeepsSeparateSubscriptionsAndSettings()
    {
        var menu = WidgetMenu.Build(false, true, true);
        Assert.Contains(menu, e => e.Command == WidgetCommand.Subscriptions && e.Label == "Подписки…");
        Assert.Contains(menu, e => e.Command == WidgetCommand.Settings);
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
    }

    static IEnumerable<WidgetCommand> Flatten(IEnumerable<WidgetMenuEntry> entries) =>
        entries.SelectMany(entry => Flatten(entry.Children).Prepend(entry.Command));
}
