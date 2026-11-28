using System;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using DesktopWidgets.Limits.Core;
using DesktopWidgets.Limits.Menu;

namespace DesktopWidgets.Limits.App
{
    public sealed class WidgetHeader : Border
    {
        static readonly Geometry RefreshGlyph = Geometry.Parse(
            "M17.7 6.3A8 8 0 1 0 19.7 14H17.6A6 6 0 1 1 16.3 7.7L13 11H20V4Z");
        static readonly Geometry AutoGlyph = Geometry.Parse(
            "M12 2A10 10 0 1 0 12 22A10 10 0 1 0 12 2Z M12 4V20A8 8 0 0 1 12 4Z");
        static readonly Geometry LightGlyph = Geometry.Parse(
            "M12 6A6 6 0 1 0 12 18A6 6 0 1 0 12 6Z M12 8A4 4 0 1 1 12 16A4 4 0 1 1 12 8Z " +
            "M11 0H13V4H11Z M11 20H13V24H11Z M0 11H4V13H0Z M20 11H24V13H20Z " +
            "M2.8 4.2L4.2 2.8L7 5.6L5.6 7Z M17 18.4L18.4 17L21.2 19.8L19.8 21.2Z " +
            "M17 5.6L19.8 2.8L21.2 4.2L18.4 7Z M2.8 19.8L5.6 17L7 18.4L4.2 21.2Z");
        static readonly Geometry DarkGlyph = Geometry.Parse(
            "M10 2A10 10 0 1 0 22 14A8 8 0 0 1 10 2Z");
        static readonly Geometry PinGlyph = Geometry.Parse(
            "M9 3H15V5H14V10L17 13V15H13V21L12 23L11 21V15H7V13L10 10V5H9Z " +
            "M12 5V10.8L9.8 13H14.2L12 10.8Z");
        static readonly Geometry TabsGlyph = Geometry.Parse("M2 4H22V20H2Z M4 6V8H9V6Z M11 6V8H20V6Z M4 10V18H20V10Z");
        static readonly Geometry FeedGlyph = Geometry.Parse("M2 3H22V11H2Z M4 5V9H20V5Z M2 13H22V21H2Z M4 15V19H20V15Z");
        static readonly Geometry MenuGlyph = Geometry.Parse(
            "M4 10A2 2 0 1 0 4 14A2 2 0 1 0 4 10Z M12 10A2 2 0 1 0 12 14A2 2 0 1 0 12 10Z " +
            "M20 10A2 2 0 1 0 20 14A2 2 0 1 0 20 10Z");
        static readonly Geometry HideGlyph = Geometry.Parse("M4 11H20V13H4Z");

        readonly TextBlock title;
        readonly TextBlock status;
        readonly Button refresh;
        readonly Button theme;
        readonly Button pin;
        readonly Button layoutButton;
        readonly Button[] buttons;

        public event Action RefreshRequested;
        public event Action ThemeRequested;
        public event Action PinRequested;
        public event Action LayoutRequested;
        public event Action<Button> MenuRequested;
        public event Action HideRequested;

