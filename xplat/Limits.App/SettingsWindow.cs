using System;
using System.Collections.Generic;
using System.Linq;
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
        sealed class ProviderRow
        {
            public string Id, Title;
            public bool Enabled;
            public string Command;            // null — не менялся; "" — убрать путь
            public CheckBox Visible;
            public TextBox Plan, Url, ProfileUrl;
            public Action Render;
        }

        readonly StateStore state;
        readonly Action applied;
        readonly (string Theme, decimal Opacity, decimal Scale, bool Compact, int Interval) initial;
        readonly List<ProviderRow> rows = new List<ProviderRow>();
        readonly ComboBox theme;
        readonly TabControl tabs;
        readonly NumericUpDown opacity, scale, refresh;
        readonly CheckBox compact;
        readonly TextBlock error = new TextBlock { Foreground = Brushes.IndianRed, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        readonly Controller controller;
        readonly Func<string, System.Threading.Tasks.Task> login;
        readonly Dictionary<string, CliConnection> connections = new Dictionary<string, CliConnection>(StringComparer.Ordinal);
        readonly TextBlock banner = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false, Margin = new Thickness(0, 0, 0, 4) };

        public SettingsWindow(StateStore state, IReadOnlyList<ServiceConfig> services, Func<string, ServiceSnapshot> last,
            Action applied, bool subscriptions = false, int fallbackRefreshSeconds = 300, Func<string> telemetryError = null,
            Controller controller = null, Func<string, System.Threading.Tasks.Task> login = null)
        {
            this.state = state;
            this.applied = applied;
            this.controller = controller;
            this.login = login;
            initial = (state.Theme, (decimal)Math.Round(state.BackgroundOpacity * 100),
                (decimal)Math.Round(state.Scale * 100), state.Compact, state.RefreshSeconds ?? fallbackRefreshSeconds);
            Title = "Подключения и подписки — Лимиты нейросетей";
            Width = 620;
            Height = 640;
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
            providerPanel.Children.Add(banner);
            foreach (var service in services)
                providerPanel.Children.Add(ProviderFields(service, last?.Invoke(service.Id)));

            tabs = new TabControl
            {
                ItemsSource = new[]
                {
                    new TabItem { Header = "Подключения", Content = Scroller(providerPanel) },
                    new TabItem { Header = "Виджет", Content = Scroller(general) }
                },
                SelectedIndex = subscriptions ? 0 : 1
            };
            Opened += (_, _) => _ = CheckAllAsync(false);

            var save = new Button { Content = "Сохранить", IsDefault = true, MinWidth = 100 };
            save.Click += (_, _) => Save();
            var cancel = new Button { Content = "Отмена", IsCancel = true, MinWidth = 85 };
            cancel.Click += (_, _) => Close();
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
            buttons.Children.Add(cancel);
            buttons.Children.Add(save);
            var rescan = new Button { Content = "Найти CLI снова", IsVisible = controller != null };
            rescan.Click += (_, _) => _ = CheckAllAsync(true);
            var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            bar.Children.Add(rescan);
            Grid.SetColumn(buttons, 1);
            bar.Children.Add(buttons);
            var footer = new StackPanel { Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
            footer.Children.Add(error);
            footer.Children.Add(bar);
            var root = new DockPanel { Margin = new Thickness(18, 12, 18, 15) };
            DockPanel.SetDock(footer, Dock.Bottom);
            root.Children.Add(footer);
            root.Children.Add(tabs);
            Content = root;
            KeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
        }

        internal bool Checking => connections.Values.Any(c => c?.State == CliConnectionState.Checking) || !banner.IsVisible && controller != null;

        public void SelectTab(bool subscriptions) => tabs.SelectedIndex = subscriptions ? 0 : 1;

        Control ProviderFields(ServiceConfig service, ServiceSnapshot snapshot)
        {
            string title = service.Title ?? service.Id;
            ProviderPreferences saved = state.Preferences(service.Id);
            var row = new ProviderRow { Id = service.Id, Title = title, Enabled = saved.Enabled };

            var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var meta = new TextBlock { FontSize = 11.5, Opacity = .65, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Menlo, Consolas, monospace") };
            var dot = new Avalonia.Controls.Shapes.Ellipse { Width = 8, Height = 8, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            var statusLine = new StackPanel { Orientation = Orientation.Horizontal };
            statusLine.Children.Add(dot);
            statusLine.Children.Add(status);

            var connect = new Button { MinWidth = 120 };
            var check = new Button { Content = "Проверить", MinWidth = 120 };
            var path = new Button { Content = "Указать путь…", MinWidth = 120 };
            row.Visible = new CheckBox { Content = "Показывать в карточке", IsChecked = saved.Visible };
            AutomationProperties.SetName(connect, title + " — подключение");
            AutomationProperties.SetName(check, title + " — проверить");
            AutomationProperties.SetName(path, title + " — путь к CLI");
            AutomationProperties.SetName(row.Visible, title + " — показывать в карточке");

            void Render()
            {
                connections.TryGetValue(service.Id, out var c);
                var state = c?.State ?? (controller == null ? (CliConnectionState?)null : CliConnectionState.Checking);
                (string text, string color) = state switch
                {
                    CliConnectionState.Connected => (row.Enabled ? "Подключено · вход выполнен" : "Вход выполнен · не подключено", row.Enabled ? "#17803D" : "#2F6FED"),
                    CliConnectionState.NeedsLogin => ("CLI найден, вход не выполнен", "#B26B00"),
                    CliConnectionState.NotFound => ("CLI не найден", "#9AA0AA"),
                    CliConnectionState.Failed => ("CLI ответил с ошибкой" + (c?.Detail != null ? ": " + c.Detail : ""), "#B42318"),
                    CliConnectionState.Checking => ("Проверка…", "#9AA0AA"),
                    _ => (row.Enabled ? "Сбор лимитов включён" : "Сбор лимитов выключен", "#9AA0AA")
                };
                if (c?.Plan != null && state == CliConnectionState.Connected) text += " · тариф " + c.Plan;
                status.Text = text;
                dot.Fill = Brush.Parse(color);
                string exe = c?.Executable ?? controller?.ResolveExecutable(service.Id, row.Command == "" ? null : row.Command);
                meta.Text = exe != null ? Controller.ExecutableName(service.Id) + " · " + exe
                    : state == CliConnectionState.NotFound ? "Искали: PATH (процесс, пользователь, система) и папки установщиков" : "";
                meta.IsVisible = meta.Text.Length > 0;

                connect.IsVisible = state != CliConnectionState.NotFound || row.Enabled;
                connect.Content = row.Enabled ? "Отключить" : state == CliConnectionState.NeedsLogin ? "Войти…" : "Подключить";
                connect.Classes.Set("accent", !row.Enabled && state is CliConnectionState.Connected or CliConnectionState.NeedsLogin);
                check.IsEnabled = state != CliConnectionState.Checking;
                path.IsVisible = state is CliConnectionState.NotFound or CliConnectionState.Failed || row.Command != null;
                row.Visible.IsEnabled = row.Enabled;
            }
            row.Render = Render;

            connect.Click += async (_, _) =>
            {
                connections.TryGetValue(service.Id, out var c);
                if (row.Enabled) row.Enabled = false;
                else if (c?.State == CliConnectionState.NeedsLogin && login != null)
                {
                    await login(service.Id);
                    await CheckAsync(row);
                    if (connections.GetValueOrDefault(service.Id)?.State == CliConnectionState.Connected) row.Enabled = true;
                }
                else row.Enabled = true;   // подключить можно и без проверки: сбор лимитов сам покажет статус
                Render();
            };
            check.Click += (_, _) => _ = CheckAsync(row);
            path.Click += async (_, _) =>
            {
                var files = await StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
                {
                    Title = title + " — выберите исполняемый файл CLI", AllowMultiple = false
                });
                string picked = files.Count > 0 && files[0].Path is { IsFile: true } uri ? uri.LocalPath : null;
                if (picked == null) return;
                row.Command = picked;
                await CheckAsync(row);
                if (connections.GetValueOrDefault(service.Id)?.State == CliConnectionState.Connected) row.Enabled = true;
                Render();
            };

            var head = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 12 };
            var badge = CardWindow.ProviderBadge(service.Id);
            badge.VerticalAlignment = VerticalAlignment.Top;
            head.Children.Add(badge);
            var info = new StackPanel { Spacing = 3 };
            info.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, FontSize = 15 });
            info.Children.Add(statusLine);
            info.Children.Add(meta);
            Grid.SetColumn(info, 1);
            head.Children.Add(info);
            var actions = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
            actions.Children.Add(connect);
            actions.Children.Add(check);
            actions.Children.Add(path);
            Grid.SetColumn(actions, 2);
            head.Children.Add(actions);

            var details = new StackPanel { Spacing = 6 };
            details.Children.Add(row.Visible);
            row.Plan = new TextBox { Text = saved.Plan ?? "", PlaceholderText = "Автоматически", MaxLength = 40, HorizontalAlignment = HorizontalAlignment.Stretch };
            details.Children.Add(Field(title + " · Тариф", row.Plan, "Тариф вручную"));
            if (snapshot?.AutoPlan != null)
                details.Children.Add(new TextBlock { Text = (snapshot.AutoPlanIsLevel ? "Уровень аккаунта · " : "Тариф провайдера · ") + snapshot.AutoPlan, FontSize = 12, Opacity = .72 });
            row.Url = new TextBox { Text = saved.Url ?? "", PlaceholderText = service.Url ?? "https://", HorizontalAlignment = HorizontalAlignment.Stretch };
            row.ProfileUrl = new TextBox { Text = saved.ProfileUrl ?? "", PlaceholderText = service.ProfileUrl ?? "https://", HorizontalAlignment = HorizontalAlignment.Stretch };
            details.Children.Add(LinkField(title, "Страница лимитов", row.Url, service.Url));
            details.Children.Add(LinkField(title, "Страница подписки", row.ProfileUrl, service.ProfileUrl));
            var expander = new Expander { Header = "Тариф и ссылки", Content = details, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(46, 4, 0, 0) };

            var fields = new StackPanel { Spacing = 4 };
            fields.Children.Add(head);
            fields.Children.Add(expander);
            rows.Add(row);
            Render();
            return new Border { Child = fields, BorderBrush = Brushes.Gray, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 0, 0, 12) };
        }

        async System.Threading.Tasks.Task CheckAsync(ProviderRow row)
        {
            if (controller == null) return;
            connections[row.Id] = new CliConnection(row.Id, CliConnectionState.Checking, null, null, null);
            row.Render();
            var result = await controller.ProbeAsync(row.Id, string.IsNullOrEmpty(row.Command) ? null : row.Command);
            if (result.State == CliConnectionState.Checking) result = connections.GetValueOrDefault(row.Id);
            connections[row.Id] = result;
            row.Render();
        }

        // Открытие окна и «Найти CLI снова»: проверка всех сервисов; авторизованные CLI без явного выбора подключаются сами.
        async System.Threading.Tasks.Task CheckAllAsync(bool includeDecided)
        {
            if (controller == null) return;
            foreach (var row in rows) { connections[row.Id] = new CliConnection(row.Id, CliConnectionState.Checking, null, null, null); row.Render(); }
            var results = await controller.DiscoverAsync(state, includeDecided: true);
            int auto = 0;
            foreach (var result in results)
            {
                var row = rows.FirstOrDefault(r => r.Id == result.Id);
                if (row == null) continue;
                connections[result.Id] = result;
                bool enabledNow = state.Preferences(result.Id).Enabled;
                if (enabledNow && !row.Enabled) { row.Enabled = true; auto++; }
                row.Render();
            }
            int ready = results.Count(r => r.State == CliConnectionState.Connected);
            banner.Text = auto > 0 ? $"Найдено CLI с выполненным входом: {ready}. Новые подключены автоматически: {auto}."
                : ready > 0 ? $"CLI с выполненным входом: {ready}." : "CLI с выполненным входом не найдено. Установите CLI сервиса или укажите путь к нему.";
            banner.IsVisible = true;
            applied?.Invoke();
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
                    tabs.SelectedIndex = 0;
                    error.Text = row.Title + " · Укажите ссылку HTTPS без имени пользователя и пароля.";
                    error.IsVisible = true;
                    invalid.Focus();
                    return;
                }
                providerSettings[row.Id] = new ProviderPreferences(row.Enabled, row.Visible.IsChecked == true,
                    row.Plan.Text, row.Url.Text, row.ProfileUrl.Text, row.Command);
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
