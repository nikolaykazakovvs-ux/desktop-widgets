using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DesktopWidgets.Limits.Core;
using DesktopWidgets.Limits.Menu;
using CoreRect = DesktopWidgets.Limits.Core.Rect;
using Rect = Avalonia.Rect;

namespace DesktopWidgets.Limits.App
{
    public sealed partial class CardWindow : Window
    {
        public const int CardWidth = 348;
        public event Action<string> LinkError;
        public event Action<string> ActionRequested;
        public event Action SubscriptionsRequested;
        const int SideInset = 14;
        static readonly string[] DefaultOrder = { "codex", "antigravity", "claude", "kimi" };
        static readonly Geometry ExternalLink = Geometry.Parse("M 8,2 L 13,2 13,7 M 13,2 L 7,8 M 6,3 L 3,3 3,12 12,12 12,9");
        static readonly Dictionary<string, Geometry> BrandMarks = new(StringComparer.Ordinal);

        readonly StateStore state;
        readonly ScrollViewer scroll;
        readonly ProviderTabs tabs;
        public bool IsTrayPreview { get; }
        bool trackPosition;
        bool gripMenuOpen;
        internal bool HasOpenInteraction => gripMenuOpen || drag != null || OwnedWindows.Any(w => w.IsVisible);
        string shownLayout, shownProvider;
        Vector feedOffset;
        readonly LayoutTransformControl scaled;
        readonly StackPanel cards = new StackPanel();
        readonly Dictionary<string, ProviderCard> sections = new Dictionary<string, ProviderCard>(StringComparer.Ordinal);
        readonly Dictionary<string, ServiceSnapshot> snapshots = new Dictionary<string, ServiceSnapshot>(StringComparer.Ordinal);
        readonly DispatcherTimer captions = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        readonly DispatcherTimer dragScroll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(35) };
        Palette palette = new Palette(false);
        Drag drag;

