using System;
using System.Threading.Tasks;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using DesktopWidgets.Limits.Core;
using DesktopWidgets.Limits.Menu;
using DesktopWidgets.Limits.Platform;

namespace DesktopWidgets.Limits.App
{
    public sealed partial class App : Application
    {
        public Controller Controller { get; private set; }
        public CardWindow Card { get; private set; }
        public WidgetHeader Header { get; private set; }
        public TrayIcon Tray { get; private set; }
        public StateStore State { get; private set; }
        WindowsShortcut usingShortcut;
        SettingsWindow settings;
        string shortcutError;
        internal nint ShortcutHandle => usingShortcut?.Handle ?? 0;
        internal string ShortcutError => shortcutError;
        long? deactivatedAt;
        internal bool StartupActivated { get; private set; }
        DateTime? lastAttempt;

        public override void Initialize()
        {
            Styles.Add(new FluentTheme());
            Styles.Add(CardMenuStyle());
            Name = "Лимиты нейросетей";
        }

        // Меню карточки в цветах CardWindow.Palette; подключается после FluentTheme, чтобы перекрыть его оформление.
        internal static IStyle CardMenuStyle() => new StyleInclude(new Uri("avares://LimitsXplat/"))
        {
            Source = new Uri("avares://LimitsXplat/CardMenuStyles.axaml")
        };

        public override void OnFrameworkInitializationCompleted()
        {
            var desktop = (IClassicDesktopStyleApplicationLifetime)ApplicationLifetime;
            var o = Program.Options;
            var paths = new AppPaths(o.TelemetryDir, o.ConfigDir);
            State = new StateStore(paths.ConfigDirectory);
            Controller = new Controller(o, paths, State);
            Header = new WidgetHeader();
            Header.ThemeRequested += CycleTheme;
            Header.PinRequested += ToggleTopmost;
            Header.HideRequested += HideCard;
            Card = new CardWindow(State, VisibleServices(), Header);
            ConnectCard(Card, Header, State);
            ActualThemeVariantChanged += (_, __) => ApplyPalette();
            ApplyAppearance();
            Controller.Updated += s =>
            {
                Card.Render(s);
                if (previewCard?.IsVisible == true) previewCard.Render(s);
                if (s.LastAttemptAt.HasValue && (!lastAttempt.HasValue || s.LastAttemptAt > lastAttempt))
                    lastAttempt = s.LastAttemptAt;
                UpdateHeader();
            };
            Controller.RefreshStateChanged += UpdateHeader;
            Card.Deactivated += (_, _) => deactivatedAt = Environment.TickCount64;
            Card.Closing += (_, e) =>
            {
                if (e.CloseReason is WindowCloseReason.WindowClosing or WindowCloseReason.Undefined)
                {
                    e.Cancel = true;
                    HideCard();
                }
            };
            Card.SizeChanged += (_, __) =>
            {
                if (Card.IsVisible) Dispatcher.UIThread.Post(() => Card.Place(), DispatcherPriority.Background);
            };
            // Смена конфигурации мониторов (отключение, смена разрешения) — вернуть карточку в видимую область.
            Card.Screens.Changed += (_, __) => Dispatcher.UIThread.Post(() => Card.Place(), DispatcherPriority.Background);
            Controller.WokeUp += _ => Dispatcher.UIThread.Post(() => Card.Place());

            if (!o.UpdateProbe && Environment.GetEnvironmentVariable("LIMITS_ISOLATED_DESKTOP") != "1")
                usingShortcut = WindowsShortcut.Register(State.Hotkey, ToggleCard, out shortcutError);
            if (shortcutError != null) Controller.Log.Write(shortcutError);
            Tray = BuildTray();
            desktop.Exit += (_, __) => usingShortcut?.Dispose();
            if (!State.Hidden || o.SelfTestDir != null)
            {
                void OnActivation(object sender, EventArgs args) => StartupActivated = true;
                Card.Activated += OnActivation;
                Card.ShowPlaced();
                Dispatcher.UIThread.Post(() => Card.Activated -= OnActivation, DispatcherPriority.ApplicationIdle);
                StartupActivated |= Card.IsActive;
            }
            if (OperatingSystem.IsWindows()) Program.Instance.Listen(() => Dispatcher.UIThread.Post(ShowCard));
            SyncTray();
            StartTrayHover();
            desktop.Exit += (_, __) =>
            {
                StopTrayHover();
                State.Save();
                Controller.Dispose();
                Tray?.Dispose();
            };
            Controller.Start();
            // Новое устройство: уже установленные и авторизованные CLI подключаются без участия пользователя.
            _ = DiscoverOnStartAsync();
            InitializeUpdates(o, paths, desktop);
            if (o.SelfTestDir != null) _ = SelfTest.RunAsync(this, o, desktop);
            base.OnFrameworkInitializationCompleted();
        }

