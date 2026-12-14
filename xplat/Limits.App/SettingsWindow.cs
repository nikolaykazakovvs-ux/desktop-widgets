using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using DesktopWidgets.Limits.Core;

namespace DesktopWidgets.Limits.App
{
    public sealed class SettingsWindow : Window
    {
        sealed class ProviderRow(string id, string title, bool enabled)
        {
            public readonly string Id = id, Title = title;
            public bool Enabled = enabled, EnabledEdited, Checking;
            public string Command; // null — прежний путь; "" — убрать пользовательский путь
            public CliConnection Connection;
            public Border Surface;
            public StackPanel Details;
            public CheckBox Visible, AllowDesktopSession;
            public bool InitialDesktopSession;
            public TextBox Plan, Url, ProfileUrl;
            public Action Render;
        }

        readonly StateStore state;
        readonly Action applied;
        readonly Controller controller;
        readonly Func<string, Task> login;
        readonly (string Theme, decimal Opacity, decimal Scale, bool Compact, int Interval) initial;
        readonly List<ProviderRow> rows = [];
        readonly Border surface, segments, banner;
        readonly TextBlock title, discovery;
        readonly TextBlock error = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
        readonly Button connectionsTab, widgetTab, rescan;
        readonly ScrollViewer connectionsPage, widgetPage;
        readonly ComboBox theme;
        readonly NumericUpDown opacity, scale, refresh;
        readonly CheckBox compact;
        CardWindow.Palette palette;
        bool checkingAll, closed;

        public SettingsWindow(StateStore state, IReadOnlyList<ServiceConfig> services, Func<string, ServiceSnapshot> last,
            Action applied, bool subscriptions = false, int fallbackRefreshSeconds = 300, Func<string> telemetryError = null,
            Controller controller = null, Func<string, Task> login = null)
        {
            this.state = state;
            this.applied = applied;
            this.controller = controller;
            this.login = login;
            initial = (state.Theme, (decimal)Math.Round(state.BackgroundOpacity * 100),
                (decimal)Math.Round(state.Scale * 100), state.Compact, state.RefreshSeconds ?? fallbackRefreshSeconds);
            Title = "Подключения и подписки — Лимиты нейросетей";
            Width = 392;
            MaxHeight = 500;
            SizeToContent = SizeToContent.Height;
            CanResize = false;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            WindowDecorations = WindowDecorations.None;
            ShowActivated = Program.Options?.SelfTestDir == null;
            Background = Brushes.Transparent;
            TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
            RequestedThemeVariant = state.Theme switch { "light" => ThemeVariant.Light, "dark" => ThemeVariant.Dark, _ => ThemeVariant.Default };

            title = Line("Подключения и подписки", 15, FontWeight.SemiBold);
            var dragArea = new Border { Child = title, Background = Brushes.Transparent };
            dragArea.PointerPressed += (_, e) =>
            {
                if (e.GetCurrentPoint(dragArea).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
            };
            rescan = IconButton("↻", "Найти CLI снова");
            rescan.IsVisible = controller != null;
            rescan.Click += async (_, _) => await CheckAllAsync();
            var close = IconButton("✕", "Закрыть (Esc)");
            close.Click += (_, _) => Close();
            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 4 };
            Put(header, dragArea, 0);
            Put(header, rescan, 1);
            Put(header, close, 2);

            connectionsTab = TextButton("Подключения");
            widgetTab = TextButton("Виджет");
            connectionsTab.Click += (_, _) => SelectTab(true);
            widgetTab.Click += (_, _) => SelectTab(false);
            var tabButtons = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 3 };
            Put(tabButtons, connectionsTab, 0);
            Put(tabButtons, widgetTab, 1);
            segments = new Border { Child = tabButtons, CornerRadius = new CornerRadius(7), Padding = new Thickness(3) };
            var top = new StackPanel { Spacing = 8, Margin = new Thickness(0, 0, 0, 8), Children = { header, segments } };

            discovery = new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap };
            banner = new Border
            {
                Child = discovery, CornerRadius = new CornerRadius(7), Padding = new Thickness(8, 5), IsVisible = controller != null
            };
            var providerPanel = new StackPanel { Spacing = 5, Children = { banner } };
            foreach (var service in services)
                providerPanel.Children.Add(ProviderFields(service, last?.Invoke(service.Id)));
            connectionsPage = Scroller(providerPanel);