        public CardWindow(StateStore state, IReadOnlyList<ServiceConfig> providers, Control header = null, bool trayPreview = false)
        {
            this.state = state;
            IsTrayPreview = trayPreview;
            ShowActivated = !OperatingSystem.IsWindows() && !trayPreview;
            Title = "Лимиты нейросетей";
            SizeToContent = SizeToContent.Height;
            CanResize = false;
            ShowInTaskbar = false;
            WindowDecorations = WindowDecorations.None;
            Background = Brushes.Transparent;
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
            Topmost = state.Topmost;
            WindowStartupLocation = WindowStartupLocation.Manual;

            var page = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*"), Margin = new Thickness(0, 10, 0, 0) };
            if (header != null)
            {
                header.Margin = new Thickness(SideInset, 0, SideInset, 4);
                page.Children.Add(header);
                header.PointerPressed += MoveWindow;
            }
            tabs = new ProviderTabs(ProviderBadge) { Margin = new Thickness(SideInset, 0, SideInset, 4) };
            tabs.Chosen += id =>
            {
                if (!sections.ContainsKey(id) || state.Layout != WidgetLayout.Tabs || state.SelectedProvider == id) return;
                state.SelectProvider(id);
                ApplyLayout();
            };
            Grid.SetRow(tabs, 1);
            page.Children.Add(tabs);
            scroll = new ScrollViewer
            {
                Content = cards, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            cards.Margin = new Thickness(SideInset, 4, SideInset, 16);
            Grid.SetRow(scroll, 2);
            page.Children.Add(scroll);
            scaled = new LayoutTransformControl { Child = page };
            Content = scaled;

            captions.Tick += (_, _) => { if (IsVisible) RefreshCards(); };
            dragScroll.Tick += (_, _) => ScrollDuringDrag();
            Opened += (_, _) => captions.Start();
            Closed += (_, _) => { captions.Stop(); EndDrag(false); activityWindow?.Close(); };
            PropertyChanged += (_, e) =>
            {
                if (e.Property == IsVisibleProperty && !IsVisible) activityWindow?.Close();
            };
            KeyDown += (_, e) =>
            {
                if (e.Key != Key.Escape || drag == null) return;
                EndDrag(false);
                e.Handled = true;
            };
            PositionChanged += (_, e) =>
            {
                if (!trackPosition || !IsVisible) return;
                if (state.Left != e.Point.X || state.Top != e.Point.Y)
                    state.SavePosition(e.Point.X, e.Point.Y);
                if (Screens.ScreenFromWindow(this) is { } screen)
                    MaxHeight = Placement.CardHeightLimit(screen.WorkingArea.Height, MonitorScale(screen));
            };
            if (OperatingSystem.IsWindows()) WindowsWindowRegion.Attach(this);
            SetProviders(providers);
            ApplyAppearance(false);
        }

        public (List<CoreRect> Areas, int Primary) WorkAreas()
        {
            var screens = Screens.All;
            var areas = screens.Select(s => new CoreRect(s.WorkingArea.X, s.WorkingArea.Y, s.WorkingArea.Width, s.WorkingArea.Height)).ToList();
            int primary = Math.Max(0, screens.ToList().FindIndex(s => s.IsPrimary));
            return (areas, primary);
        }

        // Position/Screens use physical pixels on Windows and desktop points on macOS.
        public CoreRect PixelBounds()
        {
            double scale = DesktopScaling;
            return new CoreRect(Position.X, Position.Y, (int)Math.Ceiling(Bounds.Width * scale), (int)Math.Ceiling(Math.Max(Bounds.Height, 120) * scale));
        }

        public void ShowPlaced()
        {
            trackPosition = false;
            Place();
            Show();
            Place();
            trackPosition = true;
            if (state.Left != Position.X || state.Top != Position.Y) state.SavePosition(Position.X, Position.Y);
        }

        double MonitorScale(Avalonia.Platform.Screen screen) => OperatingSystem.IsWindows() ? screen.Scaling : DesktopScaling;

        public CoreRect Place()
        {
            if (IsTrayPreview) return PixelBounds();
            var (areas, primary) = WorkAreas();
            if (areas.Count == 0) return PixelBounds();
            CoreRect? probe = null;
            if (state.Left.HasValue && state.Top.HasValue)
            {
                probe = new CoreRect(state.Left.Value, state.Top.Value,
                    Math.Max(1, (int)(Width * DesktopScaling)), Math.Max(1, (int)(Bounds.Height * DesktopScaling)));
            }
            var scales = Screens.All.Select(MonitorScale).ToArray();
            var (monitor, height) = Placement.CardMonitor(probe, areas, primary, scales);
            MaxHeight = height;
            double scale = scales[monitor];
            Measure(new Size(Width, MaxHeight));
            var size = new CoreRect(0, 0, (int)Math.Ceiling(Width * scale), (int)Math.Ceiling(DesiredSize.Height * scale));
            CoreRect target = state.Left.HasValue && state.Top.HasValue
                ? Placement.Fit(new CoreRect(state.Left.Value, state.Top.Value, size.W, size.H), new[] { areas[monitor] }, 0)
                : Placement.Default(size.W, size.H, areas, primary);
            Position = new PixelPoint(target.X, target.Y);
            return target;
        }

        public void SetTopmost(bool on)
        {
            Topmost = on;
            if (activityWindow != null) activityWindow.Topmost = on;
            state.Topmost = on;
            state.Save();
        }

        public void ApplyAppearance(bool dark)
        {
            EndDrag(false);
            palette = new Palette(dark);
            var scale = state.Scale;
            Width = (CardWidth + 2 * SideInset) * scale;
            scaled.LayoutTransform = new ScaleTransform(scale, scale);
            cards.Spacing = state.Compact ? 6 : 8;
            StyleSurface(tabs);
            RefreshCards();
        }

        public void SetProviders(IReadOnlyList<ServiceConfig> providers)
        {
            EndDrag(false);
            var enabled = providers.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            if (!enabled.Contains("codex")) activityWindow?.Close();
            foreach (string id in sections.Keys.Where(id => !enabled.Contains(id)).ToArray())
            {
                sections.Remove(id);
                snapshots.Remove(id);
            }
            foreach (var provider in providers)
            {
                if (sections.TryGetValue(provider.Id, out var card)) card.Config = provider;
                else sections.Add(provider.Id, CreateCard(provider));
            }

            var order = OrderedIds().Where(sections.ContainsKey).ToArray();
            for (int i = cards.Children.Count - 1; i >= 0; i--)
            {
                if (cards.Children[i] is ProviderCard card && enabled.Contains(card.Config.Id)) continue;
                cards.Children.RemoveAt(i);
            }
            for (int i = 0; i < order.Length; i++) PutCardAt(sections[order[i]], i);
            if (order.Length == 0)
            {
                var choose = new Button { Content = "Подключения…", HorizontalAlignment = HorizontalAlignment.Left };
                choose.Click += (_, _) => SubscriptionsRequested?.Invoke();
                var empty = new StackPanel { Spacing = 8, Margin = new Thickness(14, 12) };
                empty.Children.Add(Label("Виджет ищет установленные CLI с выполненным входом. Если сервис не подключился сам, откройте «Подключения».", 12, palette.Text, wrap: true));
                empty.Children.Add(choose);
                cards.Children.Add(new Border { Child = empty });
            }
            ApplyLayout();
        }

        public void ApplyLayout()
        {
            EndDrag(false);
            bool tabbed = state.Layout == WidgetLayout.Tabs;
            var providers = cards.Children.OfType<ProviderCard>().Select(c => (c.Config.Id, ProviderTitle(c.Config.Id, c.Config.Title))).ToArray();
            string selected = WidgetLayout.SelectProvider(state.SelectedProvider, providers.Select(p => p.Id));
            tabs.IsVisible = tabbed && providers.Length > 0;
            tabs.Update(providers, selected);
            foreach (var card in sections.Values) card.IsVisible = !tabbed || card.Config.Id == selected;
            if (shownLayout != state.Layout || (tabbed && shownProvider != selected))
            {
                if (shownLayout == WidgetLayout.Feed) feedOffset = scroll.Offset;
                scroll.Offset = tabbed ? default : feedOffset;
            }
            shownLayout = state.Layout;
            shownProvider = selected;
            if (tabbed && selected != "codex") activityWindow?.Close();
            RefreshCards();
        }

        public void Render(ServiceSnapshot snapshot)
        {
            if (!sections.TryGetValue(snapshot.Id, out var card)) return;
            snapshots[snapshot.Id] = snapshot;
            if (drag == null && card.IsVisible) RenderCard(card, snapshot, DateTime.Now);
            if (snapshot.Id == "codex") RefreshActivityWindow();
        }

        IEnumerable<string> OrderedIds() => state.CardOrder.Concat(DefaultOrder).Concat(sections.Keys).Distinct(StringComparer.Ordinal);

        void PutCardAt(ProviderCard card, int index)
        {
            int current = cards.Children.IndexOf(card);
            if (current == index) return;
            if (current >= 0) cards.Children.RemoveAt(current);
            cards.Children.Insert(index, card);
        }

        void RefreshCards()
        {
            if (drag != null) return;
            DateTime now = DateTime.Now;
            foreach (var card in sections.Values.Where(c => c.IsVisible))
                RenderCard(card, snapshots.GetValueOrDefault(card.Config.Id), now);
            RefreshActivityWindow();
            if (cards.Children.Count == 1 && cards.Children[0] is Border empty && empty is not ProviderCard)
            {
                StyleSurface(empty);
                if (empty.Child is StackPanel panel && panel.Children[0] is TextBlock text) text.Foreground = palette.Text;
            }
        }

        ProviderCard CreateCard(ServiceConfig provider)
        {
            var card = new ProviderCard(provider);
            if (IsTrayPreview) { card.Grip.IsVisible = false; return card; }
            var dots = new Canvas { Width = 7.2, Height = 11.8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
            for (int row = 0; row < 3; row++)
                for (int col = 0; col < 2; col++)
                {
                    var dot = new Ellipse { Width = 2.6, Height = 2.6 };
                    Canvas.SetLeft(dot, col * 4.6);
                    Canvas.SetTop(dot, row * 4.6);
                    dots.Children.Add(dot);
                }
            var grip = card.Grip;
            grip.Child = dots;
            AutomationProperties.SetName(grip, "Порядок карточек: " + ProviderTitle(provider.Id, provider.Title));
            const string gripHelp = "Перетащите карточку или нажмите, чтобы выбрать направление. Стрелки вверх и вниз меняют порядок.";
            ToolTip.SetTip(grip, gripHelp);
            AutomationProperties.SetHelpText(grip, gripHelp);
            card.PointerEntered += (_, _) => dots.Opacity = .65;
            card.PointerExited += (_, _) => dots.Opacity = grip.IsFocused ? 1 : .34;
            grip.PointerEntered += (_, _) => dots.Opacity = 1;
            grip.PointerExited += (_, _) => dots.Opacity = grip.IsFocused ? 1 : card.IsPointerOver ? .65 : .34;
            grip.GotFocus += (_, _) => dots.Opacity = 1;
            grip.LostFocus += (_, _) => dots.Opacity = card.IsPointerOver ? .65 : .34;
            dots.Opacity = .34;

            grip.PointerPressed += (_, e) => BeginCardDrag(card, e);
            grip.PointerMoved += (_, e) => MoveCardDrag(e);
            grip.PointerReleased += (_, e) =>
            {
                if (drag?.Pointer != e.Pointer) return;
                bool click = !drag.Moving && new Rect(grip.Bounds.Size).Contains(e.GetPosition(grip));
                EndDrag(true);
                if (click) grip.ContextMenu?.Open(grip);
                e.Handled = true;
            };
            grip.PointerCaptureLost += (_, _) => { if (drag?.Card == card) EndDrag(false); };
            grip.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) grip.ContextMenu?.Open(grip);
                else if (e.Key is Key.Up or Key.Down)
                    MoveCard(card, cards.Children.IndexOf(card) + (e.Key == Key.Up ? -1 : 1));
                else return;
                e.Handled = true;
            };

            var up = new MenuItem { Header = "Переместить выше" };
            var down = new MenuItem { Header = "Переместить ниже" };
            up.Click += (_, _) => MoveCard(card, cards.Children.IndexOf(card) - 1);
            down.Click += (_, _) => MoveCard(card, cards.Children.IndexOf(card) + 1);
            var quotaPage = new MenuItem { Header = "Открыть страницу лимитов" };
            quotaPage.Click += async (_, _) =>
            {
                if (StateStore.UserLink(card.Config.Url) is { } link)
                    await OpenLink(new Uri(link));
            };
            grip.ContextMenu = new ContextMenu { ItemsSource = new[] { up, down, quotaPage } };
            grip.ContextMenu.Closed += (_, _) => gripMenuOpen = false;
            grip.ContextMenu.Opened += (_, _) =>
            {
                gripMenuOpen = true;
                int index = cards.Children.IndexOf(card);
                quotaPage.IsVisible = StateStore.UserLink(card.Config.Url) != null;
                up.IsEnabled = index > 0;
                down.IsEnabled = index < cards.Children.Count - 1;
            };
            return card;
        }

