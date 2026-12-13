using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Themes.Fluent;
using DesktopWidgets.Limits.App;
using DesktopWidgets.Limits.Core;
using Xunit;

namespace DesktopWidgets.Limits.Tests;

[CollectionDefinition("Avalonia UI", DisableParallelization = true)]
public class AvaloniaUiCollection;

[Collection("Avalonia UI")]
public class SettingsWindowTests
{
    [Theory]
    [InlineData("dark", "#17191E", true)]
    [InlineData("light", "#FBFBFC", false)]
    public async Task TabsAndCollapsedDetailsFitTheCardAndSaveOnlyClaudeOptIn(string theme, string surfaceColor, bool selfTest)
    {
        var directory = Directory.CreateTempSubdirectory("limits-settings-window-");
        HeadlessUnitTestSession session = null;
        try
        {
            session = HeadlessUnitTestSession.StartNew(typeof(ClaudeCardTests.HeadlessApp));
            await session.Dispatch(() =>
            {
                Application.Current.Styles.Add(new FluentTheme());
                var oldOptions = Program.Options;
                Program.Options = new Options { SelfTestDir = selfTest ? directory.FullName : null };
                SettingsWindow window = null;
                try
                {
                    var state = new StateStore(directory.FullName) { Theme = theme };
                    ServiceConfig[] configs = [ServiceConfig.ClaudeDefaults(), ServiceConfig.CodexDefaults(),
                        ServiceConfig.AntigravityDefaults(), ServiceConfig.KimiDefaults()];
                    int applied = 0;
                    window = new SettingsWindow(state, configs, null, () => applied++);
                    window.Show();
                    window.UpdateLayout();

                    Assert.False(window.Checking);
                    Assert.Equal(!selfTest, window.ShowActivated);
                    Assert.Equal(WindowDecorations.None, window.WindowDecorations);
                    Assert.Equal(392, window.Width);
                    Assert.InRange(window.Bounds.Height, 1, 500);
                    Assert.Equal(Color.Parse(surfaceColor), Assert.IsType<SolidColorBrush>(Assert.IsType<Border>(window.Content).Background).Color);

                    var scrolls = window.GetLogicalDescendants().OfType<ScrollViewer>().ToArray();
                    Assert.Equal(2, scrolls.Length);
                    Assert.False(scrolls[0].IsVisible);
                    Assert.True(scrolls[1].IsVisible);
                    window.SelectTab(true);
                    Assert.True(scrolls[0].IsVisible);
                    Assert.False(scrolls[1].IsVisible);
                    Assert.Equal(4, window.GetLogicalDescendants().OfType<ToggleSwitch>().Count());

                    var optIn = Assert.Single(window.GetLogicalDescendants().OfType<CheckBox>(),
                        box => Equals(box.Content, "Кредиты Claude Duet (из приложения Claude)"));
                    Assert.False(optIn.IsChecked);
                    var details = Assert.IsType<StackPanel>(optIn.Parent);
                    Assert.False(details.IsVisible);
                    foreach (var button in window.GetLogicalDescendants().OfType<Button>()
                        .Where(button => AutomationProperties.GetName(button)?.EndsWith(" — настройки подключения", StringComparison.Ordinal) == true))
                        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    window.UpdateLayout();
                    Assert.True(details.IsVisible);
                    Assert.True(scrolls[0].Extent.Height > scrolls[0].Viewport.Height);
                    Assert.InRange(window.Bounds.Height, 1, 500);

                    optIn.IsChecked = true;
                    Assert.Null(state.Preferences("claude").AllowDesktopSession);
                    var save = Assert.Single(window.GetLogicalDescendants().OfType<Button>(), button => Equals(button.Content, "Сохранить"));
                    save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal(1, applied);
                    var saved = Json.Parse(File.ReadAllText(state.ConfigPath));
                    Assert.True(Json.Bool(Json.Get(saved, "services.claude.allowDesktopSession")));
                    Assert.All(configs.Skip(1), service => Assert.Null(Json.Get(saved, "services." + service.Id + ".allowDesktopSession")));
                }
                finally
                {
                    window?.Close();
                    Program.Options = oldOptions;
                }
            }, TestContext.Current.CancellationToken);
        }
        finally
        {
            if (session != null) await Task.Run(session.Dispose, CancellationToken.None);
            directory.Delete(recursive: true);
        }
    }
}