            var publication = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
            void UpdatePublication()
            {
                string code = telemetryError?.Invoke();
                publication.IsVisible = code != null;
                publication.Text = code == "writer_already_running" ? "Снимки квот публикует другой виджет. Ожидаем освобождения каталога."
                    : "Не удалось опубликовать снимок квот (" + code + ").";
            }
            var timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (_, _) => UpdatePublication();

            theme = new ComboBox
            {
                ItemsSource = new[] { "Системная", "Светлая", "Тёмная" },
                SelectedIndex = state.Theme switch { "dark" => 2, "auto" => 0, _ => 1 },
                Width = 145, HorizontalAlignment = HorizontalAlignment.Left
            };
            opacity = Number(initial.Opacity, (decimal)(StateStore.MinBackgroundOpacity * 100), 100, 5);
            scale = Number(initial.Scale, (decimal)(StateStore.MinScale * 100), (decimal)(StateStore.MaxScale * 100), 5);
            compact = new CheckBox { Content = "Компактная карточка", IsChecked = state.Compact };
            refresh = Number(initial.Interval, 60, 86400, 60);
            var general = new StackPanel { Spacing = 8, Children =
            {
                publication, Field("Тема", theme), Field("Непрозрачность фона, %", opacity),
                Field("Размер карточки, %", scale), Field("Интервал опроса, сек", refresh), compact
            }};
            widgetPage = Scroller(general);
            var pages = new Grid { Children = { connectionsPage, widgetPage } };