        async Task OpenLink(Uri uri)
        {
            try { if (await Launcher.LaunchUriAsync(uri)) return; }
            catch (Exception) { }
            LinkError?.Invoke("Не удалось открыть страницу в браузере.");
        }

        void MoveWindow(object sender, PointerPressedEventArgs e)
        {
            if (IsTrayPreview || state.Locked || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            if (e.Source is Visual source && source.GetSelfAndVisualAncestors().Any(x => x is Button)) return;
            BeginMoveDrag(e);
        }

        void BeginCardDrag(ProviderCard card, PointerPressedEventArgs e)
        {
            if (!e.GetCurrentPoint(cards).Properties.IsLeftButtonPressed) return;
            var current = cards.Children.Cast<ProviderCard>().ToArray();
            drag = new Drag(card, current, e.Pointer, e.GetPosition(cards).Y, e.GetPosition(scroll).Y);
            e.Pointer.Capture(card.Grip);
            e.Handled = true;
        }

        void MoveCardDrag(PointerEventArgs e)
        {
            if (drag?.Pointer != e.Pointer || drag.Cards.Length < 2 || state.Layout == WidgetLayout.Tabs) return;
            drag.ViewY = e.GetPosition(scroll).Y;
            UpdateDrag(e.GetPosition(cards).Y);
            e.Handled = true;
        }

        void UpdateDrag(double pointerY)
        {
            var current = drag;
            double offset = pointerY - current.StartY;
            if (!current.Moving)
            {
                if (Math.Abs(offset) < 4) return;
                current.Moving = true;
                current.Card.ZIndex = 10;
                current.Card.BoxShadow = BoxShadows.Parse("0 4 16 0 #50000000");
                dragScroll.Start();
            }
            int from = current.From;
            double top = current.Bounds[from].Top;
            double min = current.Bounds[0].Top - top;
            double max = current.Bounds[^1].Bottom - current.Bounds[from].Bottom;
            offset = Math.Clamp(offset, min, max);
            current.Card.RenderTransform = new TranslateTransform(0, offset);
            double middle = current.Bounds[from].Center.Y + offset;
            int target = offset <= min ? 0 : offset >= max ? current.Cards.Length - 1
                : current.Bounds.Where((bounds, index) => index != from && bounds.Center.Y < middle).Count();
            current.Target = target;
            double occupied = current.Bounds[from].Height + cards.Spacing;
            for (int i = 0; i < current.Cards.Length; i++)
            {
                if (i == from) continue;
                double shift = i > from && i <= target ? -occupied : i < from && i >= target ? occupied : 0;
                current.Cards[i].RenderTransform = shift == 0 ? null : new TranslateTransform(0, shift);
            }
        }

        void ScrollDuringDrag()
        {
            if (drag is not { Moving: true } current) return;
            double step = current.ViewY < 24 ? -14 : current.ViewY > scroll.Bounds.Height - 24 ? 14 : 0;
            if (step == 0) return;
            double next = Math.Clamp(scroll.Offset.Y + step, 0, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
            if (Math.Abs(next - scroll.Offset.Y) < .01) return;
            scroll.Offset = new Vector(scroll.Offset.X, next);
            UpdateDrag(current.ViewY + next - cards.Margin.Top);
        }

        void EndDrag(bool commit)
        {
            var current = drag;
            if (current == null) return;
            drag = null;
            dragScroll.Stop();
            if (current.Pointer.Captured == current.Card.Grip) current.Pointer.Capture(null);
            foreach (var card in current.Cards) card.RenderTransform = null;
            current.Card.ZIndex = 0;
            if (commit && current.Moving) MoveCard(current.Card, current.Target);
            RefreshCards();
        }

        void MoveCard(ProviderCard card, int target)
        {
            if (drag != null || target < 0 || target >= cards.Children.Count || cards.Children[target] == card) return;
            var order = OrderedIds().ToArray();
            bool restoreFocus = card.Grip.IsFocused;
            PutCardAt(card, target);
            var visible = cards.Children.Cast<ProviderCard>().Select(c => c.Config.Id).ToArray();
            var visibleIds = visible.ToHashSet(StringComparer.Ordinal);
            int i = 0;
            state.SaveCardOrder(order.Select(id => visibleIds.Contains(id) ? visible[i++] : id).ToArray());
            if (state.Layout == WidgetLayout.Tabs) ApplyLayout();
            if (restoreFocus) card.Grip.Focus();
        }

        void RenderCard(ProviderCard card, ServiceSnapshot snapshot, DateTime now)
        {
            StyleSurface(card);
            var body = card.Body;
            string focusedAction = body.IsKeyboardFocusWithin && FocusManager?.GetFocusedElement() is Button button
                ? AutomationProperties.GetAutomationId(button) : null;
            body.Margin = new Thickness(0, state.Compact ? 8 : 10, 0, state.Compact ? 9 : 11);
            body.Children.Clear();
            if (card.Grip.Child is Canvas dots)
                foreach (var dot in dots.Children.OfType<Ellipse>()) dot.Fill = palette.Muted;
            string id = card.Config.Id;
            var service = snapshot ?? new ServiceSnapshot { Id = id, Title = card.Config.Title, Status = SvcStatus.NoData, StatusText = "опрос…" };
            body.Children.Add(ServiceHeader(service, now));
            foreach (var bar in service.Bars.Where(x => !x.ExpiresAt.HasValue || !Fmt.NotAfter(x.ExpiresAt.Value, now)))
                body.Children.Add(BarRow(card, bar, now));
            foreach (var extra in service.Extras.Where(x => !x.ExpiresAt.HasValue || !Fmt.NotAfter(x.ExpiresAt.Value, now)))
                body.Children.Add(ExtraRow(extra));
            if (snapshot != null && id == "codex") body.Children.Add(ActivityRow(snapshot.Activity, now));

            if (!state.Compact)
            {
                foreach (string note in service.Notes.Where(n => !string.IsNullOrWhiteSpace(n)))
                    body.Children.Add(Label(note, 11, palette.Text2, wrap: true, padding: new Thickness(0, 7, 0, 0)));
            }
            if (!string.IsNullOrEmpty(service.Message))
            {
                string message = service.Message.StartsWith("Лимит заблокирован (", StringComparison.Ordinal)
                    ? "Лимит заблокирован" : service.Message;
                var warning = Label(message, 11, service.Attention ? palette.Warn : palette.Muted, wrap: true);
                warning.Margin = new Thickness(0, 7, 0, 0);
                body.Children.Add(warning);
            }

            if (id is "claude" or "kimi" or "codex" && service.ActionId == id + "-login" && !string.IsNullOrWhiteSpace(service.ActionLabel))
            {
                var login = new Button
                {
                    Content = service.ActionLabel, Margin = new Thickness(0, 8, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(10, 4)
                };
                AutomationProperties.SetName(login, service.ActionLabel);
                AutomationProperties.SetAutomationId(login, "Limits.Login." + id);
                login.Click += (_, _) => ActionRequested?.Invoke(id);
                body.Children.Add(login);
            }

            if (focusedAction != null)
                body.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == focusedAction)?.Focus();
        }

        Control ServiceHeader(ServiceSnapshot snapshot, DateTime now)
        {
            string title = ProviderTitle(snapshot.Id, snapshot.Title);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            row.Children.Add(ProviderBadge(snapshot.Id));

            var identity = new InlineIdentity { Margin = new Thickness(9, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            var name = Label(title, 13, palette.Text, FontWeight.SemiBold, trim: true);
            ToolTip.SetTip(name, title);
            identity.Children.Add(name);
            if (!string.IsNullOrEmpty(snapshot.Plan))
            {
                var plan = Label(snapshot.Plan, 9.5, palette.ChipText, FontWeight.SemiBold, trim: true);
                plan.MaxWidth = 94;
                var chip = new Border
                {
                    CornerRadius = new CornerRadius(4), Background = palette.Chip,
                    Padding = new Thickness(5, 0, 5, 1), Margin = new Thickness(7, 0, 0, 0), Child = plan
                };
                string planHelp = snapshot.PlanSource == "manual" ? "Тариф указан в настройках"
                    : snapshot.AutoPlanIsLevel ? "Уровень аккаунта" : "Тариф получен от провайдера";
                ToolTip.SetTip(chip, snapshot.Plan + " · " + planHelp);
                AutomationProperties.SetHelpText(chip, planHelp);
                identity.Children.Add(chip);
            }
            string link = PlanResolver.SafeUrl(snapshot.ProfileUrl) ?? PlanResolver.SafeUrl(snapshot.Url);
            if (link != null)
            {
                var uri = new Uri(link);
                string description = "Открыть " + uri.Host + " · " + title;
                var path = new Path { Data = ExternalLink, Stroke = palette.Text2, StrokeThickness = 1.4, Width = 11, Height = 11, Stretch = Stretch.Uniform };
                var open = new Button
                {
                    Content = path, Padding = new Thickness(0), MinWidth = 0, MinHeight = 0,
                    Width = 22, Height = 22, BorderThickness = new Thickness(0), Background = Brushes.Transparent,
                    HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center
                };
                AutomationProperties.SetName(open, description);
                AutomationProperties.SetAutomationId(open, "Limits.Profile." + snapshot.Id);
                ToolTip.SetTip(open, description);
                open.Click += async (_, _) => await OpenLink(uri);
                identity.Children.Add(open);
            }
            Put(row, identity, 1);

            bool success = snapshot.Status is SvcStatus.Ok or SvcStatus.Fixture;
            string status = snapshot.Status == SvcStatus.Fixture ? "тест"
                : success && snapshot.DataTime.HasValue ? Fmt.Age(snapshot.DataTime.Value, now)
                : success && snapshot.ObservationTimeUnknown && snapshot.Bars.Any(b => b.Used.HasValue) ? "время неизвестно"
                : snapshot.StatusText ?? "нет данных";
            IBrush color = snapshot.Status switch
            {
                SvcStatus.Ok => palette.Ok, SvcStatus.Fixture => palette.Info, SvcStatus.Error => palette.Bad,
                SvcStatus.Stale or SvcStatus.NeedsPermission => palette.Warn, _ => palette.Muted
            };
            var statusLine = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Spacing = 5 };
            statusLine.Children.Add(Dot(color, 6));
            statusLine.Children.Add(Label(status, 10.5, palette.Muted));
            var details = new List<string>();
            if (snapshot.Status == SvcStatus.Fixture) details.Add("Тестовые данные");
            if (snapshot.DataTime.HasValue) details.Add("Наблюдение " + Fmt.Age(snapshot.DataTime.Value, now));
            else if (snapshot.ObservationTimeUnknown && snapshot.Bars.Any(b => b.Used.HasValue)) details.Add("Время наблюдения не подтверждено");
            if (snapshot.LastAttemptAt.HasValue) details.Add("Последний опрос " + Fmt.Age(snapshot.LastAttemptAt.Value, now));
            ToolTip.SetTip(statusLine, details.Count == 0 ? status : string.Join("\n", details));
            AutomationProperties.SetName(statusLine, "Состояние: " + status);
            Put(row, statusLine, 2);
            return row;
        }

        Control BarRow(ProviderCard card, LimitBar bar, DateTime now)
        {
            var row = new StackPanel { Margin = new Thickness(0, state.Compact ? 7 : 10, 0, 0) };
            var top = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto") };
            var chip = Label(bar.Chip ?? "—", 9.5, palette.ChipText, FontWeight.SemiBold);
            chip.HorizontalAlignment = HorizontalAlignment.Center;
            top.Children.Add(new Border
            {
                Background = palette.Chip, CornerRadius = new CornerRadius(4), MinWidth = 28,
                Padding = new Thickness(4, 0, 4, 1), Margin = new Thickness(0, 0, 7, 0),
                VerticalAlignment = VerticalAlignment.Center, Child = chip
            });
            var name = Label(bar.Label ?? "", 12, bar.Placeholder ? palette.Muted : palette.Text, trim: true);
            Put(top, name, 1);
            var used = bar.Placeholder || !bar.Used.HasValue || !double.IsFinite(bar.Used.Value) ? (double?)null : bar.Used;
            var useColor = used >= 85 ? palette.Bad : used >= 50 ? palette.Warn : palette.Ok;
            var pct = Label(bar.Value ?? (used.HasValue ? Fmt.Percent(used.Value) : "—"), 12.5,
                used >= 85 ? palette.Bad : used.HasValue ? palette.Text : palette.Muted, FontWeight.SemiBold);
            pct.Margin = new Thickness(8, 0, 0, 0);
            Put(top, pct, 2);
            row.Children.Add(top);

            var track = Track(6);
            var parts = bar.Parts?.Where(p => double.IsFinite(p.Percent) && p.Percent >= 0).ToArray();
            bool segmented = bar.DetailsKey == null && used > 0 && parts?.Any(part => part.Percent > 0) == true;
            if (segmented)
                AddSegments(track, parts.Select((p, i) => (p.Percent, PartColor(p.Key, i))).ToArray(), 100);
            else if (used > 0)
                AddSegments(track, new[] { (Math.Clamp(used.Value, 1.5, 100), useColor) }, 100);
            track.Margin = new Thickness(0, 6, 0, 0);
            row.Children.Add(track);

            string caption = ResetCaption(bar, now);
            if (!string.IsNullOrEmpty(caption))
            {
                if (!state.Compact || bar.DetailsKey == "duet" || (bar.DetailsKey == "week-products" && bar.Note != null))
                {
                    var detail = Label(caption, 10.5, palette.Muted, wrap: true);
                    detail.Margin = new Thickness(0, 4, 0, 0);
                    row.Children.Add(detail);
                }
            }
            var tips = new List<string>();
            if (!string.IsNullOrWhiteSpace(bar.Tip)) tips.Add(bar.Tip);
            if (!string.IsNullOrWhiteSpace(caption)) tips.Add(caption);
            if (segmented)
            {
                if (state.Compact) tips.Add(string.Join(" · ", parts.Select(PartLabel)));
                else row.Children.Add(PartsLegend(parts));
            }
            if (bar.DetailsKey is string key && parts is { Length: > 0 })
            {
                var details = PartsTree(parts);
                AutomationProperties.SetAutomationId(details, "Limits.DetailsTree." + card.Config.Id + "." + key);
                var disclosure = new ToggleButton
                {
                    IsChecked = card.ExpandedDetails.Contains(key),
                    Padding = new Thickness(0), Margin = new Thickness(5, 0, 0, 0),
                    MinWidth = 0, MinHeight = 0, Width = 22, Height = 18,
                    CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1),
                    VerticalAlignment = VerticalAlignment.Center, FocusAdorner = null,
                    Cursor = new Cursor(StandardCursorType.Hand)
                };
                StyleDisclosure(disclosure);
                void UpdateDisclosure()
                {
                    details.IsVisible = disclosure.IsChecked == true;
                    ToolTip.SetTip(disclosure, details.IsVisible ? "Свернуть разбивку" : "Показать разбивку");
                    AutomationProperties.SetName(disclosure,
                        (details.IsVisible ? "Свернуть: " : "Показать разбивку: ") + bar.Label);
                }
                AutomationProperties.SetAutomationId(disclosure, "Limits.Details." + card.Config.Id + "." + key);
                disclosure.IsCheckedChanged += (_, _) =>
                {
                    if (disclosure.IsChecked == true) card.ExpandedDetails.Add(key);
                    else card.ExpandedDetails.Remove(key);
                    UpdateDisclosure();
                };
                UpdateDisclosure();
                Put(top, disclosure, 3);
                row.Children.Add(details);
            }
            if (tips.Count > 0)
            {
                string tip = string.Join("\n", tips);
                ToolTip.SetTip(row, tip);
                AutomationProperties.SetHelpText(row, tip);
            }
            return row;
        }

        static string ResetCaption(LimitBar bar, DateTime now)
        {
            string reset = null;
            if (!bar.Placeholder && bar.ResetsAt.HasValue)
            {
                DateTime at = Fmt.Local(bar.ResetsAt.Value);
                reset = at.ToUniversalTime() <= DateTime.UnixEpoch ? "время сброса неизвестно"
                    : at <= now ? "сброс ожидался " + Fmt.When(at, now)
                    : "сброс " + Fmt.When(at, now) + " · через " + Fmt.Span(at - now);
            }
            return string.IsNullOrEmpty(bar.Note) ? reset
                : string.IsNullOrEmpty(reset) ? bar.Note : reset + " · " + bar.Note;
        }

        Control ExtraRow(ExtraItem extra)
        {
            IBrush accent = extra.Accent switch { "danger" => palette.Bad, "warn" => palette.Warn, "ok" => palette.Ok, "neutral" => palette.Muted, _ => palette.Info };
            if (extra.CompactRow)
            {
                var line = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                    Margin = new Thickness(0, state.Compact ? 5 : 7, 0, 0)
                };
                line.Children.Add(Label(extra.Label, 11, palette.Text2, wrap: true));
                var value = Label(extra.Value, 11, accent, FontWeight.SemiBold);
                value.Margin = new Thickness(8, 0, 0, 0);
                Put(line, value, 1);
                ToolTip.SetTip(line, string.Join("\n", new[] { extra.Detail, extra.Tip }.Where(x => !string.IsNullOrEmpty(x))));
                return line;
            }
            var tile = new Border
            {
                CornerRadius = new CornerRadius(8), Padding = new Thickness(10, state.Compact ? 6 : 8),
                Margin = new Thickness(0, state.Compact ? 7 : 10, 0, 0), Background = Tint(accent, 0x12),
                BorderBrush = Tint(accent, 0x38), BorderThickness = new Thickness(1)
            };
            var content = new StackPanel { Spacing = 4 };
            tile.Child = content;
            var head = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            if (extra.Label == "Бесплатный сброс лимита")
            {
                var icon = ActivityIcon(ResetIcon, accent, 14);
                icon.Margin = new Thickness(0, 0, 7, 0);
                head.Children.Add(icon);
            }
            Put(head, Label(extra.Label, 12, palette.Text, FontWeight.SemiBold, wrap: true), 1);
            if (extra.Value != null)
            {
                var value = Label(extra.Value, 12.5, extra.Accent is "danger" or "warn" ? accent : palette.Text, FontWeight.SemiBold);
                value.Margin = new Thickness(8, 0, 0, 0);
                Put(head, value, 2);
            }
            content.Children.Add(head);

            var parts = extra.Parts?.Where(p => double.IsFinite(p.Percent) && p.Percent > 0).ToArray();
            if (parts is { Length: > 0 })
            {
                var split = Track(6);
                var pieces = parts.Select((part, index) => (part.Percent, PartColor(part.Key, index))).ToArray();
                AddSegments(split, pieces, pieces.Sum(piece => piece.Percent));
                content.Children.Add(split);
                if (!state.Compact) content.Children.Add(PartsLegend(parts));
                else ToolTip.SetTip(tile, string.Join(" · ", parts.Select(PartLabel)));
            }
            else if (extra.Fill is > 0 && double.IsFinite(extra.Fill.Value))
            {
                var fill = Track(4);
                AddSegments(fill, new[] { (Math.Clamp(extra.Fill.Value * 100, 1.5, 100), accent) }, 100);
                content.Children.Add(fill);
            }

            if (!string.IsNullOrEmpty(extra.Detail))
            {
                if (!state.Compact) content.Children.Add(Label(extra.Detail, 10.5, palette.Text2, wrap: true));
                else if (parts is not { Length: > 0 }) ToolTip.SetTip(tile, extra.Detail);
            }
            return tile;
        }

        static string PartLabel(ExtraPart part) => (part.Name ?? part.Key) + " " + Fmt.Percent(part.Percent);

        void StyleDisclosure(ToggleButton button)
        {
            var colors = palette;
            button.Classes.Add("details-toggle");
            // The card owns the surface and glyphs so FluentTheme cannot paint its accent into the button.
            button.Template = new FuncControlTemplate<ToggleButton>((owner, names) =>
            {
                // Geometry belongs to the Avalonia thread that builds this template.
                Path Chevron(string name, string data) => new Path
                {
                    Name = name, Data = Geometry.Parse(data), Stroke = colors.Text2,
                    StrokeThickness = 1.6, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round
                }.RegisterInNameScope(names);

                var glyph = new Panel
                {
                    Name = "Glyph", Width = 12, Height = 8, IsHitTestVisible = false,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        Chevron("ChevronDown", "M 2,2 L 6,6 10,2"),
                        Chevron("ChevronUp", "M 2,6 L 6,2 10,6")
                    }
                }.RegisterInNameScope(names);
                return new Border
                {
                    Name = "Face", CornerRadius = owner.CornerRadius,
                    BorderThickness = owner.BorderThickness, Child = glyph
                }.RegisterInNameScope(names);
            });

            Selector Disclosure(Selector selector) => selector.OfType<ToggleButton>().Class("details-toggle");
            Selector Face(Selector selector) => selector.Template().OfType<Border>().Name("Face");
            void FaceState(Func<Selector, Selector> state, IBrush background, IBrush border, BoxShadows shadow)
            {
                button.Styles.Add(new Style(x => Face(state(Disclosure(x))))
                {
                    Setters =
                    {
                        new Setter(Border.BackgroundProperty, background),
                        new Setter(Border.BorderBrushProperty, border),
                        new Setter(Border.BoxShadowProperty, shadow)
                    }
                });
            }

            FaceState(x => x, colors.DisclosureIdle, colors.DisclosureBorder, colors.DisclosureShadow);
            FaceState(x => x.Class(":pointerover"), colors.DisclosureHover, colors.DisclosureBorder, colors.DisclosureShadow);
            FaceState(x => x.Class(":checked"), colors.DisclosureChecked, colors.DisclosureActiveBorder, colors.DisclosureInsetShadow);
            FaceState(x => x.Class(":checked").Class(":pointerover"),
                colors.DisclosureCheckedHover, colors.DisclosureActiveBorder, colors.DisclosureShadow);
            FaceState(x => x.Class(":pressed"), colors.DisclosurePressed, colors.DisclosureActiveBorder, colors.DisclosureInsetShadow);
            FaceState(x => x.Class(":checked").Class(":pressed"),
                colors.DisclosureCheckedPressed, colors.DisclosureActiveBorder, colors.DisclosureInsetShadow);
            button.Styles.Add(new Style(x => Face(Disclosure(x).Class(":focus-visible")))
            {
                Setters = { new Setter(Border.BorderBrushProperty, colors.DisclosureFocusBorder) }
            });
            button.Styles.Add(new Style(x => Disclosure(x).Template().OfType<Path>().Name("ChevronUp"))
            {
                Setters = { new Setter(IsVisibleProperty, false) }
            });
            button.Styles.Add(new Style(x => Disclosure(x).Class(":checked").Template().OfType<Path>().Name("ChevronUp"))
            {
                Setters = { new Setter(IsVisibleProperty, true) }
            });
            button.Styles.Add(new Style(x => Disclosure(x).Class(":checked").Template().OfType<Path>().Name("ChevronDown"))
            {
                Setters = { new Setter(IsVisibleProperty, false) }
            });
        }