        public WidgetHeader(bool preview = false)
        {
            CornerRadius = new CornerRadius(12);
            BorderThickness = new Thickness(1);
            Padding = new Thickness(13, 6, 7, 6);
            MinHeight = 48;

            title = new TextBlock {
                Text = "Лимиты нейросетей", FontSize = 15, FontWeight = FontWeight.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            status = new TextBlock { FontSize = 10.5, Margin = new Thickness(0, 1, 0, 0) };
            var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            titles.Children.Add(title);
            titles.Children.Add(status);

            refresh = MakeButton("Refresh", "Обновить сейчас", RefreshGlyph, () => RefreshRequested?.Invoke());
            theme = MakeButton("Theme", "Сменить тему", AutoGlyph, () => ThemeRequested?.Invoke());
            pin = MakeButton("Pin", "Закрепить поверх окон", PinGlyph, () => PinRequested?.Invoke());
            layoutButton = MakeButton("Layout", "Переключить раскладку", TabsGlyph, () => LayoutRequested?.Invoke());
            var menu = MakeButton("Menu", "Меню настроек", MenuGlyph);
            menu.Click += (_, _) => MenuRequested?.Invoke(menu);
            theme.IsVisible = !preview;
            pin.IsVisible = !preview;
            var hide = MakeButton("Hide", preview ? "Закрыть быстрый просмотр" : "Скрыть виджет", HideGlyph, () => HideRequested?.Invoke());
            buttons = new[] { refresh, theme, pin, layoutButton, menu, hide };

            var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto,Auto,Auto,Auto") };
            layout.Children.Add(titles);
            for (int i = 0; i < buttons.Length; i++)
            {
                Grid.SetColumn(buttons[i], i + 1);
                layout.Children.Add(buttons[i]);
            }
            Child = layout;
            ApplyPalette(false, "light", false);
            SetRefreshState(false, null);
        }

        public void SetLayoutMode(string layout)
        {
            bool tabs = layout == WidgetLayout.Tabs;
            ((PathIcon)layoutButton.Content).Data = tabs ? TabsGlyph : FeedGlyph;
            SetLabel(layoutButton, tabs ? "Вкладки · переключить на ленту" : "Лента · переключить на вкладки");
        }

        public void SetRefreshState(bool busy, DateTime? updatedAt)
        {
            refresh.IsEnabled = !busy;
            status.Text = busy ? "обновление…" : updatedAt.HasValue
                ? "обновлено " + Fmt.Clock(updatedAt.Value.ToLocalTime()) : "загрузка…";
        }

        public void ApplyPalette(bool dark, string themeMode, bool pinned, double opacity = .95)
        {
            Background = new SolidColorBrush(Color.Parse(dark ? "#FF17191E" : "#FFFBFBFC"), Math.Clamp(opacity, 0, 1));
            BorderBrush = Brush(dark ? "#30FFFFFF" : "#22000000");
            title.Foreground = Brush(dark ? "#FFF3F4F6" : "#FF16181D");
            status.Foreground = Brush(dark ? "#FF8E949E" : "#FF6B717B");
            var normal = Brush(dark ? "#FFC4C8CF" : "#FF3E434B");
            foreach (var button in buttons) ((PathIcon)button.Content).Foreground = normal;

            var themeIcon = (PathIcon)theme.Content;
            themeIcon.Data = themeMode == "light" ? LightGlyph : themeMode == "dark" ? DarkGlyph : AutoGlyph;
            SetLabel(theme, themeMode == "light" ? "Светлая тема · переключить на тёмную"
                : themeMode == "dark" ? "Тёмная тема · переключить на системную"
                : "Системная тема · переключить на светлую");

            var pinIcon = (PathIcon)pin.Content;
            pinIcon.RenderTransform = new RotateTransform(pinned ? 0 : 34);
            if (pinned) pinIcon.Foreground = Brush(dark ? "#FF9AA6FF" : "#FF4F5BD5");
            SetLabel(pin, pinned ? "Открепить карточку" : "Закрепить поверх окон");
        }

        static SolidColorBrush Brush(string color) => new SolidColorBrush(Color.Parse(color));

        static Button MakeButton(string id, string label, Geometry data, Action handleClick = null)
        {
            var button = new Button {
                Width = 28, Height = 28, VerticalAlignment = VerticalAlignment.Center,
                Padding = new Thickness(0), Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(6), HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Content = new PathIcon { Data = data, Width = 14, Height = 14, IsHitTestVisible = false }
            };
            AutomationProperties.SetAutomationId(button, "Limits." + id);
            SetLabel(button, label);
            if (handleClick != null) button.Click += (_, _) => handleClick();
            return button;
        }

        static void SetLabel(Button button, string text)
        {
            AutomationProperties.SetName(button, text);
            ToolTip.SetTip(button, text);
        }
    }
}