            var save = TextButton("Сохранить");
            save.IsDefault = true;
            save.Classes.Add("accent");
            save.Click += (_, _) => Save();
            var cancel = TextButton("Отмена");
            cancel.Click += (_, _) => Close();
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 6,
                Children = { cancel, save }
            };
            var footer = new StackPanel { Spacing = 6, Margin = new Thickness(0, 8, 0, 0), Children = { error, actions } };
            var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Children = { top, pages, footer } };
            Grid.SetRow(pages, 1);
            Grid.SetRow(footer, 2);
            surface = new Border
            {
                Child = root, CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1),
                Margin = new Thickness(5), Padding = new Thickness(10)
            };
            Content = surface;
            if (OperatingSystem.IsWindows()) WindowsWindowRegion.Attach(this);
            UpdatePalette();
            SelectTab(subscriptions);
            ActualThemeVariantChanged += (_, _) => UpdatePalette();
            Opened += async (_, _) =>
            {
                UpdatePublication();
                if (telemetryError != null) timer.Start();
                await CheckAllAsync();
            };
            Closed += (_, _) => { closed = true; timer.Stop(); };
            AddHandler(KeyDownEvent, (_, e) =>
            {
                if (e.Key != Key.Escape) return;
                e.Handled = true;
                Close();
            }, RoutingStrategies.Tunnel);
        }

        internal bool Checking => controller != null && (checkingAll || rows.Any(row => row.Checking));
        internal string CommandOverride(string id) => rows.FirstOrDefault(row => row.Id == id)?.Command;

        public void SelectTab(bool subscriptions)
        {
            connectionsPage.IsVisible = subscriptions;
            widgetPage.IsVisible = !subscriptions;
            UpdateTabColors();
        }

        void UpdatePalette()
        {
            palette = new CardWindow.Palette(ActualThemeVariant == ThemeVariant.Dark);
            surface.Background = new SolidColorBrush(palette.Surface);
            surface.BorderBrush = palette.Border;
            title.Foreground = palette.Text;
            segments.Background = palette.Track;
            banner.Background = palette.Chip;
            discovery.Foreground = palette.Text2;
            error.Foreground = palette.Bad;
            UpdateTabColors();
            foreach (var row in rows) row.Render();
        }

        void UpdateTabColors()
        {
            connectionsTab.Background = connectionsPage.IsVisible ? surface.Background : Brushes.Transparent;
            widgetTab.Background = widgetPage.IsVisible ? surface.Background : Brushes.Transparent;
            connectionsTab.Foreground = connectionsPage.IsVisible ? palette.Text : palette.Text2;
            widgetTab.Foreground = widgetPage.IsVisible ? palette.Text : palette.Text2;
        }

        Control ProviderFields(ServiceConfig service, ServiceSnapshot snapshot)
        {
            string name = service.Title ?? service.Id;
            var saved = state.Preferences(service.Id);
            var row = new ProviderRow(service.Id, name, saved.Enabled);

            var nameLabel = Line(name, 12, FontWeight.SemiBold);
            var planLabel = Line("", 10);
            var plan = new Border { Child = planLabel, MaxWidth = 58, Padding = new Thickness(4, 1), CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center };
            var dot = new Avalonia.Controls.Shapes.Ellipse { Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center };
            var status = Line("", 10);
            var statusLine = new StackPanel
            {
                Spacing = 4, Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
                Children = { dot, status }
            };
            status.MaxWidth = 62;
            var check = IconButton("↻", name + " — проверить");
            var detailsButton = IconButton("⚙", name + " — настройки подключения");
            var signIn = TextButton("Войти…");
            signIn.Padding = new Thickness(4, 1);
            AutomationProperties.SetName(signIn, name + " — войти");
            // The switch is independent from login and from settings disclosure.
            var enabled = new ToggleSwitch { IsChecked = row.Enabled, MinWidth = 0, MinHeight = 0,
                Padding = new Thickness(0), OnContent = null, OffContent = null, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(enabled, name + " — включить сбор лимитов");
            enabled.IsCheckedChanged += (_, _) =>
            {
                bool value = enabled.IsChecked == true;
                if (row.Enabled == value) return;
                row.Enabled = value;
                row.EnabledEdited = true;
                row.Render();
            };

            var head = new Grid
            {
                Height = 46, ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto,Auto,Auto,Auto,Auto"), ColumnSpacing = 3
            };
            Put(head, CardWindow.ProviderBadge(service.Id), 0);
            Put(head, nameLabel, 1);
            Put(head, plan, 2);
            Put(head, statusLine, 3);
            Put(head, check, 4);
            Put(head, signIn, 5);
            Put(head, detailsButton, 6);
            Put(head, enabled, 7);

            row.Details = new StackPanel { Spacing = 5, IsVisible = false, Margin = new Thickness(0, 0, 0, 8) };
            detailsButton.Click += (_, _) => SetExpanded(row, !row.Details.IsVisible);
            check.Click += async (_, _) => await CheckAsync(row);
            signIn.Click += async (_, _) =>
            {
                if (login == null || row.Checking || checkingAll) return;
                row.Checking = true;
                rescan.IsEnabled = false;
                row.Render();
                try { await login(row.Id); }
                finally
                {
                    row.Checking = false;
                    if (!closed) rescan.IsEnabled = !Checking;
                }
                if (closed) return;
                await CheckAsync(row);
                if (row.Connection?.State == CliConnectionState.Connected)
                {
                    row.Enabled = true;
                    row.EnabledEdited = true;
                    row.Render();
                }
            };

            row.Visible = new CheckBox { Content = "Показывать в карточке", IsChecked = saved.Visible };
            AutomationProperties.SetName(row.Visible, name + " — показывать в карточке");
            row.Details.Children.Add(row.Visible);
            if (row.Id == "claude")
            {
                row.InitialDesktopSession = saved.AllowDesktopSession == true;
                row.AllowDesktopSession = new CheckBox
                {
                    Content = "Кредиты Claude Duet (из приложения Claude)", IsChecked = row.InitialDesktopSession, FontSize = 12
                };
                row.Details.Children.Add(row.AllowDesktopSession);
            }
            row.Plan = new TextBox { Text = saved.Plan ?? "", PlaceholderText = "Автоматически", MaxLength = 40 };
            row.Plan.TextChanged += (_, _) => row.Render();
            row.Details.Children.Add(Field(name + " · Тариф", row.Plan, "Тариф вручную"));
            row.Url = new TextBox { Text = saved.Url ?? "", PlaceholderText = service.Url ?? "https://" };
            row.ProfileUrl = new TextBox { Text = saved.ProfileUrl ?? "", PlaceholderText = service.ProfileUrl ?? "https://" };
            row.Details.Children.Add(LinkField(name, "Страница лимитов", row.Url, service.Url));
            row.Details.Children.Add(LinkField(name, "Страница подписки", row.ProfileUrl, service.ProfileUrl));

            var pathLabel = Line("", 11);
            var pickPath = TextButton("Выбрать…");
            var resetPath = IconButton("✕", name + " — сбросить путь к CLI");
            var pathEditor = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 4 };
            Put(pathEditor, pathLabel, 0);
            Put(pathEditor, pickPath, 1);
            Put(pathEditor, resetPath, 2);
            row.Details.Children.Add(Field(name + " · Путь к CLI", pathEditor, "Путь к CLI"));
            pickPath.Click += async (_, _) =>
            {
                var files = await StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
                {
                    Title = name + " — выберите исполняемый файл CLI", AllowMultiple = false
                });
                if (closed || files.Count == 0 || files[0].Path is not { IsFile: true } uri) return;
                await ChangeCommandAsync(uri.LocalPath, enableIfConnected: true);
            };
            resetPath.Click += async (_, _) => await ChangeCommandAsync("", enableIfConnected: false);
            async Task ChangeCommandAsync(string command, bool enableIfConnected)
            {
                row.Command = command;
                row.Connection = null;
                row.Render();
                await CheckAsync(row);
                if (!closed && enableIfConnected && row.Connection?.State == CliConnectionState.Connected)
                {
                    row.Enabled = true;
                    row.EnabledEdited = true;
                    row.Render();
                }
            }

            row.Surface = new Border
            {
                Child = new StackPanel { Children = { head, row.Details } },
                CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(6, 0)
            };
            row.Render = () =>
            {
                var connection = row.Connection;
                var result = row.Checking || checkingAll ? CliConnectionState.Checking : connection?.State;
                (string text, IBrush color) = result switch
                {
                    CliConnectionState.Connected => (row.Enabled ? "Подключён" : "Вход есть", row.Enabled ? palette.Ok : palette.Info),
                    CliConnectionState.NeedsLogin => ("Нужен вход", palette.Warn),
                    CliConnectionState.NotFound => ("Нет CLI", palette.Muted),
                    CliConnectionState.Failed => ("Ошибка", palette.Bad),
                    CliConnectionState.Checking => ("Проверка…", palette.Muted),
                    _ => (row.Enabled ? "Включён" : "Выключен", palette.Muted)
                };
                status.Text = text;
                status.Foreground = palette.Text2;
                dot.Fill = color;
                nameLabel.Foreground = palette.Text;
                string planValue = string.IsNullOrWhiteSpace(row.Plan.Text) ? connection?.Plan ?? snapshot?.AutoPlan : row.Plan.Text.Trim();
                plan.IsVisible = !string.IsNullOrWhiteSpace(planValue);
                planLabel.Text = planValue;
                planLabel.Foreground = palette.ChipText;
                plan.Background = palette.Chip;
                ToolTip.SetTip(plan, planValue);
                string configuredPath = row.Command ?? saved.Command;
                string executable = connection?.Executable ?? controller?.ResolveExecutable(row.Id, row.Command);
                string path = string.IsNullOrEmpty(configuredPath) ? executable : configuredPath;
                ToolTip.SetTip(nameLabel, path == null ? name : name + "\n" + path);
                ToolTip.SetTip(statusLine, path == null ? text : text + "\n" + path);
                pathLabel.Text = path == null ? "Автопоиск" : Path.GetFileName(path);
                ToolTip.SetTip(pathLabel, path);
                row.Surface.BorderBrush = palette.Border;
                enabled.IsChecked = row.Enabled;
                bool busy = row.Checking || checkingAll;
                check.IsEnabled = controller != null && !busy;
                signIn.IsVisible = result == CliConnectionState.NeedsLogin;
                signIn.IsEnabled = login != null && !busy;
                pickPath.IsEnabled = !busy;
                resetPath.IsEnabled = !busy && !string.IsNullOrEmpty(configuredPath);
                row.Visible.IsEnabled = row.Enabled;
                detailsButton.Content = row.Details.IsVisible ? "⌄" : "⚙";
            };
            rows.Add(row);
            return row.Surface;
        }

        static void SetExpanded(ProviderRow row, bool expanded)
        {
            row.Details.IsVisible = expanded;
            row.Render();
        }

        async Task CheckAsync(ProviderRow row)
        {
            if (controller == null || checkingAll || row.Checking) return;
            row.Checking = true;
            rescan.IsEnabled = false;
            row.Render();
            try
            {
                var connection = await controller.ProbeAsync(row.Id, row.Command);
                if (connection.State != CliConnectionState.Checking) row.Connection = connection;
            }
            finally
            {
                row.Checking = false;
                if (!closed)
                {
                    rescan.IsEnabled = !Checking;
                    row.Render();
                }
            }
        }

        async Task CheckAllAsync()
        {
            if (controller == null || Checking) return;
            checkingAll = true;
            rescan.IsEnabled = false;
            discovery.Text = "Поиск CLI…";
            foreach (var row in rows) row.Render();
            try
            {
                var results = await controller.DiscoverAsync(state, includeDecided: true);
                if (closed) return;
                int auto = 0;
                foreach (var result in results)
                {
                    var row = rows.FirstOrDefault(r => r.Id == result.Id);
                    if (row == null) continue;
                    if (row.Command != null)
                    {
                        var pending = await controller.ProbeAsync(row.Id, row.Command);
                        if (pending.State != CliConnectionState.Checking) row.Connection = pending;
                    }
                    else if (result.State != CliConnectionState.Checking) row.Connection = result;
                    if (!row.EnabledEdited && !row.Enabled && state.Preferences(row.Id).Enabled)
                    {
                        row.Enabled = true;
                        auto++;
                    }
                }
                int ready = rows.Count(row => row.Connection?.State == CliConnectionState.Connected);
                discovery.Text = auto > 0 ? $"CLI с выполненным входом: {ready}. Подключено автоматически: {auto}."
                    : ready > 0 ? $"CLI с выполненным входом: {ready}." : "CLI с выполненным входом не найдены.";
                if (!closed) applied?.Invoke();
            }
            catch (Exception ex)
            {
                controller.Log.Write("Поиск CLI: " + ex.GetType().Name);
                discovery.Text = "Не удалось проверить подключения. Повторите поиск CLI.";
            }
            finally
            {
                checkingAll = false;
                if (!closed)
                {
                    rescan.IsEnabled = true;
                    foreach (var row in rows) row.Render();
                }
            }
        }

        Control LinkField(string provider, string label, TextBox input, string fallback)
        {
            string Target() => StateStore.UserLink(string.IsNullOrWhiteSpace(input.Text) ? fallback : input.Text);
            var open = TextButton("Открыть");
            open.IsEnabled = Target() != null;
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
            var editor = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 4 };
            Put(editor, input, 0);
            Put(editor, open, 1);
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
                    SelectTab(true);
                    SetExpanded(row, true);
                    error.Text = row.Title + " · Укажите ссылку HTTPS без имени пользователя и пароля.";
                    error.IsVisible = true;
                    invalid.Focus();
                    invalid.BringIntoView();
                    return;
                }
                bool? allowDesktop = row.AllowDesktopSession?.IsChecked;
                providerSettings[row.Id] = new ProviderPreferences(row.Enabled, row.Visible.IsChecked == true,
                    row.Plan.Text, row.Url.Text, row.ProfileUrl.Text, row.Command,
                    allowDesktop == row.InitialDesktopSession ? null : allowDesktop);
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

        static NumericUpDown Number(decimal value, decimal min, decimal max, decimal step) => new()
        {
            Value = value, Minimum = min, Maximum = max, Increment = step, FormatString = "0", Width = 145,
            HorizontalAlignment = HorizontalAlignment.Left
        };

        static TextBlock Line(string text, double size, FontWeight weight = FontWeight.Normal) => new()
        {
            Text = text, FontSize = size, FontWeight = weight, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        static Button TextButton(string text) => new()
        {
            Content = text, FontSize = 12, MinHeight = 25, MinWidth = 0, Padding = new Thickness(8, 3),
            CornerRadius = new CornerRadius(5), HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };

        static Button IconButton(string glyph, string label)
        {
            var button = TextButton(glyph);
            button.Width = 24;
            button.Padding = new Thickness(0);
            button.Background = Brushes.Transparent;
            button.BorderThickness = new Thickness(0);
            AutomationProperties.SetName(button, label);
            ToolTip.SetTip(button, label);
            return button;
        }

        static Control Field(string name, Control input, string label = null)
        {
            AutomationProperties.SetName(input, name);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("124,*"), ColumnSpacing = 6 };
            Put(row, new TextBlock { Text = label ?? name, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap }, 0);
            Put(row, input, 1);
            return row;
        }

        static void Put(Grid grid, Control control, int column)
        {
            Grid.SetColumn(control, column);
            grid.Children.Add(control);
        }

        static ScrollViewer Scroller(Control content) => new()
        {
            Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
    }
}