        static string PartName(ExtraPart part) => string.IsNullOrEmpty(part.Name) ? part.Key : part.Name;

        // Vertical sub-menu of a breakdown: guide line on the left, one row per part (marker, name, percent, micro bar).
        Border PartsTree(ExtraPart[] parts)
        {
            var list = new StackPanel { Spacing = 6 };
            for (int i = 0; i < parts.Length; i++)
            {
                var color = PartColor(parts[i].Key, i);
                var item = new StackPanel { Spacing = 3 };
                var head = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
                var dot = Dot(color, 6);
                dot.Margin = new Thickness(0, 0, 6, 0);
                head.Children.Add(dot);
                Put(head, Label(PartName(parts[i]), 11, palette.Text2, trim: true), 1);
                var percent = Label(Fmt.Percent(parts[i].Percent), 11, palette.Text, FontWeight.SemiBold);
                percent.Margin = new Thickness(8, 0, 0, 0);
                Put(head, percent, 2);
                item.Children.Add(head);
                var micro = Track(3);
                micro.UseLayoutRounding = false; // layout rounding snaps the fill to whole pixels: 0.2 % of 192 px would collapse to 0
                double width = Math.Clamp(parts[i].Percent, 0, 100);
                AddSegments(micro, new[] { (width, color) }, 100); // strictly proportional: no minimum width
                item.Children.Add(micro);
                list.Children.Add(item);
            }
            return new Border
            {
                Margin = new Thickness(6, 6, 0, 0), Padding = new Thickness(10, 0, 0, 0),
                BorderBrush = palette.Border, BorderThickness = new Thickness(1.5, 0, 0, 0), Child = list
            };
        }

