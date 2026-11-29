using System;
using System.Collections.Generic;
using System.Linq;
using DesktopWidgets.Limits.Menu;
using Xunit;

namespace DesktopWidgets.Limits.Tests;

public class WidgetMenuTests
{
    [Fact]
    public void CardAndTrayExposeEveryCommandOnceExceptTheTrayVisibilityAction()
    {
        var card = WidgetMenu.Build(false, true, true, true);
        var tray = WidgetMenu.Build(true, true, true, true);
        Assert.Equal(WidgetCommand.ShowHide, tray[0].Command);
        Assert.Equal(Flatten(card), Flatten(tray.Skip(1)));
        Assert.Equal(Enum.GetValues<WidgetCommand>().Except([WidgetCommand.Separator]).Order(),
            Flatten(tray).Where(x => x != WidgetCommand.Separator).Order());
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
