using System;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DesktopWidgets.Limits.App;
using DesktopWidgets.Limits.Menu;
using DesktopWidgets.Limits.Platform;
using Xunit;
using Directory = System.IO.Directory;
using File = System.IO.File;
using LimitsApp = DesktopWidgets.Limits.App.App;

namespace DesktopWidgets.Limits.Tests;

// Меню карточки: цвета CardWindow.Palette в светлой и тёмной теме, плотные строки и узкое меню без акцентов FluentTheme.
[Collection("Avalonia UI")]
public class CardMenuTests
{
    sealed record Tokens(string Surface, string Border, string Text, string Muted, string Hover, string StepBackground, string StepBorder, string StepHover);

    static readonly Tokens LightColors = new("#FBFBFC", "#22000000", "#16181D", "#6B717B", "#10000000", "#0C000000", "#1A000000", "#18000000");
    static readonly Tokens DarkColors = new("#17191E", "#30FFFFFF", "#F3F4F6", "#A0A7B3", "#24FFFFFF", "#14FFFFFF", "#26FFFFFF", "#26FFFFFF");

    sealed class OpenMenu
    {
        public Window Window;
        public ContextMenu Menu;
        public MenuItem Plain, Checked, Stepper, Version, Updates;
        public Button Less, More;
        public TextBlock StepperLabel;
    }

    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public async Task MenuAndUpdatesSubmenuUseTheCardPalette(string theme)
    {
        var expected = theme == "Dark" ? DarkColors : LightColors;
        await Run(theme, open =>
        {
            Assert.Equal(Color.Parse(expected.Surface), ColorOf(open.Menu.Background));
            Assert.Equal(Color.Parse(expected.Border), ColorOf(open.Menu.BorderBrush));
            Assert.Equal(Color.Parse(expected.Text), ColorOf(open.Menu.Foreground));
            Assert.Equal(new CornerRadius(12), open.Menu.CornerRadius);
            Assert.Equal(new Thickness(4), open.Menu.Padding);
            Assert.Equal(12, open.Menu.FontSize);
            var root = Assert.IsType<Border>(open.Menu.GetVisualChildren().Single());
            Assert.Equal(Color.Parse(expected.Surface), ColorOf(root.Background));
            Assert.Equal(Color.Parse(expected.Border), ColorOf(root.BorderBrush));

            open.Updates.IsSubMenuOpen = true;
            Dispatcher.UIThread.RunJobs();
            open.Window.UpdateLayout();
            var popup = open.Updates.GetVisualDescendants().OfType<Popup>().Single(p => p.Name == "PART_Popup");
            Assert.True(popup.IsOpen);
            var submenu = Assert.IsType<Border>(popup.Child);
            Assert.Equal(Color.Parse(expected.Surface), ColorOf(submenu.Background));
            Assert.Equal(Color.Parse(expected.Border), ColorOf(submenu.BorderBrush));
            Assert.Equal(new CornerRadius(12), submenu.CornerRadius);
            Assert.Equal(new Thickness(4), submenu.Padding);
            Assert.InRange(submenu.Bounds.Width, 1, 260);
            var children = open.Updates.Items.OfType<MenuItem>().ToArray();
            Assert.NotEmpty(children);
            foreach (var child in children) Assert.InRange(child.Bounds.Height, 1, 30);
            var text = children[0].GetVisualDescendants().OfType<TextBlock>().First();
            Assert.Equal(Color.Parse(expected.Text), ColorOf(text.Foreground));
            open.Updates.IsSubMenuOpen = false;
        });
    }

    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public async Task RowsAreCompactAndTheMenuIsNarrow(string theme)
    {
        await Run(theme, open =>
        {
            Assert.InRange(open.Menu.Bounds.Width, 212, 260);
            foreach (var row in open.Menu.Items.OfType<Control>().Where(item => !item.Classes.Contains("card-sep")))
            {
                Assert.True(row.Bounds.Height > 0, "строка не измерена");
                Assert.InRange(row.Bounds.Height, 1, 30);
            }
            foreach (var plain in new[] { open.Plain, open.Checked, open.Updates })
                Assert.InRange(plain.Bounds.Height, 26, 30);
            Assert.InRange(open.Stepper.Bounds.Height, 1, 30);
            Assert.True(open.Menu.Bounds.Height < 24 * open.Menu.Items.Count);
            foreach (var separator in open.Menu.Items.OfType<Separator>()) Assert.InRange(separator.Bounds.Height, 1, 9);
        });
    }

    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public async Task ToggleCheckIsSixteenPixelsOnTheLeftAndSubmenuArrowOnTheRight(string theme)
    {
        await Run(theme, open =>
        {
            var check = Part<Path>(open.Checked, "Check");
            Assert.True(check.IsVisible);
            Assert.Equal(16, check.Bounds.Width);
            Assert.False(Part<Path>(open.Plain, "Check").IsVisible);
            var text = open.Checked.GetVisualDescendants().OfType<TextBlock>().First();
            var plainText = open.Plain.GetVisualDescendants().OfType<TextBlock>().First();
            double checkLeft = check.TranslatePoint(default, open.Menu)!.Value.X;
            double textLeft = text.TranslatePoint(default, open.Menu)!.Value.X;
            Assert.InRange(textLeft - checkLeft, 16, 24);
            Assert.Equal(textLeft, plainText.TranslatePoint(default, open.Menu)!.Value.X, 0.5);

            var chevron = Part<Path>(open.Updates, "Chevron");
            Assert.True(chevron.IsVisible);
            Assert.False(Part<Path>(open.Plain, "Chevron").IsVisible);
            Assert.True(chevron.TranslatePoint(default, open.Menu)!.Value.X > open.Menu.Bounds.Width - 30);
        });
    }

    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public async Task VersionLineIsAQuietCaptionAlignedWithTheItemText(string theme)
    {
        var expected = theme == "Dark" ? DarkColors : LightColors;
        await Run(theme, open =>
        {
            var text = open.Version.GetVisualDescendants().OfType<TextBlock>().Single();
            Assert.Matches(@"^Версия \d+\.\d+\.\d+$", text.Text);
            Assert.DoesNotContain("PID", text.Text);
            Assert.DoesNotContain("Установлена", text.Text);
            Assert.Equal(11, text.FontSize);
            Assert.Equal(Color.Parse(expected.Muted), ColorOf(text.Foreground));
            Assert.Equal(1, open.Version.Opacity);
            Assert.False(open.Version.IsHitTestVisible);
            Assert.False(open.Version.Focusable);
            Assert.InRange(open.Version.Bounds.Height, 1, 26);
            var plainText = open.Plain.GetVisualDescendants().OfType<TextBlock>().First();
            Assert.Equal(plainText.TranslatePoint(default, open.Menu)!.Value.X, text.TranslatePoint(default, open.Menu)!.Value.X, 0.5);

            // Строка версии не подсвечивается, в отличие от обычного пункта.
            open.Version.IsSelected = true;
            open.Plain.IsSelected = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Colors.Transparent, ColorOf(Part<Border>(open.Version, "Row").Background));
            Assert.Equal(Color.Parse(expected.Hover), ColorOf(Part<Border>(open.Plain, "Row").Background));
        });
    }

    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public async Task StepperRowIsNotHighlightedAndItsButtonsStayCalm(string theme)
    {
        var expected = theme == "Dark" ? DarkColors : LightColors;
        await Run(theme, open =>
        {
            foreach (var button in new[] { open.Less, open.More })
            {
                Assert.Equal(22, button.Bounds.Width);
                Assert.Equal(20, button.Bounds.Height);
                var face = Part<Border>(button, "Face");
                Assert.Equal(new CornerRadius(5), face.CornerRadius);
                Assert.Equal(Color.Parse(expected.StepBackground), ColorOf(face.Background));
                Assert.Equal(Color.Parse(expected.StepBorder), ColorOf(face.BorderBrush));
                Assert.Equal(Color.Parse(expected.Text), ColorOf(button.Foreground));
                AssertNeutral(ColorOf(face.Background));
                AssertNeutral(ColorOf(face.BorderBrush));

                ((IPseudoClasses)button.Classes).Set(":pointerover", true);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(Color.Parse(expected.StepHover), ColorOf(face.Background));
                AssertNeutral(ColorOf(face.Background));
                ((IPseudoClasses)button.Classes).Set(":pointerover", false);
                ((IPseudoClasses)button.Classes).Set(":pressed", true);
                Dispatcher.UIThread.RunJobs();
                AssertNeutral(ColorOf(face.Background));
                ((IPseudoClasses)button.Classes).Set(":pressed", false);
            }

            open.Stepper.IsSelected = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Colors.Transparent, ColorOf(Part<Border>(open.Stepper, "Row").Background));
            var plainText = open.Plain.GetVisualDescendants().OfType<TextBlock>().First();
            Assert.Equal(plainText.TranslatePoint(default, open.Menu)!.Value.X, open.StepperLabel.TranslatePoint(default, open.Menu)!.Value.X, 0.5);
        });
    }

    [Fact]
    public void VersionLabelIsPlainAndUpdateAlertsIgnoreRoutineLogLines()
    {
        Assert.Matches(@"^Версия \d+\.\d+\.\d+$", LimitsApp.AppVersionLabel());
        Assert.Null(LimitsApp.UpdateAlert(null, "Установлена версия 0.5.1. PID=4242"));
        Assert.Null(LimitsApp.UpdateAlert(null, "Установлена последняя версия (0.5.1)."));
        Assert.Null(LimitsApp.UpdateAlert(null, "Каталог установки доступен на запись текущему пользователю."));
        Assert.Null(LimitsApp.UpdateAlert(null, "Доступна версия 0.6.0."));
        Assert.Null(LimitsApp.UpdateAlert(null, null));
        Assert.Null(LimitsApp.UpdateAlert("", "  "));
        Assert.Equal("Ошибка проверки: нет сети", LimitsApp.UpdateAlert(null, "Ошибка проверки: нет сети"));
        Assert.Equal("Ошибка восстановления: диск занят", LimitsApp.UpdateAlert("Ошибка восстановления: диск занят", "Установлена версия 0.5.1. PID=1"));
    }

    [Theory]
    [InlineData("Продолжена работа после восстановления. PID=4242", null)]
    [InlineData("Восстановление прерванного обновления завершено.", null)]
    [InlineData("Установка отменена.", null)]
    [InlineData("Выбор архива отменён.", null)]
    [InlineData("Автоустановка отложена.", null)]
    [InlineData("Ошибка обновления 0.5.1: Автоустановка отложена. Повтор — вручную или после следующей проверки.", null)]
    [InlineData("Ошибка проверки: нет сети", "Ошибка проверки: нет сети")]
    [InlineData("Ошибка обновления 0.5.1: нет сети", "Ошибка обновления 0.5.1: нет сети")]
    [InlineData("Ошибка установки из архива: Недопустимый путь в архиве.", "Ошибка установки из архива: Недопустимый путь в архиве.")]
    [InlineData("SHA-256 отличается от манифеста.", "SHA-256 отличается от манифеста.")]
    [InlineData("Сбой восстановления 0.5.1 (код 1): диск занят", "Сбой восстановления 0.5.1 (код 1): диск занят")]
    [InlineData("Запущена прежняя версия. Обновление 0.5.1 не завершено (код 1). PID=4242", "Запущена прежняя версия. Обновление 0.5.1 не завершено (код 1).")]
    [InlineData("Восстановление не удалось: диск занят PID=4242", "Восстановление не удалось: диск занят")]
    public void OnlyUpdateFailuresAreShownInCardAndTray(string logMessage, string expected)
    {
        string alert = LimitsApp.UpdateAlert(null, logMessage);
        Assert.Equal(expected, alert);
        foreach (bool tray in new[] { false, true })
        {
            var entries = WidgetMenu.Build(tray, true, false, true, connections: true, hasUpdateError: alert != null);
            var updates = entries.Single(entry => entry.Command == WidgetCommand.Updates);
            Assert.Equal(expected != null, updates.Children.Any(entry => entry.Command == WidgetCommand.UpdateStatus));
        }
        Assert.DoesNotContain("PID=", alert ?? "");
    }

    [Fact]
    public async Task ReadingUpdateLogKeepsMultilineErrorsAndClearsThemOnRecovery()
    {
        var profile = Directory.CreateTempSubdirectory("limits-menu-log-");
        try
        {
            await Run("Light", _ =>
            {
                var app = new LimitsApp();
                var updater = new AppUpdater(new AppPaths(configDir: profile.FullName), new Options());
                typeof(LimitsApp).GetField("updater", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(app, updater);
                var read = typeof(LimitsApp).GetMethod("ReadUpdateStatus", BindingFlags.Instance | BindingFlags.NonPublic)!;

                updater.Log("Ошибка установки из архива: нет доступа\nДетали исключения");
                read.Invoke(app, null);
                Assert.Equal("Ошибка установки из архива: нет доступа", app.UpdateAlertText());

                File.AppendAllText(updater.LogFile, "2026-12-14T02:00:00Z Восстановление прерванного обновления завершено.\n");
                read.Invoke(app, null);
                Assert.Null(app.UpdateAlertText());

                updater.Log("Восстановление не удалось: диск занят PID=4242");
                read.Invoke(app, null);
                Assert.Equal("Восстановление не удалось: диск занят", app.UpdateAlertText());

                updater.Log("Продолжена работа после восстановления. PID=4242");
                read.Invoke(app, null);
                Assert.Null(app.UpdateAlertText());
            });
        }
        finally { profile.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public async Task TabAndActivationWorkForBothSteppersWithoutClosingTheMenu(string theme)
    {
        var profile = Directory.CreateTempSubdirectory("limits-menu-keys-");
        try
        {
            await Run(theme, open =>
            {
                var state = new StateStore(profile.FullName) { Theme = theme.ToLowerInvariant() };
                var app = new LimitsApp();
                var header = new WidgetHeader();
                var card = new CardWindow(state, [], header);
                try
                {
                    typeof(LimitsApp).GetProperty(nameof(LimitsApp.State))!.SetValue(app, state);
                    typeof(LimitsApp).GetProperty(nameof(LimitsApp.Header))!.SetValue(app, header);
                    typeof(LimitsApp).GetProperty(nameof(LimitsApp.Card))!.SetValue(app, card);
                    var createStepper = typeof(LimitsApp).GetMethod("StepperItem", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    var entries = WidgetMenu.Build(false, true, false, true, connections: true);
                    var steppers = entries.Where(entry => entry.Stepper)
                        .Select(entry => (MenuItem)createStepper.Invoke(app, [entry, null])!).ToArray();
                    open.Menu.Items.Remove(open.Stepper);
                    int position = open.Menu.Items.IndexOf(open.Updates);
                    open.Menu.Items.Insert(position, steppers[0]);
                    open.Menu.Items.Insert(position + 1, steppers[1]);
                    Dispatcher.UIThread.RunJobs();
                    open.Window.UpdateLayout();

                    var root = TopLevel.GetTopLevel(open.Menu)!;
                    void Press(PhysicalKey key)
                    {
                        root.KeyPressQwerty(key, RawInputModifiers.None);
                        root.KeyReleaseQwerty(key, RawInputModifiers.None);
                        Dispatcher.UIThread.RunJobs();
                    }

                    var buttons = steppers.SelectMany(stepper => ((Grid)stepper.Header).Children.OfType<Button>()).ToArray();
                    Assert.Equal(new[] { "−", "+", "−", "+" }, buttons.Select(button => (string)button.Content));
                    Assert.True(open.Menu.Items.Take(position).OfType<MenuItem>().Last().Focus());
                    var expectedFocus = Color.Parse(theme == "Dark" ? "#8AFFFFFF" : "#8A000000");
                    string[] expectedValues = ["90 %", "95 %", "95 %", "100 %"];
                    for (int i = 0; i < buttons.Length; i++)
                    {
                        if (i % 2 == 0)
                        {
                            Press(PhysicalKey.Tab);
                            Assert.Same(steppers[i / 2], root.FocusManager!.GetFocusedElement());
                        }
                        Press(PhysicalKey.Tab);
                        Assert.Same(buttons[i], root.FocusManager!.GetFocusedElement());
                        Assert.Equal(expectedFocus, ColorOf(Part<Border>(buttons[i], "Face").BorderBrush));
                        Press(i % 2 == 0 ? PhysicalKey.Space : PhysicalKey.Enter);
                        Assert.True(open.Menu.IsOpen);
                        Assert.True(buttons[i].IsFocused);
                        var value = ((Grid)steppers[i / 2].Header).Children.OfType<TextBlock>().Last();
                        Assert.Equal(expectedValues[i], value.Text);
                        Assert.Equal(i == 0 ? .90 : .95, state.BackgroundOpacity);
                        Assert.Equal(i == 2 ? .95 : 1.00, state.Scale);
                    }
                }
                finally { card.Close(); }
            });
        }
        finally { profile.Delete(recursive: true); }
    }

    static async Task Run(string theme, Action<OpenMenu> check)
    {
        HeadlessUnitTestSession session = null;
        try
        {
            session = HeadlessUnitTestSession.StartNew(typeof(ClaudeCardTests.HeadlessApp));
            await session.Dispatch(() =>
            {
                var application = Application.Current;
                application.Styles.Add(new FluentTheme());
                application.Styles.Add(LimitsApp.CardMenuStyle());
                application.RequestedThemeVariant = theme == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light;
                var window = new Window { Width = 480, Height = 640, Content = new Border { Background = Brushes.Gray } };
                window.Show();
                try
                {
                    var open = Create(window);
                    open.Menu.Open(window);
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    check(open);
                    open.Menu.Close();
                }
                finally { window.Close(); }
            }, TestContext.Current.CancellationToken);
        }
        finally
        {
            if (session != null) await Task.Run(session.Dispose, CancellationToken.None);
        }
    }

    // Те же классы, что назначает AppMenu: card-item, card-stepper, card-step, card-version, card-sep.
    static OpenMenu Create(Window window)
    {
        var open = new OpenMenu { Window = window, Menu = new ContextMenu() };
        open.Menu.Classes.Add("card-menu");
        MenuItem Item(string label, bool enabled = true)
        {
            var item = new MenuItem { Header = label, IsEnabled = enabled };
            item.Classes.Add("card-item");
            return item;
        }
        Control Separator()
        {
            var separator = new Separator();
            separator.Classes.Add("card-sep");
            return separator;
        }
        open.Plain = Item("Подключения и подписки…");
        open.Menu.Items.Add(open.Plain);
        open.Menu.Items.Add(Separator());
        open.Checked = Item("Зафиксировать положение");
        open.Checked.ToggleType = MenuItemToggleType.CheckBox;
        open.Checked.IsChecked = true;
        open.Menu.Items.Add(open.Checked);
        var unchecked_ = Item("Компактный вид");
        unchecked_.ToggleType = MenuItemToggleType.CheckBox;
        open.Menu.Items.Add(unchecked_);
        open.Menu.Items.Add(Separator());

        var value = new TextBlock { Width = 44, TextAlignment = TextAlignment.Center, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Text = "95 %" };
        Button Step(string glyph)
        {
            var button = new Button { Content = glyph, HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center };
            button.Classes.Add("card-step");
            return button;
        }
        open.Less = Step("−");
        open.More = Step("+");
        open.StepperLabel = new TextBlock { Text = "Прозрачность", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Margin = new Thickness(22, 0, 12, 0) };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto"), ColumnSpacing = 2 };
        row.Children.Add(open.StepperLabel);
        Grid.SetColumn(open.Less, 1); row.Children.Add(open.Less);
        Grid.SetColumn(value, 2); row.Children.Add(value);
        Grid.SetColumn(open.More, 3); row.Children.Add(open.More);
        open.Stepper = new MenuItem { Header = row, StaysOpenOnClick = true };
        open.Stepper.Classes.Add("card-stepper");
        open.Menu.Items.Add(open.Stepper);
        open.Menu.Items.Add(Separator());

        open.Updates = Item("Обновления");
        foreach (var label in new[] { "Проверить сейчас", "Установить из архива…", "Проверять автоматически", "Устанавливать автоматически" })
            open.Updates.Items.Add(Item(label));
        open.Menu.Items.Add(open.Updates);
        open.Menu.Items.Add(Item("Выход"));
        open.Version = Item(LimitsApp.AppVersionLabel(), enabled: false);
        open.Version.Classes.Remove("card-item");
        open.Version.Classes.Add("card-version");
        open.Menu.Items.Add(open.Version);
        return open;
    }

    static T Part<T>(Control owner, string name) where T : Control =>
        owner.GetVisualDescendants().OfType<T>().First(part => part.Name == name);

    static Color ColorOf(IBrush brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    static void AssertNeutral(Color color)
    {
        Assert.Equal(color.R, color.G);
        Assert.Equal(color.G, color.B);
    }
}