        WrapPanel PartsLegend(ExtraPart[] parts)
        {
            var legend = new WrapPanel { Margin = new Thickness(0, 3, 0, 0) };
            for (int i = 0; i < parts.Length; i++)
            {
                var marker = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(0, 0, 9, 0) };
                marker.Children.Add(Dot(PartColor(parts[i].Key, i), 4));
                marker.Children.Add(Label(PartLabel(parts[i]), 10.5, palette.Text2));
                legend.Children.Add(marker);
            }
            return legend;
        }

        Grid Track(double height)
        {
            var track = new Grid { Height = height };
            track.Children.Add(new Border { Background = palette.Track, CornerRadius = new CornerRadius(height / 2) });
            return track;
        }

        static void AddSegments(Grid track, (double Value, IBrush Color)[] segments, double total)
        {
            var fill = new Grid();
            double rest = total;
            foreach (var (value, color) in segments)
            {
                double width = Math.Min(value, rest);
                if (width <= 0) continue;
                if (fill.ColumnDefinitions.Count > 0) fill.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1.5)));
                fill.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(width, GridUnitType.Star)));
                Put(fill, new Border { Background = color, CornerRadius = new CornerRadius(track.Height / 2) }, fill.ColumnDefinitions.Count - 1);
                rest -= width;
            }
            if (rest > 0) fill.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(rest, GridUnitType.Star)));
            track.Children.Add(fill);
        }

        IBrush PartColor(string key, int index) => key switch
        {
            "claude_code" => Brush("#D97757"), "cowork" => palette.Info, "chat" => palette.Ok,
            "claude_duet" => palette.Warn, "other" => palette.Muted, "kimi_code" => Brush("#2F6BFF"), "kimi_other" => Brush("#8E5CF7"),
            _ => index % 2 == 0 ? palette.Info : palette.Warn
        };

        void StyleSurface(Border card)
        {
            var color = palette.Surface;
            card.Background = new SolidColorBrush(Color.FromArgb((byte)Math.Round(state.BackgroundOpacity * 255), color.R, color.G, color.B));
            card.BorderBrush = palette.Border;
            card.BorderThickness = new Thickness(1);
            card.CornerRadius = new CornerRadius(12);
            card.BoxShadow = palette.Shadow;
        }

        static string ProviderTitle(string id, string title) => id == "codex" && (string.IsNullOrEmpty(title) || title == "Codex")
            ? "GPT / Codex" : title ?? id;

        internal static Control ProviderBadge(string id)
        {
            IBrush fill = id switch
            {
                "codex" => Brush("#10A37F"), "claude" => Brush("#D97757"), "kimi" => Brush("#2F6BFF"),
                "antigravity" => new LinearGradientBrush
                {
                    StartPoint = RelativePoint.TopLeft, EndPoint = RelativePoint.BottomRight,
                    GradientStops = new GradientStops { new GradientStop(Color.Parse("#4285F4"), 0), new GradientStop(Color.Parse("#9B51E0"), 1) }
                },
                _ => Brush("#777E88")
            };
            string data = ProviderLogo.PathData(id);
            Control symbol;
            if (data != null)
            {
                if (!BrandMarks.TryGetValue(id, out var mark))
                    BrandMarks[id] = mark = Geometry.Parse("F0 " + data);
                symbol = new Path
                {
                    Data = mark, Fill = Brushes.White, Width = 17, Height = 17,
                    Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                };
            }
            else
            {
                symbol = Label(string.IsNullOrWhiteSpace(id) ? "?" : id[..1].ToUpperInvariant(), 12, Brushes.White, FontWeight.SemiBold);
                symbol.HorizontalAlignment = HorizontalAlignment.Center;
            }
            return new Border
            {
                Width = 22, Height = 22, CornerRadius = new CornerRadius(6), Background = fill,
                Child = symbol, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
            };
        }

        static SolidColorBrush Brush(string color) => new SolidColorBrush(Color.Parse(color));

        static IBrush Tint(IBrush brush, byte alpha)
        {
            var color = ((SolidColorBrush)brush).Color;
            return new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B));
        }

        static TextBlock Label(string label, double size, IBrush color, FontWeight weight = FontWeight.Normal,
            bool wrap = false, bool trim = false, Thickness padding = default) =>
            new TextBlock
            {
                Text = label, FontSize = size, FontWeight = weight, Foreground = color, VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
                TextTrimming = trim ? TextTrimming.CharacterEllipsis : TextTrimming.None, Padding = padding
            };

        static Ellipse Dot(IBrush fill, double size) => new Ellipse { Width = size, Height = size, Fill = fill, VerticalAlignment = VerticalAlignment.Center };

        static void Put(Grid grid, Control child, int column) { Grid.SetColumn(child, column); grid.Children.Add(child); }

        sealed class ProviderCard : Border
        {
            public ServiceConfig Config;
            public readonly HashSet<string> ExpandedDetails = new(StringComparer.Ordinal);
            public readonly StackPanel Body = new StackPanel();
            public readonly Border Grip = new Border
            {
                Background = Brushes.Transparent, Height = 24, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 9, 0, 0),
                Cursor = new Cursor(StandardCursorType.SizeNorthSouth), Focusable = true
            };

            public ProviderCard(ServiceConfig config)
            {
                Config = config;
                var panel = new Grid { ColumnDefinitions = new ColumnDefinitions("13,*,13") };
                panel.Children.Add(Grip);
                Put(panel, Body, 1);
                Child = panel;
            }
        }

        sealed class Drag
        {
            public readonly ProviderCard Card;
            public readonly ProviderCard[] Cards;
            public readonly Rect[] Bounds;
            public readonly IPointer Pointer;
            public readonly int From;
            public readonly double StartY;
            public double ViewY;
            public int Target;
            public bool Moving;

            public Drag(ProviderCard card, ProviderCard[] cards, IPointer pointer, double startY, double viewY)
            {
                Card = card;
                Cards = cards;
                Pointer = pointer;
                StartY = startY;
                ViewY = viewY;
                From = Target = Array.IndexOf(cards, card);
                Bounds = cards.Select(c => c.Bounds).ToArray();
            }
        }

        // The title ellipsizes first while the plan and link stay next to it.
        sealed class InlineIdentity : Panel
        {
            protected override Size MeasureOverride(Size availableSize)
            {
                double width = 0, height = 0;
                for (int i = Children.Count - 1; i >= 0; i--)
                {
                    var child = Children[i];
                    child.Measure(new Size(i == 0 ? Math.Max(0, availableSize.Width - width) : double.PositiveInfinity, availableSize.Height));
                    width += child.DesiredSize.Width;
                    height = Math.Max(height, child.DesiredSize.Height);
                }
                return new Size(width, height);
            }

            protected override Size ArrangeOverride(Size size)
            {
                double x = 0;
                foreach (var child in Children)
                {
                    child.Arrange(new Rect(x, 0, child.DesiredSize.Width, size.Height));
                    x += child.DesiredSize.Width;
                }
                return size;
            }
        }

        internal sealed class Palette
        {
            public readonly Color Surface;
            public readonly IBrush Text, Text2, Muted, Track, Chip, ChipText, Border, Ok, Warn, Bad, Info;
            public readonly BoxShadows Shadow;
            public readonly IBrush DisclosureIdle, DisclosureHover, DisclosurePressed, DisclosureChecked,
                DisclosureCheckedHover, DisclosureCheckedPressed, DisclosureBorder, DisclosureActiveBorder, DisclosureFocusBorder;
            public readonly BoxShadows DisclosureShadow, DisclosureInsetShadow;

            public Palette(bool dark)
            {
                Surface = Color.Parse(dark ? "#17191E" : "#FBFBFC");
                Text = Brush(dark ? "#F3F4F6" : "#16181D");
                Text2 = Brush(dark ? "#C4C8CF" : "#3E434B");
                Muted = Brush(dark ? "#A0A7B3" : "#6B717B");
                Track = Brush(dark ? "#26FFFFFF" : "#16000000");
                Chip = Brush(dark ? "#24FFFFFF" : "#10000000");
                ChipText = Brush(dark ? "#CDD1D8" : "#4B515B");
                Border = Brush(dark ? "#30FFFFFF" : "#22000000");
                Ok = Brush(dark ? "#3FB950" : "#1F9D3A");
                Warn = Brush(dark ? "#E3B341" : "#AA6D00");
                Bad = Brush(dark ? "#FF716A" : "#D1242F");
                Info = Brush(dark ? "#9AA6FF" : "#4F5BD5");
                Shadow = BoxShadows.Parse(dark ? "0 2 10 0 #73000000" : "0 2 10 0 #24000000");

                // The raised face uses the same neutral tones as Button.card-step.
                DisclosureIdle = new LinearGradientBrush
                {
                    StartPoint = RelativePoint.TopLeft,
                    EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                    GradientStops = new GradientStops
                    {
                        new GradientStop(Color.Parse(dark ? "#30333B" : "#FFFFFF"), 0),
                        new GradientStop(Color.Parse(dark ? "#22252B" : "#ECEEF1"), 1)
                    }
                };
                DisclosureHover = Brush(dark ? "#373B44" : "#E7E9ED");
                DisclosurePressed = Brush(dark ? "#454A54" : "#D9DCE2");
                DisclosureChecked = Brush(dark ? "#32363F" : "#E3E6EB");
                DisclosureCheckedHover = Brush(dark ? "#3C414B" : "#DEE2E8");
                DisclosureCheckedPressed = Brush(dark ? "#494F5A" : "#D4D8DF");
                DisclosureBorder = Brush(dark ? "#2EFFFFFF" : "#26000000");
                DisclosureActiveBorder = Brush(dark ? "#47FFFFFF" : "#38000000");
                DisclosureFocusBorder = Brush(dark ? "#8AFFFFFF" : "#8A000000");
                DisclosureShadow = BoxShadows.Parse(dark ? "0 1 2 0 #59000000" : "0 1 2 0 #1A000000");
                DisclosureInsetShadow = BoxShadows.Parse(dark ? "inset 0 1 2 0 #40000000" : "inset 0 1 2 0 #16000000");
            }
        }
    }
}
