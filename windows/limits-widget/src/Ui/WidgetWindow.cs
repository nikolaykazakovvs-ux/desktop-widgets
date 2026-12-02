using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using DesktopWidgets.Limits.Menu;

namespace LimitsWidget
{
    // Карточка — обычное окно: не прячется само, сворачивается в трей кнопкой, Esc, значком или горячей клавишей.
    // Скрепка закрепляет её поверх всех окон; значок в трее, горячая клавиша и повторный запуск exe показывают её.
    sealed partial class WidgetWindow : Window
    {
        readonly CliOptions opts;
        readonly Config cfg;
        readonly State state;
        readonly Collector collector;
        readonly TelemetryPublisher telemetry;
        readonly DispatcherTimer timer = new DispatcherTimer();
        readonly DispatcherTimer networkRetry = new DispatcherTimer();   // одноразовый быстрый повтор после появления сети
        readonly string exePath;
        readonly TrayIcon tray;
        readonly Hotkey hotkey;
        List<ServiceSnapshot> snaps = new List<ServiceSnapshot>();
        List<ServiceSnapshot> configuredProviders;
        ProviderTabs previousTabs;
        DateTime? updatedAt, lastStart;
        DateTime deactivatedAt;
        bool busy, refreshAfterSettings;
        IntPtr hwnd, previousForeground;
        Theme theme;
        readonly CardDrag cardDrag;

        public WidgetWindow(CliOptions opts)
        {
            this.opts = opts;
            exePath = Assembly.GetExecutingAssembly().Location;
            cfg = Config.Load(opts.ConfigPath ?? Path.Combine(Program.BaseDir, "config.json"));
            if (opts.TelemetryFixture && (string.IsNullOrEmpty(opts.ConfigPath) || string.IsNullOrEmpty(opts.StatePath)))
                throw new ArgumentException("telemetry_fixture_requires_isolated_config_and_state");
            state = State.Load(opts.StatePath ?? Path.Combine(Program.BaseDir, "state.json"));
            // Headless paths do not construct WidgetWindow. Fixture publication needs both explicit mode and isolated directory.
            if (opts.TelemetryFixture && (string.IsNullOrEmpty(opts.FixturesDir) || string.IsNullOrEmpty(opts.TelemetryDir)))
                throw new ArgumentException("telemetry_fixture_requires_fixtures_and_directory");
            if (!string.IsNullOrEmpty(opts.FixturesDir) && !opts.TelemetryFixture)
                throw new ArgumentException("fixture_publication_requires_explicit_mode");
            try { telemetry = new TelemetryPublisher(opts.TelemetryDir, opts.TelemetryFixture, cfg.RefreshSeconds); }
            catch (Exception ex) { Log.Write("telemetry publisher: " + ex.GetType().Name); }
            collector = new Collector(cfg, state, opts.FixturesDir, telemetry, null, null);
            configuredProviders = PendingProviders(cfg);
            cardDrag = new CardDrag(OnCardsReordered);

            Title = "Лимиты нейросетей";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            SizeToContent = SizeToContent.WidthAndHeight;
            Topmost = state.Topmost;
            UseLayoutRounding = true;
            FontFamily = CardView.UiFont;
            PlaceInitially();

            SourceInitialized += OnSourceInitialized;
            MouseLeftButtonDown += OnMouseDown;
            MouseRightButtonUp += (s, e) => { e.Handled = true; OpenMenu(null, false); };
            KeyDown += (s, e) =>
            {
                if (e.Key != Key.Escape) return;
                if (cardDrag.Active) { cardDrag.Cancel(); e.Handled = true; return; }   // Esc отменяет перетаскивание, а не сворачивает
                if (IsActive) HideToTray();
            };
            // после ухода фокуса возвращать его некуда: Windows сама активирует окно, где пользователь работал
            Deactivated += (s, e) => { deactivatedAt = DateTime.UtcNow; previousForeground = IntPtr.Zero; };
            Closing += (s, e) => SavePosition();
            // скрытая карточка не перестраивается; при показе — сразу свежая отрисовка
            IsVisibleChanged += (s, e) => { if (IsVisible) Render(); };
            Closed += (s, e) =>
            {
                timer.Stop();
                hoverTimer.Stop();
                if (previewWindow != null) previewWindow.Close();
                networkRetry.Stop();
                NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
                NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
                // свой скрытый сервер Kimi завершается вместе с виджетом (не при сворачивании в трей)
                KimiServerManager.Shared.Dispose();
                if (telemetry != null) telemetry.Dispose();
                SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
                SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
                if (hotkey != null) hotkey.Dispose();
                if (tray != null) tray.Dispose();
            };
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

            tray = new TrayIcon();
            tray.LeftClick += ToggleShown;
            tray.RightClick += () => { StopTrayPreview(true); OpenMenu(null, true); };
            tray.PointerMoved += OnTrayPointerMoved;
            hoverTimer.Tick += (s, e) => CheckTrayHover();
            hotkey = new Hotkey(cfg.Hotkey, ToggleShown);
            if (hotkey.Error != null)
            {
                Log.Write("hotkey: " + hotkey.Error);
                tray.Notify("Лимиты нейросетей", "Горячая клавиша не работает: " + hotkey.Error + ". Карточка поднимается щелчком по значку в трее.");
            }
            ListenForRequests();

            timer.Interval = TimeSpan.FromSeconds(30);
            timer.Tick += (s, e) => OnTick();
            networkRetry.Tick += (s, e) => { networkRetry.Stop(); RetryAfterNetwork(); };
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
            Render();
        }

