using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using DesktopWidgets.Limits.Core;

namespace DesktopWidgets.Limits.App
{
    public sealed class SettingsWindow : Window
    {
        sealed record ProviderRow(string Id, string Title, CheckBox Enabled, CheckBox Visible, TextBox Plan, TextBox Url, TextBox ProfileUrl);

        readonly StateStore state;
        readonly Action applied;
        readonly (string Theme, decimal Opacity, decimal Scale, bool Compact, int Interval) initial;
        readonly List<ProviderRow> rows = new List<ProviderRow>();
        readonly ComboBox theme;
        readonly TabControl tabs;
        readonly NumericUpDown opacity, scale, refresh;
        readonly CheckBox compact;
        readonly TextBlock error = new TextBlock { Foreground = Brushes.IndianRed, TextWrapping = TextWrapping.Wrap, IsVisible = false };

        public SettingsWindow(StateStore state, IReadOnlyList<ServiceConfig> services, Func<string, ServiceSnapshot> last,
            Action applied, bool subscriptions = false, int fallbackRefreshSeconds = 300, Func<string> telemetryError = null)
        {
            this.state = state;
            this.applied = applied;
            initial = (state.Theme, (decimal)Math.Round(state.BackgroundOpacity * 100),
                (decimal)Math.Round(state.Scale * 100), state.Compact, state.RefreshSeconds ?? fallbackRefreshSeconds);
            Title = "Настройки — Лимиты нейросетей";
            Width = 560;
            Height = 560;
            MinWidth = 440;
            MinHeight = 340;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            RequestedThemeVariant = state.Theme switch { "light" => ThemeVariant.Light, "dark" => ThemeVariant.Dark, _ => ThemeVariant.Default };

            var general = new StackPanel { Spacing = 10, Margin = new Thickness(2, 12, 2, 6) };
            var publication = new TextBlock { TextWrapping = TextWrapping.Wrap };
            general.Children.Add(publication);
            void UpdatePublication()
            {
                string code = telemetryError?.Invoke();
                publication.IsVisible = code != null;
                publication.Text = code == "writer_already_running" ? "Снимки квот публикует другой виджет. Ожидаем освобождения каталога."
                    : "Не удалось опубликовать снимок квот (" + code + ").";
            }
            var timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (_, _) => UpdatePublication();
            Opened += (_, _) => { UpdatePublication(); timer.Start(); };
            Closed += (_, _) => timer.Stop();
            theme = new ComboBox
            {
                ItemsSource = new[] { "Системная", "Светлая", "Тёмная" },
                SelectedIndex = state.Theme switch { "dark" => 2, "auto" => 0, _ => 1 },
                Width = 145, HorizontalAlignment = HorizontalAlignment.Left
            };
            general.Children.Add(Field("Тема", theme));
            opacity = Number(initial.Opacity, (decimal)(StateStore.MinBackgroundOpacity * 100), 100, 5);
            general.Children.Add(Field("Непрозрачность фона, %", opacity));
            scale = Number(initial.Scale, (decimal)(StateStore.MinScale * 100), (decimal)(StateStore.MaxScale * 100), 5);
            general.Children.Add(Field("Размер карточки, %", scale));
            compact = new CheckBox { Content = "Компактная карточка", IsChecked = state.Compact };
            general.Children.Add(compact);
            refresh = Number(initial.Interval, 60, 86400, 60);
            general.Children.Add(Field("Интервал опроса, сек", refresh));

            var providerPanel = new StackPanel { Spacing = 12, Margin = new Thickness(2, 12, 6, 6) };
            foreach (var service in services)
                providerPanel.Children.Add(ProviderFields(service, last?.Invoke(service.Id)));

            tabs = new TabControl
            {
                ItemsSource = new[]
                {
                    new TabItem { Header = "Виджет", Content = Scroller(general) },
                    new TabItem { Header = "Подписки", Content = Scroller(providerPanel) }
                },
                SelectedIndex = subscriptions ? 1 : 0
            };

            var save = new Button { Content = "Сохранить", IsDefault = true, MinWidth = 100 };
            save.Click += (_, _) => Save();
            var cancel = new Button { Content = "Отмена", IsCancel = true, MinWidth = 85 };
            cancel.Click += (_, _) => Close();
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
            buttons.Children.Add(cancel);
            buttons.Children.Add(save);
            var footer = new StackPanel { Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
            footer.Children.Add(error);
            footer.Children.Add(buttons);
            var root = new DockPanel { Margin = new Thickness(18, 12, 18, 15) };
            DockPanel.SetDock(footer, Dock.Bottom);
            root.Children.Add(footer);
            root.Children.Add(tabs);
            Content = root;
            KeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
        }

        public void SelectTab(bool subscriptions) => tabs.SelectedIndex = subscriptions ? 1 : 0;

        Control ProviderFields(ServiceConfig service, ServiceSnapshot snapshot)
        {
            string title = service.Title ?? service.Id;
            ProviderPreferences saved = state.Preferences(service.Id);
            var fields = new StackPanel { Spacing = 6 };
            fields.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, FontSize = 15 });

