using System;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DesktopWidgets.Limits.App;
using DesktopWidgets.Limits.Menu;
using DesktopWidgets.Limits.Platform;
using SkiaSharp;
using Xunit;
using Directory = System.IO.Directory;
using File = System.IO.File;
using LimitsApp = DesktopWidgets.Limits.App.App;

namespace DesktopWidgets.Limits.Tests;

// Меню карточки: цвета CardWindow.Palette в светлой и тёмной теме, плотные строки и узкое меню без акцентов FluentTheme.
[Collection("Avalonia UI")]
public class CardMenuTests
{
    sealed record Tokens(string Surface, string Border, string Text, string Muted, string Hover,
        string StepBorder, string StepHover, string StepPressed, string StepShadow);

    static readonly Tokens LightColors = new("#FBFBFC", "#22000000", "#16181D", "#6B717B", "#10000000",
        "#26000000", "#E7E9ED", "#D9DCE2", "0 1 2 0 #1A000000");
    static readonly Tokens DarkColors = new("#17191E", "#30FFFFFF", "#F3F4F6", "#A0A7B3", "#24FFFFFF",
        "#2EFFFFFF", "#373B44", "#454A54", "0 1 2 0 #59000000");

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
            Assert.Equal(20, open.Version.MinHeight);
            Assert.Equal(new Thickness(6, 1, 8, 3), open.Version.Padding);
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
    public async Task StepperUsesOnlyItsRoundedFaceAndCenteredGlyphInEachPointerState(string theme)
    {
        var expected = theme == "Dark" ? DarkColors : LightColors;
        await Run(theme, open =>
        {
            foreach (var button in new[] { open.Less, open.More })
            {
                var face = AssertStepTemplate(button);
                var gradient = Assert.IsAssignableFrom<ILinearGradientBrush>(face.Background);
                Assert.Equal(RelativePoint.TopLeft, gradient.StartPoint);
                Assert.Equal(new RelativePoint(0, 1, RelativeUnit.Relative), gradient.EndPoint);
                Assert.Equal(2, gradient.GradientStops.Count);
                Assert.NotEqual(gradient.GradientStops[0].Color, gradient.GradientStops[1].Color);
                Assert.Equal(Color.Parse(expected.StepBorder), ColorOf(face.BorderBrush));
                Assert.Equal(Color.Parse(expected.Text), ColorOf(button.Foreground));
                Assert.Equal(BoxShadows.Parse(expected.StepShadow), face.BoxShadow);

                Hover(button);
                Assert.True(button.IsPointerOver);
                AssertStepTemplate(button);
                Assert.Equal(Color.Parse(expected.StepHover), ColorOf(face.Background));
                ((IPseudoClasses)button.Classes).Set(":pressed", true);
                Dispatcher.UIThread.RunJobs();
                AssertStepTemplate(button);
                Assert.Equal(Color.Parse(expected.StepPressed), ColorOf(face.Background));
                Assert.Equal(default(BoxShadows), face.BoxShadow);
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
                    var entries = WidgetMenu.Build(false, true, false, true, connections: true);
                    var steppers = entries.Where(entry => entry.Stepper).Select(entry => CreateStepper(app, entry)).ToArray();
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
                    Assert.Equal(["Прозрачность — меньше", "Прозрачность — больше", "Размер — меньше", "Размер — больше"],
                        buttons.Select(AutomationProperties.GetName));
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
                        var button = buttons[i];
                        var face = AssertStepTemplate(button);
                        Assert.Equal(expectedFocus, ColorOf(face.BorderBrush));
                        Press(i % 2 == 0 ? PhysicalKey.Space : PhysicalKey.Enter);
                        Assert.True(open.Menu.IsOpen);
                        Assert.True(button.IsFocused);
                        var value = ((Grid)steppers[i / 2].Header).Children.OfType<TextBlock>().Last();
                        Assert.Equal(38, value.Width);
                        Assert.Equal(11.5, value.FontSize);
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

    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public async Task PlusAtFullOpacityKeepsTheDisabledFaceWhenHovered(string theme)
    {
        var profile = Directory.CreateTempSubdirectory("limits-menu-max-opacity-");
        try
        {
            await Run(theme, open =>
            {
                var state = new StateStore(profile.FullName) { BackgroundOpacity = 1 };
                var app = new LimitsApp();
                typeof(LimitsApp).GetProperty(nameof(LimitsApp.State))!.SetValue(app, state);
                var entry = WidgetMenu.Build(false, true, false, true, connections: true)
                    .Single(entry => entry.Command == WidgetCommand.Opacity);
                var stepper = CreateStepper(app, entry);
                open.Menu.Items[open.Menu.Items.IndexOf(open.Stepper)] = stepper;
                Dispatcher.UIThread.RunJobs();
                open.Window.UpdateLayout();

                var row = (Grid)stepper.Header;
                Assert.Equal("100 %", row.Children.OfType<TextBlock>().Last().Text);
                var more = row.Children.OfType<Button>().Single(button => button.Classes.Contains("step-more"));
                Assert.False(more.IsEnabled);
                Assert.Equal(0.4, more.Opacity);
                var face = AssertStepTemplate(more);
                var background = Assert.IsAssignableFrom<ILinearGradientBrush>(face.Background);
                Assert.Equal(default(BoxShadows), face.BoxShadow);

                Hover(more);
                AssertStepTemplate(more);
                Assert.Same(background, face.Background);
                Assert.Equal(default(BoxShadows), face.BoxShadow);
            });
        }
        finally { profile.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public async Task SkiaRendersStepperSignsIncludingDisabledPlus(string theme)
    {
        var profile = Directory.CreateTempSubdirectory("limits-menu-skia-");
        try
        {
            await Run(theme, open =>
            {
                var app = new LimitsApp();
                var state = new StateStore(profile.FullName) { BackgroundOpacity = 1 };
                typeof(LimitsApp).GetProperty(nameof(LimitsApp.State))!.SetValue(app, state);
                var entries = WidgetMenu.Build(false, true, false, true, connections: true);
                var scale = CreateStepper(app, entries.Single(entry => entry.Command == WidgetCommand.Scale));
                var opacity = CreateStepper(app, entries.Single(entry => entry.Command == WidgetCommand.Opacity));
                var index = open.Menu.Items.IndexOf(open.Stepper);
                open.Menu.Items[index] = scale;
                open.Menu.Items.Insert(index + 1, opacity);
                Dispatcher.UIThread.RunJobs();
                open.Window.UpdateLayout();

                var scaleRow = (Grid)scale.Header;
                var opacityRow = (Grid)opacity.Header;
                Assert.Equal("100 %", opacityRow.Children.OfType<TextBlock>().Last().Text);
                var scaleButtons = scaleRow.Children.OfType<Button>().ToArray();
                var opacityButtons = opacityRow.Children.OfType<Button>().ToArray();
                Assert.All(scaleButtons, button => Assert.True(button.IsEnabled));
                Assert.True(opacityButtons[0].IsEnabled);
                Assert.False(opacityButtons[1].IsEnabled);
                Assert.Equal(0.4, opacityButtons[1].Opacity);

                foreach (var button in scaleButtons.Concat(opacityButtons))
                    AssertStepPixels(button, ColorOf(open.Menu.Background));
            }, typeof(SkiaHeadlessApp));
        }
        finally { profile.Delete(recursive: true); }
    }

    static void AssertStepPixels(Button button, Color surface)
    {
        // Render the laid-out button at the same 192 DPI as menu.png, without unrelated menu text.
        const int pixelsPerDip = 2;
        var size = button.Bounds.Size;
        var pixels = new PixelSize((int)(size.Width * pixelsPerDip), (int)(size.Height * pixelsPerDip));
        using var bitmap = new RenderTargetBitmap(pixels, new Vector(96 * pixelsPerDip, 96 * pixelsPerDip));
        bitmap.Render(button);
        using var png = new System.IO.MemoryStream();
        bitmap.Save(png, PngBitmapEncoderOptions.Default);
        png.Position = 0;
        using var frame = SKBitmap.Decode(png);
        Assert.NotNull(frame);

        var face = Part<Border>(button, "Face");
        var center = face.TranslatePoint(new Rect(face.Bounds.Size).Center, button)!.Value;
        var gradient = Assert.IsAssignableFrom<ILinearGradientBrush>(face.Background);
        var foreground = ColorOf(button.Foreground);
        bool plus = button.Classes.Contains("step-more");

        void CheckPixel(double x, double y, int bars = 0)
        {
            var faceColor = Blend(gradient.GradientStops[0].Color, gradient.GradientStops[1].Color,
                0.5 + y / face.Bounds.Height);
            var expected = Blend(surface, faceColor, button.Opacity);
            // Skia applies the button opacity while drawing the face and each overlapping bar.
            for (int bar = 0; bar < bars; bar++)
                expected = Blend(expected, foreground, button.Opacity);
            int expectedAlpha = (int)Math.Round((1 - Math.Pow(1 - button.Opacity, 1 + bars)) * byte.MaxValue);

            int px = (int)Math.Floor((center.X + x) * pixelsPerDip);
            int py = (int)Math.Floor((center.Y + y) * pixelsPerDip);
            var pixel = frame.GetPixel(px, py);
            var composited = Blend(surface, Color.FromRgb(pixel.Red, pixel.Green, pixel.Blue),
                pixel.Alpha / (double)byte.MaxValue);
            const int tolerance = 3;
            Assert.True(Math.Abs(pixel.Alpha - expectedAlpha) <= 1 && Math.Abs(composited.R - expected.R) <= tolerance &&
                Math.Abs(composited.G - expected.G) <= tolerance && Math.Abs(composited.B - expected.B) <= tolerance,
                $"{(plus ? "+" : "−")}, enabled={button.IsEnabled}, offset ({x}, {y}): " +
                $"expected {expected} at alpha {expectedAlpha}, got {composited} at alpha {pixel.Alpha}");
        }

        CheckPixel(-3, 0, bars: 1);
        CheckPixel(0, 0, bars: plus ? 2 : 1);
        CheckPixel(3, 0, bars: 1);

        foreach (double y in new[] { -3d, 3 })
        {
            CheckPixel(0, y, bars: plus ? 1 : 0);
            CheckPixel(-3, y);
            CheckPixel(3, y);
        }

        foreach (double y in new[] { -5d, 5 })
            CheckPixel(0, y);

        foreach (double y in new[] { -5d, 0, 5 })
        {
            CheckPixel(-6, y);
            CheckPixel(6, y);
        }
    }

    static Color Blend(Color background, Color foreground, double opacity) => Color.FromRgb(
        (byte)Math.Round(background.R + (foreground.R - background.R) * opacity),
        (byte)Math.Round(background.G + (foreground.G - background.G) * opacity),
        (byte)Math.Round(background.B + (foreground.B - background.B) * opacity));

    public static class SkiaHeadlessApp
    {
        public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<Application>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
    }

    static MenuItem CreateStepper(LimitsApp app, WidgetMenuEntry entry)
    {
        var create = typeof(LimitsApp).GetMethod("StepperItem", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (MenuItem)create.Invoke(app, [entry, null])!;
    }

    static async Task Run(string theme, Action<OpenMenu> check, Type appBuilder = null)
    {
        HeadlessUnitTestSession session = null;
        try
        {
            session = HeadlessUnitTestSession.StartNew(appBuilder ?? typeof(ClaudeCardTests.HeadlessApp));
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

        var value = new TextBlock { Width = 38, FontSize = 11.5, TextAlignment = TextAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Text = "95 %" };
        open.Less = new Button { Classes = { "card-step", "step-less" } };
        open.More = new Button { Classes = { "card-step", "step-more" } };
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
        open.Version = Item(LimitsApp.AppVersionLabel(), enabled: false);
        open.Version.Classes.Remove("card-item");
        open.Version.Classes.Add("card-version");
        open.Menu.Items.Add(open.Version);
        open.Menu.Items.Add(Separator());
        open.Menu.Items.Add(Item("Выход"));
        return open;
    }

    static T Part<T>(Control owner, string name) where T : Control =>
        owner.GetVisualDescendants().OfType<T>().First(part => part.Name == name);

    static Color ColorOf(IBrush brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    static Border AssertStepTemplate(Button button)
    {
        Assert.Equal(new Size(20, 18), button.Bounds.Size);
        Assert.Equal(new Thickness(0, 1), button.Margin);
        var layers = Assert.IsType<Panel>(Assert.Single(button.GetVisualChildren()));
        Assert.Equal(2, layers.Children.Count);
        var face = Assert.IsType<Border>(layers.Children[0]);
        Assert.Equal("Face", face.Name);
        Assert.Equal(new CornerRadius(5), face.CornerRadius);
        Assert.Equal(new Thickness(1), face.BorderThickness);
        Assert.Empty(button.GetVisualDescendants().OfType<ContentPresenter>());
        var glyph = Assert.IsType<Panel>(layers.Children[1]);
        Assert.Equal("Glyph", glyph.Name);
        Assert.False(glyph.IsHitTestVisible);
        Assert.Equal(new Size(8, 8), glyph.Bounds.Size);
        var center = new Rect(face.Bounds.Size).Center;
        Assert.Equal(center, glyph.TranslatePoint(new Rect(glyph.Bounds.Size).Center, face));

        var minus = Part<Border>(glyph, "MinusBar");
        var plus = Part<Border>(glyph, "PlusBar");
        Assert.Equal(2, glyph.Children.Count);
        Assert.True(minus.IsVisible);
        Assert.Equal(button.Classes.Contains("step-more"), plus.IsVisible);
        AssertBar(minus, new Size(8, 1.5));
        AssertBar(plus, new Size(1.5, 8));
        return face;

        void AssertBar(Border bar, Size size)
        {
            Assert.Equal(size, new Size(bar.Width, bar.Height));
            Assert.Equal(new CornerRadius(0.75), bar.CornerRadius);
            Assert.Equal(ColorOf(button.Foreground), ColorOf(bar.Background));
            if (bar.IsVisible)
            {
                Assert.Equal(size, bar.Bounds.Size);
                Assert.Equal(center, bar.TranslatePoint(new Rect(size).Center, face));
            }
        }
    }

    static void Hover(Button button)
    {
        var root = TopLevel.GetTopLevel(button)!;
        var center = button.TranslatePoint(new Rect(button.Bounds.Size).Center, root)!.Value;
        root.MouseMove(center, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }
}
