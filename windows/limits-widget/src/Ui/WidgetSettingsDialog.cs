using System;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace LimitsWidget
{
    sealed class WidgetSettingsDialog : Window
    {
        public bool IntervalChanged { get; private set; }

        public WidgetSettingsDialog(Config cfg, State state, Theme colors)
        {
            Title = "Настройки — Лимиты нейросетей";
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ShowInTaskbar = false;
            Background = colors.MenuBg;
            Foreground = colors.Text;
            FontFamily = CardView.UiFont;

            var fields = new StackPanel { Margin = new Thickness(16), MinWidth = 340 };
            var theme = new ComboBox { ItemsSource = new[] { "Системная", "Светлая", "Тёмная" },
                SelectedIndex = state.Theme == "light" ? 1 : state.Theme == "dark" ? 2 : 0 };
            AddField(fields, "Тема", theme, colors);
            var opacity = new TextBox { Text = (state.Opacity * 100).ToString("0.##") };
            var scale = new TextBox { Text = (state.Scale * 100).ToString("0.##") };
            AddField(fields, "Непрозрачность фона, %", opacity, colors);
            AddField(fields, "Размер карточки, %", scale, colors);
            var compact = new CheckBox { Content = "Компактный вид", IsChecked = state.Compact, Foreground = colors.Text, Margin = new Thickness(0, 6, 0, 6) };
            fields.Children.Add(compact);
            var interval = new TextBox { Text = cfg.RefreshSeconds.ToString() };
            AddField(fields, "Интервал опроса, с", interval, colors);

            var error = new TextBlock { Foreground = new System.Windows.Media.SolidColorBrush(colors.Danger), TextWrapping = TextWrapping.Wrap,
                MaxWidth = 340, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
            fields.Children.Add(error);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
            var cancel = new Button { Content = "Отмена", IsCancel = true, MinWidth = 85, Padding = new Thickness(8, 3, 8, 3) };
            var save = new Button { Content = "Сохранить", IsDefault = true, MinWidth = 90, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(8, 3, 8, 3) };
            buttons.Children.Add(cancel);
            buttons.Children.Add(save);
            fields.Children.Add(buttons);
            Content = fields;

            string originalOpacity = opacity.Text, originalScale = scale.Text;
            save.Click += (s, e) =>
            {
                double op, size;
                int seconds;
                if (!Percent(opacity.Text, State.OpacityMin, 1, out op)) { Invalid(error, opacity, "Непрозрачность должна быть от 10 до 100 %."); return; }
                if (!Percent(scale.Text, State.ScaleMin, State.ScaleMax, out size)) { Invalid(error, scale, "Размер должен быть от 60 до 200 %."); return; }
                if (!TryReadInterval(interval.Text, cfg.RefreshSeconds, out seconds))
                {
                    Invalid(error, interval, "Введите интервал от 60 до 86 400 секунд.");
                    return;
                }
                IntervalChanged = seconds != cfg.RefreshSeconds;
                if (IntervalChanged)
                {
                    bool written;
                    try { written = ConfigFile.Update(cfg.FilePath, root => root["refreshSeconds"] = seconds); }
                    catch (Exception ex) { Log.Write("settings: " + ex.GetType().Name); written = false; }
                    if (!written) { Invalid(error, interval, "Не удалось сохранить интервал в config.json."); return; }
                }
                if (opacity.Text != originalOpacity) state.Opacity = op;
                if (scale.Text != originalScale) state.Scale = size;
                state.Theme = theme.SelectedIndex == 1 ? "light" : theme.SelectedIndex == 2 ? "dark" : "auto";
                state.Compact = compact.IsChecked == true;
                state.Save();
                DialogResult = true;
            };
        }

        internal static bool TryReadInterval(string text, int saved, out int seconds)
        {
            return int.TryParse(text, out seconds) && seconds >= 60 && (seconds <= 86400 || seconds == saved);
        }

        static bool Percent(string text, double min, double max, out double fraction)
        {
            bool parsed = double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out fraction);
            fraction /= 100;
            return parsed && fraction >= min && fraction <= max;
        }

        static void AddField(StackPanel panel, string name, Control input, Theme colors)
        {
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
            var label = new Label { Content = name, Foreground = colors.Text, Target = input, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(input, name);
            DockPanel.SetDock(label, Dock.Left);
            row.Children.Add(label);
            input.Width = 105;
            input.HorizontalAlignment = HorizontalAlignment.Right;
            row.Children.Add(input);
            panel.Children.Add(row);
        }

        static void Invalid(TextBlock error, Control field, string message)
        {
            error.Text = message;
            error.Visibility = Visibility.Visible;
            field.Focus();
        }
    }
}
