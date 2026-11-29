using System.Drawing;
using DesktopWidgets.Limits.App;
using DesktopWidgets.Limits.Core;
using Xunit;

namespace DesktopWidgets.Limits.Tests;

public class TrayTargetTests
{
    [Theory]
    [InlineData("Лимиты нейросетей", false, 790, 32, true)]
    [InlineData("Другой значок", false, 790, 32, false)]
    [InlineData("Лимиты нейросетей", true, 790, 32, false)]
    [InlineData("Лимиты нейросетей", false, 789, 32, false)]
    [InlineData("Лимиты нейросетей", false, 790, 0, false)]
    public void RequiresVisibleTooltipAndMatchingShellBounds(string name, bool offscreen, int x, int width, bool expected)
    {
        var buttons = Json.Arr(Json.Parse("""[{"name":"Лимиты нейросетей","offscreen":false,"rect":[790,720,32,48]}]"""));
        Json.Obj(buttons[0])["offscreen"] = offscreen;
        Assert.Equal(expected, SelfTest.HasVisibleTrayButton(buttons, name, new Rectangle(x, 720, width, 48)));
    }
}