        // Запуск из Program: окно создаётся, но показывается, только если карточка не была свёрнута в трей.
        public void Start()
        {
            new WindowInteropHelper(this).EnsureHandle();   // hwnd нужен и скрытому окну: иначе Close() не сработает
            Refresh();
            timer.Start();
            FirstRunSetup();
            if (!state.Hidden || opts.Show) Show();
            if (opts.Show) Raise();
        }

        // ---------- данные ----------

        void OnTick()
        {
            // после сбоя связи — повтор раз в минуту, а не через полный интервал обновления
            int due = RetryPolicy.DueSeconds(collector.LinkFailure, cfg.RefreshSeconds);
            if (!busy && (!lastStart.HasValue || (DateTime.Now - lastStart.Value).TotalSeconds >= due)) Refresh();
            else Render();   // обновить обратный отсчёт до сброса
        }

        // Сеть появилась или сменила адрес. События приходят из рабочего потока и пачками: переносим в UI и сводим в один повтор.
        void OnNetworkAvailabilityChanged(object sender, NetworkAvailabilityEventArgs e)
        {
            if (e.IsAvailable) NetworkMayBeBack();
        }

        void OnNetworkAddressChanged(object sender, EventArgs e)
        {
            NetworkMayBeBack();
        }

        void NetworkMayBeBack()
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    NetState.Reset();
                    // обновлять досрочно нужно только если прошлый опрос не дошёл до сети
                    if (!collector.LinkFailure) return;
                    networkRetry.Stop();
                    networkRetry.Interval = TimeSpan.FromSeconds(RetryPolicy.AfterNetworkSeconds);
                    networkRetry.Start();
                }));
            }
            catch (Exception ex) { Log.Write("network event: " + ex.GetType().Name); }
        }

        void RetryAfterNetwork()
        {
            if (busy)
            {
                // идёт опрос, начатый ещё без сети: повторить сразу после него
                networkRetry.Interval = TimeSpan.FromSeconds(RetryPolicy.AfterNetworkSeconds);
                networkRetry.Start();
                return;
            }
            Refresh();
        }

        void Refresh()
        {
            if (busy) return;
            busy = true;
            lastStart = DateTime.Now;
            Render();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                List<ServiceSnapshot> result = null;
                // каждый сервис попадает в карточку сразу по готовности; поздний результат старого опроса отбрасывается
                Action<ServiceSnapshot> early = snap => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (SnapshotBoard.Merge(snaps, snap, cfg.Order)) Render();
                }));
                try { result = collector.Collect(early); }
                catch (Exception ex) { Log.Write("collect: " + ex); }
                state.Save();
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    busy = false;
                    if (result != null)
                    {
                        foreach (var r in result) SnapshotBoard.Merge(snaps, r.Clone(), cfg.Order);
                        SnapshotBoard.Retain(snaps, new HashSet<string>(result.Select(r => r.Id)));
                        configuredProviders = PendingProviders(cfg);
                        updatedAt = DateTime.Now;
                    }
                    if (refreshAfterSettings)
                    {
                        refreshAfterSettings = false;
                        Refresh();
                    }
                    else Render();
                }));
            });
        }

        List<ServiceSnapshot> PendingProviders(Config config)
        {
            return config.Order.Select(id => id.ToLowerInvariant()).Distinct().Where(id => collector.Supports(id) && config.Svc(id).Enabled)
                .Select(id =>
                {
                    var svc = config.Svc(id);
                    var pending = new ServiceSnapshot { Id = id, Title = svc.Title ?? id, Status = SvcStatus.NoData, StatusText = "опрос…" };
                    PlanResolver.Apply(pending, svc);
                    return pending;
                }).ToList();
        }

        void Render()
        {
            // перестройка дерева посреди перетаскивания уничтожила бы карточку в руке;
            // по окончании CardDrag всегда вызывает OnCardsReordered, и тот перерисует
            if (cardDrag.Busy) return;
            theme = Theme.Resolve(opts.Theme ?? state.Theme);
            ApplyLoginOverlay();
            var shown = CardOrder.Apply(snaps, state.CardOrder);
            if (tray != null && shown.Count > 0) tray.Update(shown, DateTime.Now);
            if (IsVisible) { Content = BuildView(shown, false); renders++; }
            if (previewWindow != null && previewWindow.IsVisible) previewScroll.Content = BuildView(shown, true);
            UpdateActivityPopup();
        }

        FrameworkElement BuildView(IList<ServiceSnapshot> shown, bool preview)
        {
            var actions = new CardActions
            {
                Refresh = Refresh, Menu = a => OpenMenu(a, false), OpenUrl = OpenUrl, Run = RunAction,
                Minimize = preview ? (Action)(() => StopTrayPreview(true)) : HideToTray,
                CycleTheme = CycleTheme, ThemeMode = state.Theme,
                Layout = preview ? previewLayout : state.Layout, SelectedProvider = preview ? previewSelected : state.SelectedProvider
            };
            actions.ToggleLayout = preview ? (Action)(() =>
            {
                previewLayout = previewLayout == WidgetLayout.Tabs ? WidgetLayout.Feed : WidgetLayout.Tabs;
                Render();
            }) : ToggleLayout;
            actions.SelectProvider = id =>
            {
                if (preview) previewSelected = id;
                else { state.SelectedProvider = id; state.Save(); }
                if (id != "codex" && activityPopup != null && activityPopup.Owner == (preview ? previewWindow : this))
                    activityPopup.Close();
            };
            if (!preview)
            {
                actions.TogglePin = ToggleTopmost;
                actions.Pinned = state.Topmost;
                actions.BeginDrag = (id, card, e) => cardDrag.Attach((StackPanel)card.Parent, card, e);
                actions.MoveCard = MoveCard;
            }
            actions.ToggleActivity = () => OpenActivity(preview ? previewWindow : this);
            if (actions.Layout == WidgetLayout.Tabs)
            {
                var pending = configuredProviders.Select(p => snaps.FirstOrDefault(s => s.Id == p.Id) ?? p).ToList();
                shown = CardOrder.Apply(pending, state.CardOrder);
            }
            var view = CardView.Build(shown, theme ?? Theme.Resolve(state.Theme), DateTime.Now, updatedAt, busy, actions, state.Compact, state.Opacity);
            if (Math.Abs(state.Scale - 1) > 0.01) view.LayoutTransform = new ScaleTransform(state.Scale, state.Scale);
            if (actions.TabStrip != null) actions.TabStrip.Restore(preview ? previewTabs : previousTabs);
            if (preview) previewTabs = actions.TabStrip; else previousTabs = actions.TabStrip;
            return view;
        }

        void ToggleLayout()
        {
            state.Layout = state.Layout == WidgetLayout.Tabs ? WidgetLayout.Feed : WidgetLayout.Tabs;
            state.Save();
            Render();
        }

        int renders;
        ActivityPopup activityPopup;

        // Подробная статистика Codex — отдельное небольшое окно-владелец, главная карточка не растёт.
        void OpenActivity(Window owner)
        {
            var codex = snaps.Find(s => s.Id == "codex");
            if (codex == null || codex.Activity == null) return;
            if (activityPopup != null && activityPopup.Owner == owner) { activityPopup.Activate(); return; }
            if (activityPopup != null) activityPopup.Close();
            var t = theme ?? Theme.Resolve(state.Theme);
            activityPopup = new ActivityPopup(owner, t, state.Scale);
            activityPopup.Closed += (s, e) => activityPopup = null;
            activityPopup.Update(codex.Activity, t, DateTime.Now);
            activityPopup.ShowNear(owner);
        }

        // Обновление данных: открытое окно статистики получает свежий снимок (или закрывается, если статистики больше нет).
        void UpdateActivityPopup()
        {
            if (activityPopup == null) return;
            var codex = snaps.Find(s => s.Id == "codex");
            if (codex == null || codex.Activity == null) { activityPopup.Close(); return; }
            activityPopup.Update(codex.Activity, theme, DateTime.Now);
        }
        internal int RenderCount { get { return renders; } }

        // Перетаскивание закончилось: order — новый порядок id, null — без изменений (просто перерисовать).
        void OnCardsReordered(List<string> order)
        {
            if (order != null)
            {
                state.CardOrder = order;
                state.Save();
            }
            Render();
        }

        // Пункты «Переместить выше / ниже» в меню ручки: обмен с соседом в отображаемом порядке.
        void MoveCard(string id, int delta)
        {
            var ids = CardOrder.Apply(snaps, state.CardOrder).Select(s => s.Id).ToList();
            int i = ids.IndexOf(id), j = i + delta;
            if (i < 0 || j < 0 || j >= ids.Count) return;
            string tmp = ids[i];
            ids[i] = ids[j];
            ids[j] = tmp;
            state.CardOrder = ids;
            state.Save();
            Render();
        }

        // ---------- вход в сервисы из карточки (Claude Code) ----------
        // Кнопка «Войти» запускает вход CLI без окна (`claude auth login`): CLI сам открывает браузер
        // и ждёт подтверждения. Пользователю остаётся нажать «Разрешить» в браузере; терминал не нужен.

        enum LoginState { None, Waiting, Failed }

        // Состояние входа одного сервиса и подменённый им снимок карточки.
        sealed class LoginSlot
        {
            public LoginState State;
            public CliLogin Login;
            public bool Cancelled;
            public string Code;   // код подтверждения из вывода CLI (если он его печатает)
            public ServiceSnapshot Overlaid;
            public string SavedMessage, SavedActionId, SavedActionLabel;
        }

        static readonly string[] LoginServices = { "claude", "kimi" };
        const string LoginCancelSuffix = "-login-cancel", LoginWindowSuffix = "-login-window";
        readonly Dictionary<string, LoginSlot> logins = new Dictionary<string, LoginSlot>();

        LoginSlot Slot(string svc)
        {
            LoginSlot s;
            if (!logins.TryGetValue(svc, out s))
            {
                s = new LoginSlot();
                logins[svc] = s;
            }
            return s;
        }

        static string LoginArgs(string svc)
        {
            return svc == "claude" ? "auth login" : "login";
        }

        static string LoginName(string svc)
        {
            return svc == "kimi" ? "Kimi Code" : "Claude";
        }

        // `kimi login` — device-code: CLI печатает адрес и код, браузер открывает виджет. `claude auth login` открывает его сам.
        static bool OpensBrowserItself(string svc)
        {
            return svc == "claude";
        }

        string LoginExe(string svc)
        {
            return Cli.Resolve(cfg.Svc(svc).Command, svc);
        }

        // "<svc><suffix>" -> svc, если svc — сервис со входом из карточки
        static bool SplitLoginId(string id, string suffix, out string svc)
        {
            svc = null;
            if (id == null || !id.EndsWith(suffix, StringComparison.Ordinal)) return false;
            string name = id.Substring(0, id.Length - suffix.Length);
            if (Array.IndexOf(LoginServices, name) < 0) return false;
            svc = name;
            return true;
        }

        void RunAction(string id)
        {
            string svc;
            if (id == ClaudeProvider.LoginAction) StartLogin("claude");
            else if (id == KimiProvider.LoginAction) StartLogin("kimi");
            else if (SplitLoginId(id, LoginCancelSuffix, out svc)) CancelLogin(svc);
            else if (SplitLoginId(id, LoginWindowSuffix, out svc)) LoginInWindow(svc);
        }

        // Пока идёт вход (или он не удался), подменить пояснение и кнопку в карточке сервиса.
        void ApplyLoginOverlay()
        {
            foreach (var svc in LoginServices) ApplyLoginOverlay(svc);
        }

        void ApplyLoginOverlay(string svc)
        {
            var slot = Slot(svc);
            var snap = snaps.Find(s => s.Id == svc);
            if (slot.State == LoginState.None || snap == null)
            {
                // вход завершён или отменён: вернуть снимку его собственные пояснение и кнопку
                if (slot.Overlaid != null)
                {
                    slot.Overlaid.Message = slot.SavedMessage;
                    slot.Overlaid.ActionId = slot.SavedActionId;
                    slot.Overlaid.ActionLabel = slot.SavedActionLabel;
                    slot.Overlaid = null;
                }
                return;
            }
            if (slot.Overlaid != snap)
            {
                slot.Overlaid = snap;
                slot.SavedMessage = snap.Message;
                slot.SavedActionId = snap.ActionId;
                slot.SavedActionLabel = snap.ActionLabel;
            }
            if (slot.State == LoginState.Failed && string.IsNullOrEmpty(slot.SavedActionId))
            {
                slot.State = LoginState.None;   // свежий опрос показал, что вход уже есть
                slot.Overlaid = null;
                return;
            }
            snap.Attention = true;
            if (slot.State == LoginState.Waiting)
            {
                snap.Message = (slot.Code != null ? "Код подтверждения: " + slot.Code + ". " : "")
                    + "Открылся браузер — подтвердите вход в " + LoginName(svc) + ". Виджет обновится сам.";
                snap.ActionId = svc + LoginCancelSuffix;
                snap.ActionLabel = "Отмена";
            }
            else
            {
                snap.Message = "Вход не завершён. Можно повторить в отдельном окне — там же видна ссылка для входа.";
                snap.ActionId = svc + LoginWindowSuffix;
                snap.ActionLabel = "Войти через окно";
            }
        }

        void StartLogin(string svc)
        {
            var slot = Slot(svc);
            if (slot.State == LoginState.Waiting) return;
            string exe = LoginExe(svc);
            if (exe == null) return;
            slot.State = LoginState.Waiting;
            slot.Cancelled = false;
            slot.Code = null;
            var login = new CliLogin(exe, LoginArgs(svc));
            slot.Login = login;
            // колбэки приходят из фонового потока — в UI через Dispatcher
            login.CodeFound = code => Dispatcher.BeginInvoke(new Action(() =>
            {
                slot.Code = code;
                Render();
            }));
            if (!OpensBrowserItself(svc))
                login.UrlFound = url => Dispatcher.BeginInvoke(new Action(() => OpenUrl(url)));
            login.Done = ok => Dispatcher.BeginInvoke(new Action(() =>
            {
                slot.Login = null;
                slot.State = ok || slot.Cancelled ? LoginState.None : LoginState.Failed;
                if (ok || slot.Cancelled) RefreshNow();
                else Render();
            }));
            Render();
            login.Start();
        }

        void CancelLogin(string svc)
        {
            var slot = Slot(svc);
            slot.Cancelled = true;
            var login = slot.Login;
            if (login != null) login.Cancel();   // только сам CLI: браузер пользователя не трогаем
        }

        // Запасной путь: видимое окно с тем же входом (на случай, когда браузер просит вставить код).
        void LoginInWindow(string svc)
        {
            string exe = LoginExe(svc);
            if (exe == null) return;
            Slot(svc).State = LoginState.None;
            try
            {
                var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c \"\"" + exe + "\" " + LoginArgs(svc) + "\"");
                psi.UseShellExecute = true;
                var p = Process.Start(psi);
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { p.WaitForExit(10 * 60 * 1000); p.Dispose(); }
                    catch { }
                    Dispatcher.BeginInvoke(new Action(RefreshNow));
                });
            }
            catch (Exception ex)
            {
                Log.Write(svc + " login window: " + ex.Message);
            }
            Render();
        }

        // Обновить сразу; если опрос уже идёт — повторить после него.
        void RefreshNow()
        {
            if (!busy) { Refresh(); return; }
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            t.Tick += (s, e) => { if (busy) return; t.Stop(); Refresh(); };
            t.Start();
        }

        // ---------- трей, автозапуск, вызов поверх окон ----------

        // Один раз: включить автозапуск и вывести значок из скрытой области трея. Дальше решает пользователь (меню).
        void FirstRunSetup()
        {
            // Autostart is an explicit tray-menu choice in the public distribution.
        }

        // Повторный запуск exe (ярлык) показывает эту копию поверх окон; запуск с --exit просит её завершиться.
        void ListenForRequests()
        {
            var show = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ShowEventName);
            var exit = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ExitEventName);
            var listener = new Thread(() =>
            {
                var handles = new WaitHandle[] { show, exit };
                while (true)
                {
                    if (WaitHandle.WaitAny(handles) == 1)
                    {
                        Dispatcher.BeginInvoke(new Action(Close));
                        return;
                    }
                    Dispatcher.BeginInvoke(new Action(Raise));
                }
            });
            listener.IsBackground = true;
            listener.Name = "request-listener";
            listener.Start();
        }

        // Карточку видно, если окно показано и либо оно активно, либо закреплено поверх всех окон.
        // Щелчок по значку в трее (и правый щелчок тоже) сначала снимает фокус с карточки — учитываем эти 400 мс.
        bool IsShownNow()
        {
            bool wasActive = IsActive || (DateTime.UtcNow - deactivatedAt).TotalMilliseconds < 400;
            return IsVisible && (wasActive || state.Topmost);
        }

        void ToggleShown()
        {
            if (IsShownNow()) HideToTray();
            else Raise();
        }

        void Raise()
        {
            if (!OnScreen(Left, Top)) PlaceDefault();
            if (!IsVisible) Show();
            if (state.Hidden)
            {
                state.Hidden = false;
                state.Save();
            }
            IntPtr fg = Native.GetForegroundWindow();
            if (fg != hwnd && !Native.IsTaskbar(fg)) previousForeground = fg;
            if (!state.Topmost)
            {
                // поднять на верх обычных окон, не закрепляя
                Topmost = true;
                Topmost = false;
            }
            Activate();
            if (hwnd != IntPtr.Zero) Native.ForceForeground(hwnd);
        }

        // Свернуть в трей: вернуть фокус окну, которое было активно до показа карточки, и скрыть окно.
        void HideToTray()
        {
            if (IsActive && previousForeground != IntPtr.Zero && Native.IsWindow(previousForeground) && Native.IsWindowVisible(previousForeground))
                Native.SetForegroundWindow(previousForeground);
            previousForeground = IntPtr.Zero;
            SavePosition();
            if (activityPopup != null && activityPopup.Owner == this) activityPopup.Close();
            Hide();
            state.Hidden = true;
            state.Save();
        }

        // ---------- окно ----------

        void PlaceInitially()
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            if (state.Left.HasValue && state.Top.HasValue && OnScreen(state.Left.Value, state.Top.Value))
            {
                Left = state.Left.Value;
                Top = state.Top.Value;
            }
            else PlaceDefault();
        }

        void PlaceDefault()
        {
            var wa = SystemParameters.WorkArea;
            Left = wa.Right - (CardView.CardWidth + 28) * state.Scale - 8;
            Top = wa.Top + 8;
        }

        static bool OnScreen(double x, double y)
        {
            double l = SystemParameters.VirtualScreenLeft, t = SystemParameters.VirtualScreenTop;
            return x + 80 > l && x + 80 < l + SystemParameters.VirtualScreenWidth
                && y + 30 > t && y + 30 < t + SystemParameters.VirtualScreenHeight;
        }

        void SavePosition()
        {
            state.Left = Left;
            state.Top = Top;
            state.Save();
        }

        void OnSourceInitialized(object sender, EventArgs e)
        {
            hwnd = new WindowInteropHelper(this).Handle;
            Native.AddExStyle(hwnd, Native.WS_EX_TOOLWINDOW);   // не показывать в Alt+Tab
        }

        void OnMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left || state.Locked) return;
            try { DragMove(); }
            catch (InvalidOperationException) { return; }
            SavePosition();
        }

        void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (tray != null) tray.Invalidate();
                Render();
            }));
        }

        void OnDisplaySettingsChanged(object sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (tray != null) tray.Invalidate();
                if (!OnScreen(Left, Top)) PlaceDefault();
                Render();
            }));
        }

        // ---------- меню: правый щелчок по карточке или значку, кнопка ⋯ ----------

        void OpenMenu(FrameworkElement anchor, bool fromTray)
        {
            var t = theme ?? Theme.Resolve(state.Theme);
            var m = new ContextMenu();
            m.Style = MenuStyles.Menu(t);
            m.FontFamily = CardView.UiFont;
            m.FontSize = 12.5;
            var item = MenuStyles.Item(t);
            var sep = MenuStyles.Separator(t);

            bool shownAtOpen = IsShownNow();
            m.Resources["LW.Hover"] = t.Hover;   // подсветка кнопок − / +
            menuTheme = t;
            var pages = CardOrder.Apply(snaps, state.CardOrder)
                .Where(s => !string.IsNullOrEmpty(s.Url))
                .Select(s => new KeyValuePair<string, string>((s.Title ?? s.Id) + " — страница лимитов", s.Url));
            AddMenuItems(m, WidgetMenu.Build(fromTray, shownAtOpen, true, pages: pages), item, sep, shownAtOpen);
            var owner = anchor == null ? null : Window.GetWindow(anchor);
            if (owner != null && owner.IsVisible)
            {
                // Render заменяет кнопку, пока открыто меню. Привязка к её координатам на постоянном окне переживает обновление.
                m.PlacementTarget = owner;
                m.PlacementRectangle = anchor.TransformToAncestor(owner).TransformBounds(new Rect(anchor.RenderSize));
                m.Placement = PlacementMode.Bottom;
            }
            else
            {
                if (IsVisible) m.PlacementTarget = this;   // скрытое окно не может быть опорой меню
                else m.PlacementTarget = null;
                m.Placement = PlacementMode.MousePoint;
                if (fromTray)
                    // меню из трея должно стать активным окном, иначе не закроется по щелчку мимо
                    m.Opened += (s, e) =>
                    {
                        var src = PresentationSource.FromVisual(m) as HwndSource;
                        if (src != null) Native.SetForegroundWindow(src.Handle);
                    };
            }
            previewMenuOpen = true;
            m.Closed += (s, e) => previewMenuOpen = false;
            m.IsOpen = true;
        }

        void AddMenuItems(ItemsControl parent, WidgetMenuEntry[] entries, Style itemStyle, Style separatorStyle, bool shownAtOpen)
        {
            foreach (var entry in entries)
            {
                if (entry.Command == WidgetCommand.Separator)
                {
                    parent.Items.Add(new Separator { Style = separatorStyle });
                    continue;
                }
                if (entry.Stepper)
                {
                    parent.Items.Add(StepperItem(entry, itemStyle));
                    continue;
                }
                var mi = new MenuItem { Style = itemStyle, Tag = entry };
                UpdateMenuItem(mi, entry);
                if (entry.Children.Length > 0)
                    AddMenuItems(mi, entry.Children, itemStyle, separatorStyle, shownAtOpen);
                else
                {
                    var command = entry.Command;
                    string argument = entry.Argument;
                    mi.Click += (sender, e) =>
                    {
                        e.Handled = true;
                        if (command == WidgetCommand.OpenPage) { OpenUrl(argument); return; }
                        ExecuteMenuCommand(command, shownAtOpen);
                    };
                }
                parent.Items.Add(mi);
            }
        }

        Theme menuTheme;

        // Строка меню «Название   [−] 80 % [+]» как в 1.1: шаг 5 %, меню при этом не закрывается.
        MenuItem StepperItem(WidgetMenuEntry entry, Style style)
        {
            var t = menuTheme ?? theme ?? Theme.Resolve(state.Theme);
            bool opacity = entry.Command == WidgetCommand.Opacity;
            Func<string> value = () => Pct(opacity ? state.Opacity : state.Scale);
            var g = new Grid { MinWidth = 250 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var label = new TextBlock { Text = entry.Label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            Grid.SetColumn(label, 1);
            g.Children.Add(label);

            var shown = new TextBlock { Text = value(), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            System.Windows.Documents.Typography.SetNumeralAlignment(shown, FontNumeralAlignment.Tabular);
            Grid.SetColumn(shown, 3);
            g.Children.Add(shown);

            var minus = CardView.IconButton("\uE738", "Меньше", t, 24, 11);
            minus.Click += (s, e) => { ExecuteMenuCommand(entry.Children[0].Command, false); shown.Text = value(); };
            Grid.SetColumn(minus, 2);
            g.Children.Add(minus);

            var plus = CardView.IconButton("\uE710", "Больше", t, 24, 11);
            plus.Click += (s, e) => { ExecuteMenuCommand(entry.Children[1].Command, false); shown.Text = value(); };
            Grid.SetColumn(plus, 4);
            g.Children.Add(plus);

            return new MenuItem { Header = g, Style = style, StaysOpenOnClick = true, Tag = entry };
        }

        void UpdateMenuItem(MenuItem item, WidgetMenuEntry entry)
        {
            string label = entry.Label;
            bool? check = null;
            bool enabled = true;
            switch (entry.Command)
            {
                case WidgetCommand.ShowHide:
                    if (hotkey != null && hotkey.Error == null) item.InputGestureText = hotkey.Text ?? "";
                    break;
                case WidgetCommand.Refresh: enabled = !busy; break;
                case WidgetCommand.AlwaysOnTop: check = state.Topmost; break;
                case WidgetCommand.LockPosition: check = state.Locked; break;
                case WidgetCommand.Compact: check = state.Compact; break;
                case WidgetCommand.Theme: label = "Тема: " + WidgetMenu.ThemeName(state.Theme); break;
                case WidgetCommand.ResetOrder: enabled = state.CardOrder.Count > 0; break;
                case WidgetCommand.LaunchAtLogin: check = Autostart.IsEnabled(); break;
            }
            item.Header = label;
            item.IsEnabled = enabled;
            item.IsCheckable = check.HasValue;
            item.IsChecked = check.GetValueOrDefault();
        }

        void ExecuteMenuCommand(WidgetCommand command, bool shownAtOpen)
        {
            switch (command)
            {
                case WidgetCommand.ShowHide: if (shownAtOpen) HideToTray(); else Raise(); return;
                case WidgetCommand.Refresh: Refresh(); return;
                case WidgetCommand.AlwaysOnTop: ToggleTopmost(); return;
                case WidgetCommand.LockPosition: state.Locked = !state.Locked; break;
                case WidgetCommand.Compact: state.Compact = !state.Compact; break;
                case WidgetCommand.Theme: CycleTheme(); return;
                case WidgetCommand.OpacityLess: state.Opacity = Clamp(state.Opacity - .05, State.OpacityMin, 1); break;
                case WidgetCommand.OpacityMore: state.Opacity = Clamp(state.Opacity + .05, State.OpacityMin, 1); break;
                case WidgetCommand.ScaleLess: state.Scale = Clamp(state.Scale - .05, State.ScaleMin, State.ScaleMax); break;
                case WidgetCommand.ScaleMore: state.Scale = Clamp(state.Scale + .05, State.ScaleMin, State.ScaleMax); break;
                case WidgetCommand.ResetOrder: state.CardOrder = new List<string>(); break;
                case WidgetCommand.Subscriptions: OpenSubscriptions(); return;
                case WidgetCommand.Settings: OpenSettings(); return;
                case WidgetCommand.OpenConfig: OpenConfig(); return;
                case WidgetCommand.OpenFolder: Shell(Program.BaseDir); return;
                case WidgetCommand.LaunchAtLogin: ToggleAutostart(); return;
                case WidgetCommand.Quit: Close(); return;
                default: throw new ArgumentOutOfRangeException("command");
            }
            state.Save();
            Render();
        }

        static double Clamp(double v, double min, double max)
        {
            v = Math.Round(v * 20) / 20;   // шаг 5 %, без накопления ошибки округления
            return Math.Max(min, Math.Min(max, v));
        }

        static string Pct(double v)
        {
            return Math.Round(v * 100) + Fmt.Nbsp + "%";
        }

        void ToggleTopmost()
        {
            state.Topmost = !state.Topmost;
            state.Save();
            Topmost = state.Topmost;
            Render();
        }

        void CycleTheme()
        {
            state.Theme = state.Theme == "auto" ? "light" : state.Theme == "light" ? "dark" : "auto";
            state.Save();
            Render();
        }

        void ToggleAutostart()
        {
            try
            {
                if (Autostart.IsEnabled()) Autostart.Disable();
                else Autostart.Enable(exePath);
            }
            catch (Exception ex)
            {
                Log.Write("autostart: " + ex.Message);
                MessageBox.Show("Не удалось изменить автозапуск: " + ex.Message, "Лимиты нейросетей");
            }
        }

        void OpenSettings()
        {
            var dlg = new WidgetSettingsDialog(Config.Load(cfg.FilePath), state, theme ?? Theme.Resolve(state.Theme));
            if (previewWindow != null && previewWindow.IsVisible && (previewWindow.IsActive || !IsVisible)) dlg.Owner = previewWindow;
            else if (IsVisible) dlg.Owner = this;
            if (dlg.ShowDialog() != true) return;
            if (dlg.IntervalChanged) RefreshConfiguration();
            else Render();
        }

        // Сборщик перечитает настройки перед новым опросом. Уже запущенный опрос работает со своей конфигурацией.
        void RefreshConfiguration()
        {
            if (busy) refreshAfterSettings = true;
            else Refresh();
        }

        void OpenSubscriptions()
        {
            var dlg = new SubscriptionsDialog(Config.Load(cfg.FilePath), snaps, theme ?? Theme.Resolve(state.Theme), OpenUrl);
            if (previewWindow != null && previewWindow.IsVisible && (previewWindow.IsActive || !IsVisible)) dlg.Owner = previewWindow;
            else if (IsVisible) dlg.Owner = this;
            if (dlg.ShowDialog() != true) return;
            var fresh = Config.Load(cfg.FilePath);
            foreach (var s in snaps) PlanResolver.Apply(s, fresh.Svc(s.Id));
            Render();
            RefreshConfiguration();
        }

        void OpenConfig()
        {
            string path = cfg.FilePath;
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
            catch { Shell("notepad.exe", "\"" + path + "\""); }
        }

        void OpenUrl(string url)
        {
            if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                Shell(url);
        }

        static void Shell(string target, string args = null)
        {
            try { Process.Start(new ProcessStartInfo(target, args ?? "") { UseShellExecute = true }); }
            catch (Exception ex) { Log.Write("open: " + ex.Message); }
        }
    }

    static class Native
    {
        public const int GWL_EXSTYLE = -20;
        public const int WS_EX_TOOLWINDOW = 0x00000080;
        public const int WM_HOTKEY = 0x0312;
        public const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_WIN = 8, MOD_NOREPEAT = 0x4000;
        public const int ERROR_HOTKEY_ALREADY_REGISTERED = 1409;
        public const int ASFW_ANY = -1;

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr value);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        static extern int GetWindowLong32(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
        static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int value);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")]
        public static extern bool AllowSetForegroundWindow(int processId);
        [DllImport("user32.dll")]
        public static extern bool DestroyIcon(IntPtr hIcon);
        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder name, int max);
        // панель задач и панель скрытых значков получают фокус от щелчка по значку в трее: возвращать фокус им незачем
        public static bool IsTaskbar(IntPtr h)
        {
            var sb = new System.Text.StringBuilder(64);
            GetClassName(h, sb, sb.Capacity);
            string c = sb.ToString();
            return c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd" || c == "NotifyIconOverflowWindow" || c == "TopLevelWindowForOverflowXamlIsland";
        }
        [DllImport("user32.dll")]
        public static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr processId);
        [DllImport("kernel32.dll")]
        static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")]
        static extern bool AttachThreadInput(uint attach, uint attachTo, bool on);
        [DllImport("user32.dll")]
        static extern bool BringWindowToTop(IntPtr hWnd);

        public static void AddExStyle(IntPtr h, int add)
        {
            if (IntPtr.Size == 8)
                SetWindowLongPtr64(h, GWL_EXSTYLE, new IntPtr(GetWindowLongPtr64(h, GWL_EXSTYLE).ToInt64() | (uint)add));
            else
                SetWindowLong32(h, GWL_EXSTYLE, GetWindowLong32(h, GWL_EXSTYLE) | add);
        }

        // Сделать окно активным. Если Windows отказала (пользователь как раз работал в другом окне),
        // на миг подключиться к очереди ввода активного окна — так система разрешает смену фокуса.
        public static void ForceForeground(IntPtr h)
        {
            if (GetForegroundWindow() == h || SetForegroundWindow(h) && GetForegroundWindow() == h) return;
            uint other = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero), me = GetCurrentThreadId();
            if (other == 0 || other == me || !AttachThreadInput(me, other, true)) return;
            try
            {
                BringWindowToTop(h);
                SetForegroundWindow(h);
            }
            finally
            {
                AttachThreadInput(me, other, false);
            }
        }
    }
}