        void ConnectCard(CardWindow card, WidgetHeader header, StateStore view)
        {
            header.SetLayoutMode(view.Layout);
            header.LayoutRequested += () =>
            {
                view.SetLayout(view.Layout == WidgetLayout.Tabs ? WidgetLayout.Feed : WidgetLayout.Tabs);
                card.ApplyLayout();
                header.SetLayoutMode(view.Layout);
            };
            header.RefreshRequested += () => _ = Controller.RefreshAsync();
            header.MenuRequested += button => OpenCardMenu(button, true, card.IsTrayPreview);
            card.ActionRequested += id => _ = LoginAsync(id);
            card.LinkError += ShowMenuError;
            card.SubscriptionsRequested += () => OpenSettings(true);
            card.ContextRequested += (_, e) =>
            {
                if (e.Handled) return;
                OpenCardMenu(card, false, card.IsTrayPreview);
                e.Handled = true;
            };
        }

        ServiceConfig[] VisibleServices() => Controller.Services.Where(service => State.IsProviderVisible(service.Id)).ToArray();

        void UpdateHeader()
        {
            Header.SetRefreshState(Controller.IsRefreshing, lastAttempt);
            if (previewCard?.IsVisible == true) previewHeader.SetRefreshState(Controller.IsRefreshing, lastAttempt);
            SyncTray();
        }

        void ApplyPalette()
        {
            bool dark = ActualThemeVariant == ThemeVariant.Dark;
            Header.ApplyPalette(dark, State.Theme, State.Topmost, State.BackgroundOpacity);
            Card.ApplyAppearance(dark);
            if (previewCard?.IsVisible == true) ApplyPreviewAppearance(dark);
        }

        void ApplyAppearance()
        {
            RequestedThemeVariant = State.Theme switch
            {
                "light" => ThemeVariant.Light,
                "dark" => ThemeVariant.Dark,
                _ => ThemeVariant.Default
            };
            ApplyPalette();
        }

        void CycleTheme()
        {
            State.Theme = State.Theme switch { "light" => "dark", "dark" => "auto", _ => "light" };
            State.Save();
            ApplyAppearance();
            SyncTray();
        }

        void ToggleTopmost()
        {
            Card.SetTopmost(!Card.Topmost);
            SyncTray();
            Header.ApplyPalette(ActualThemeVariant == ThemeVariant.Dark, State.Theme, State.Topmost, State.BackgroundOpacity);
        }

        void ApplySettings()
        {
            bool startNewProvider = Controller.ApplySettings(State);
            var services = VisibleServices();
            Card.SetProviders(services);
            foreach (var service in services)
                if (Controller.Last(service.Id) is { } snapshot) Card.Render(snapshot);
            if (previewCard != null) UpdatePreviewProviders(services);
            if (Card.Topmost != State.Topmost) Card.SetTopmost(State.Topmost);
            SyncTray();
            ApplyAppearance();
            if (startNewProvider) _ = Controller.RefreshAsync();
        }

        async Task DiscoverOnStartAsync()
        {
            try
            {
                var results = await Controller.DiscoverAsync(State);
                if (results.Count > 0) Avalonia.Threading.Dispatcher.UIThread.Post(ApplySettings);
            }
            catch (Exception ex) { Controller.Log.Write("Поиск CLI: " + ex.GetType().Name); }
        }

        void OpenSettings(bool subscriptions)
        {
            DismissPreview(true);
            if (settings != null)
            {
                settings.SelectTab(subscriptions);
                if (settings.ShowActivated) settings.Activate();
                return;
            }
            settings = new SettingsWindow(State, Controller.DefaultServices, Controller.Last, ApplySettings,
                subscriptions, Program.Options.RefreshSeconds, () => Controller.Publisher.Sink.LastError,
                Program.Options.FixtureUsage == null ? Controller : null, id => LoginAsync(id, settings?.CommandOverride(id)));
            settings.Closed += (_, __) => settings = null;
            if (settings.ShowActivated && Card.IsVisible) _ = settings.ShowDialog(Card);
            else settings.Show();
        }

        TrayIcon BuildTray()
        {
            var menu = CreateTrayMenu();
            var tray = new TrayIcon
            {
                Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://LimitsXplat/Assets/LimitsWidget.ico"))),
                ToolTipText = "Лимиты нейросетей",
                Menu = menu,
                IsVisible = true
            };
            tray.Clicked += (_, __) => ToggleCard();   // Windows/Linux: щелчок по значку; на macOS открывается меню
            TrayIcon.SetIcons(this, new TrayIcons { tray });
            return tray;
        }

        public void ToggleCard()
        {
            DismissPreview(true);
            if (CardShown) { HideCard(); return; }
            ShowCard();
        }

        bool CardShown => Card.IsVisible && Card.WindowState != WindowState.Minimized &&
            (!OperatingSystem.IsWindows() || Card.Topmost || Card.IsActive || Environment.TickCount64 - deactivatedAt < 400);

        internal void ShowCard()
        {
            DismissPreview(true);
            if (Card.WindowState == WindowState.Minimized) Card.WindowState = WindowState.Normal;
            if (!Card.IsVisible) Card.ShowPlaced();
            else Card.Place();
            if (OperatingSystem.IsWindows() && !Card.Topmost)
            {
                // Raise above ordinary windows even when Windows declines foreground activation.
                Card.Topmost = true;
                Card.Topmost = false;
            }
            if (Program.Options.SelfTestDir == null) Card.Activate();
            State.Hidden = false;
            State.Save();
            SyncTray();
        }

        void HideCard()
        {
            Card.Hide();
            State.Hidden = true;
            State.Save();
            SyncTray();
        }
    }
}