            var switches = new WrapPanel { Orientation = Orientation.Horizontal };
            var enabled = new CheckBox { Content = "Собирать лимиты", IsChecked = saved.Enabled, Margin = new Thickness(0, 0, 14, 0) };
            var visible = new CheckBox { Content = "Показывать в карточке", IsChecked = saved.Visible };
            AutomationProperties.SetName(enabled, title + " — опрос");
            AutomationProperties.SetName(visible, title + " — показывать в карточке");
            switches.Children.Add(enabled);
            switches.Children.Add(visible);
            fields.Children.Add(switches);

            var plan = new TextBox { Text = saved.Plan ?? "", PlaceholderText = "Автоматически", MaxLength = 40, HorizontalAlignment = HorizontalAlignment.Stretch };
            fields.Children.Add(Field(title + " · Тариф", plan, "Тариф"));
            if (snapshot?.AutoPlan != null)
                fields.Children.Add(new TextBlock { Text = (snapshot.AutoPlanIsLevel ? "Уровень аккаунта · " : "Тариф провайдера · ") + snapshot.AutoPlan, FontSize = 12, Opacity = .72 });

            var url = new TextBox { Text = saved.Url ?? "", PlaceholderText = service.Url ?? "https://", HorizontalAlignment = HorizontalAlignment.Stretch };
            var profile = new TextBox { Text = saved.ProfileUrl ?? "", PlaceholderText = service.ProfileUrl ?? "https://", HorizontalAlignment = HorizontalAlignment.Stretch };
            fields.Children.Add(LinkField(title, "Страница лимитов", url, service.Url));
            fields.Children.Add(LinkField(title, "Страница подписки", profile, service.ProfileUrl));
            rows.Add(new ProviderRow(service.Id, title, enabled, visible, plan, url, profile));
            return new Border { Child = fields, CornerRadius = new CornerRadius(7), BorderBrush = Brushes.Gray, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 0, 0, 12) };
        }

        Control LinkField(string provider, string label, TextBox input, string fallback)
        {
            string Target() => StateStore.UserLink(string.IsNullOrWhiteSpace(input.Text) ? fallback : input.Text);
            var open = new Button { Content = "Открыть", IsEnabled = Target() != null };
            AutomationProperties.SetName(open, provider + " · " + label + " · открыть");
            AutomationProperties.SetName(input, provider + " · " + label);
            input.TextChanged += (_, _) => open.IsEnabled = Target() != null;
            open.Click += async (_, _) =>
            {
                if (Target() is not { } link) return;
                try { if (await Launcher.LaunchUriAsync(new Uri(link))) return; }
                catch (Exception) { }
                error.Text = "Не удалось открыть страницу в браузере.";
                error.IsVisible = true;
            };
            var editor = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 5 };
            Grid.SetColumn(open, 1);
            editor.Children.Add(input);
            editor.Children.Add(open);
            return Field(provider + " · " + label, editor, label);
        }

        void Save()
        {
            error.IsVisible = false;
            var providerSettings = new Dictionary<string, ProviderPreferences>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                var invalid = InvalidLink(row.Url) ? row.Url : InvalidLink(row.ProfileUrl) ? row.ProfileUrl : null;
                if (invalid != null)
                {
                    tabs.SelectedIndex = 1;
                    error.Text = row.Title + " · Укажите ссылку HTTPS без имени пользователя и пароля.";
                    error.IsVisible = true;
                    invalid.Focus();
                    return;
                }
                providerSettings[row.Id] = new ProviderPreferences(row.Enabled.IsChecked == true, row.Visible.IsChecked == true,
                    row.Plan.Text, row.Url.Text, row.ProfileUrl.Text);
            }

            string mode = theme.SelectedIndex switch { 0 => "auto", 2 => "dark", _ => "light" };
            // Menu-bar actions can run while this dialog is open. Keep untouched values at their latest setting.
            if (mode == initial.Theme) mode = state.Theme;
            double background = opacity.Value == initial.Opacity ? state.BackgroundOpacity : (double)(opacity.Value ?? initial.Opacity) / 100;
            double size = scale.Value == initial.Scale ? state.Scale : (double)(scale.Value ?? initial.Scale) / 100;
            bool dense = compact.IsChecked == initial.Compact ? state.Compact : compact.IsChecked == true;
            int? interval = refresh.Value is { } typed && typed != initial.Interval ? (int)typed : state.RefreshSeconds;
            if (!state.TryApplySettings(mode, background, size, dense, interval, providerSettings))
            {
                error.Text = "Не удалось сохранить настройки. Проверьте доступ к state.json и формат файла.";
                error.IsVisible = true;
                return;
            }

            applied?.Invoke();
            Close();
        }

        static bool InvalidLink(TextBox box) => !string.IsNullOrWhiteSpace(box.Text) && StateStore.UserLink(box.Text) == null;

        static NumericUpDown Number(decimal value, decimal min, decimal max, decimal step) => new NumericUpDown
        {
            Value = value, Minimum = min, Maximum = max, Increment = step, FormatString = "0", Width = 145,
            HorizontalAlignment = HorizontalAlignment.Left
        };

        static Control Field(string name, Control input, string label = null)
        {
            AutomationProperties.SetName(input, name);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("175,*"), ColumnSpacing = 8 };
            row.Children.Add(new TextBlock { Text = label ?? name, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
            Grid.SetColumn(input, 1);
            row.Children.Add(input);
            return row;
        }

        static ScrollViewer Scroller(Control content) => new ScrollViewer { Content = content, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
    }
}
