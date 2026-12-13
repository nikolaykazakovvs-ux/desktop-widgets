using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using DesktopWidgets.Limits.Menu;
using DesktopWidgets.Limits.Platform;

namespace DesktopWidgets.Limits.App
{
    public sealed partial class App
    {
        readonly Dictionary<string, NativeMenuItem> trayCommands = new();
        readonly MacLoginItem loginItem = MacLoginItem.ForCurrentApp();

        readonly WindowsLoginItem windowsLoginItem = WindowsLoginItem.ForCurrentApp();

        MacLoginItem.Registration? LoginRegistration() =>
            OperatingSystem.IsWindows() ? windowsLoginItem?.IsEnabled switch
            {
                true => MacLoginItem.Registration.Enabled,
                false => MacLoginItem.Registration.NotRegistered,
                null => null
            } : loginItem?.Status;

        // Ссылки «<сервис> — страница лимитов» для подключённых и показываемых сервисов, как в меню 1.1.
        IEnumerable<KeyValuePair<string, string>> QuotaPages() =>
            VisibleServices().Select(service => new KeyValuePair<string, string>((service.Title ?? service.Id) + " — страница лимитов",
                StateStore.UserLink(Controller.Last(service.Id)?.Url ?? service.Url)))
            .Where(page => page.Value != null);

        WidgetMenuEntry[] MenuEntries(bool tray, bool shown = false) => WidgetMenu.Build(tray, shown, loginItem != null || windowsLoginItem != null,
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(), connections: true, pages: QuotaPages());

        static string MenuKey(WidgetMenuEntry entry, bool? increase = null) =>
            entry.Command + "|" + entry.Argument + (increase.HasValue ? (increase.Value ? "|+" : "|-") : "");

        void OpenCardMenu(Control anchor, bool header, bool preview = false)
        {
            ReadUpdateStatus();
            var menu = new ContextMenu { Placement = header ? PlacementMode.BottomEdgeAlignedRight : PlacementMode.Pointer };
            if (preview)
            {
                previewMenuOpen = true;
                menu.Closed += (_, _) => previewMenuOpen = false;
            }
            var registration = LoginRegistration();
            foreach (var entry in MenuEntries(false)) menu.Items.Add(CardMenuControl(entry, registration));
            menu.Open(anchor);
        }

        Control CardMenuControl(WidgetMenuEntry entry, MacLoginItem.Registration? registration)
        {
            if (entry.Command == WidgetCommand.Separator) return new Separator();
            if (entry.Stepper) return StepperItem(entry, registration);
            var (label, check, enabled) = MenuState(entry, registration);
            var item = new MenuItem { Header = label, IsEnabled = enabled };
            if (check.HasValue)
            {
                item.ToggleType = MenuItemToggleType.CheckBox;
                item.IsChecked = check.Value;
            }
            foreach (var child in entry.Children) item.Items.Add(CardMenuControl(child, registration));
            if (entry.Children.Length == 0) item.Click += (_, _) => Execute(entry.Command, entry.Argument);
            return item;
        }

        // «Непрозрачность фона   [−] 95 % [+]»: шаг 5 %, меню остаётся открытым (как в 1.1).
        MenuItem StepperItem(WidgetMenuEntry entry, MacLoginItem.Registration? registration)
        {
            var value = new TextBlock { Width = 48, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            Button Step(WidgetMenuEntry child, string glyph)
            {
                var button = new Button { Content = glyph, Width = 26, Height = 24, Padding = new Thickness(0),
                    HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
                Avalonia.Automation.AutomationProperties.SetName(button, entry.Label + " — " + child.Label.ToLowerInvariant());
                return button;
            }
            var less = Step(entry.Children[0], "−");
            var more = Step(entry.Children[1], "+");
            void Sync()
            {
                value.Text = StepperValue(entry.Command);
                less.IsEnabled = MenuState(entry.Children[0], registration).Enabled;
                more.IsEnabled = MenuState(entry.Children[1], registration).Enabled;
            }
            less.Click += (_, e) => { e.Handled = true; Execute(entry.Children[0].Command); Sync(); };
            more.Click += (_, e) => { e.Handled = true; Execute(entry.Children[1].Command); Sync(); };
            Sync();
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto"), MinWidth = 250, ColumnSpacing = 2 };
            var label = new TextBlock { Text = entry.Label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            row.Children.Add(label);
            Grid.SetColumn(less, 1); row.Children.Add(less);
            Grid.SetColumn(value, 2); row.Children.Add(value);
            Grid.SetColumn(more, 3); row.Children.Add(more);
            return new MenuItem { Header = row, StaysOpenOnClick = true };
        }

        string StepperValue(WidgetCommand command) =>
            $"{(command == WidgetCommand.Opacity ? State.BackgroundOpacity : State.Scale) * 100:0} %";

        // Строки текстового меню (трей Windows, строка меню macOS): шаги «− / +» — отдельными строками.
        IEnumerable<(WidgetMenuEntry Entry, string Key, string Label)> NativeRows(WidgetMenuEntry entry, MacLoginItem.Registration? registration)
        {
            if (!entry.Stepper)
            {
                yield return (entry, MenuKey(entry), entry.Command == WidgetCommand.Separator ? null : MenuState(entry, registration).Label);
                yield break;
            }
            string value = StepperValue(entry.Command);
            yield return (entry.Children[0], MenuKey(entry.Children[0]), WidgetMenu.StepLabel(entry.Label, value, false));
            yield return (entry.Children[1], MenuKey(entry.Children[1]), WidgetMenu.StepLabel(entry.Label, value, true));
        }

        NativeMenuItem VisibilityItem(WidgetMenuEntry entry, bool shown)
        {
            var item = new NativeMenuItem(entry.Label);
            item.Click += (_, _) => ExecuteTrayCommand(WidgetCommand.ShowHide, shown);
            return item;
        }

        NativeMenu CreateTrayMenu()
        {
            var menu = new NativeMenu();
            FillTrayMenu(menu);
            menu.NeedsUpdate += (_, _) => { ReadUpdateStatus(); SyncTray(); };
            menu.Opening += (_, _) => { trayMenuOpen = true; DismissPreview(true); };
            menu.Closed += (_, _) => { trayMenuOpen = false; lastInteraction = Environment.TickCount64; };
            return menu;
        }

        // Пункты меняются на месте: macOS не даёт подменить сам объект меню у значка.
        void FillTrayMenu(NativeMenu root)
        {
            bool shown = CardShown;
            var registration = LoginRegistration();
            trayCommands.Clear();
            void Build(NativeMenu menu, WidgetMenuEntry[] entries)
            {
                foreach (var entry in entries)
                    foreach (var (row, key, label) in NativeRows(entry, registration))
                    {
                        if (row.Command == WidgetCommand.Separator)
                        {
                            menu.Items.Add(new NativeMenuItemSeparator());
                            continue;
                        }
                        var item = row.Command == WidgetCommand.ShowHide ? VisibilityItem(row, shown) : new NativeMenuItem(label);
                        if (row.Children.Length > 0)
                        {
                            item.Menu = new NativeMenu();
                            Build(item.Menu, row.Children);
                        }
                        else if (row.Command != WidgetCommand.ShowHide) item.Click += (_, _) => Execute(row.Command, row.Argument);
                        menu.Items.Add(item);
                        trayCommands[key] = item;
                    }
            }
            root.Items.Clear();
            Build(root, MenuEntries(true, shown));
            if (shortcutError != null) root.Items.Add(new NativeMenuItem(shortcutError) { IsEnabled = false });
        }

        // Набор строк меняется (подключили сервис — появилась ссылка на его страницу): тогда меню строится заново.
        string TraySignature(IEnumerable<WidgetMenuEntry> entries, MacLoginItem.Registration? registration) =>
            string.Join("\n", entries.SelectMany(entry => NativeRows(entry, registration))
                .SelectMany(row => row.Entry.Children.Select(child => MenuKey(child)).Prepend(row.Key)));

        string traySignature;

        internal void SyncTray()
        {
            if (Tray == null) return;
            bool shown = CardShown;
            var registration = LoginRegistration();
            var entries = MenuEntries(true, shown);
            string signature = TraySignature(entries, registration);
            if (traySignature == null) traySignature = signature;   // меню только что построено BuildTray
            else if (signature != traySignature && !trayMenuOpen)
            {
                if (Tray.Menu is { } current) FillTrayMenu(current);
                traySignature = signature;
                return;
            }
            void Sync(WidgetMenuEntry entry)
            {
                foreach (var (row, key, label) in NativeRows(entry, registration))
                {
                    if (row.Command == WidgetCommand.Separator || !trayCommands.TryGetValue(key, out var item)) continue;
                    if (row.Command == WidgetCommand.ShowHide)
                    {
                        // A presenter can deliver Click after Closed. The old item keeps the
                        // action printed on it even when a subsequent update installs a new item.
                        if (!trayMenuOpen && item.Header != row.Label && Tray?.Menu is { } menu)
                        {
                            var replacement = VisibilityItem(row, shown);
                            menu.Items[menu.Items.IndexOf(item)] = replacement;
                            trayCommands[key] = replacement;
                        }
                        continue;
                    }
                    var (_, check, enabled) = MenuState(row, registration);
                    item.Header = label;
                    item.IsEnabled = enabled;
                    if (check.HasValue)
                    {
                        item.ToggleType = MenuItemToggleType.CheckBox;
                        item.IsChecked = check.Value;
                    }
                    foreach (var child in row.Children) Sync(child);
                }
            }
            foreach (var entry in entries) Sync(entry);
        }

        (string Label, bool? Check, bool Enabled) MenuState(WidgetMenuEntry entry, MacLoginItem.Registration? registration)
        {
            var command = entry.Command;
            string label = command switch
            {
                WidgetCommand.Updates when available != null => $"Обновления · доступна {available.Version}",
                WidgetCommand.InstallUpdate when available != null => $"Установить {available.Version}",
                WidgetCommand.UpdateStatus => updater?.RecoveryFailure ?? updateStatus ?? $"Установлена {AppUpdater.Version}",
                WidgetCommand.Theme => "Тема: " + WidgetMenu.ThemeName(State.Theme),
                WidgetCommand.LaunchAtLogin when registration == MacLoginItem.Registration.RequiresApproval =>
                    entry.Label + " · разрешить в macOS…",
                _ => entry.Label
            };
            bool? check = command switch
            {
                WidgetCommand.CheckAutomatically => State.CheckUpdates,
                WidgetCommand.InstallAutomatically => State.AutoInstallUpdates,
                WidgetCommand.AlwaysOnTop => Card.Topmost,
                WidgetCommand.LockPosition => State.Locked,
                WidgetCommand.Compact => State.Compact,
                WidgetCommand.LaunchAtLogin => registration == MacLoginItem.Registration.Enabled,
                _ => null
            };
            bool enabled = command switch
            {
                WidgetCommand.InstallUpdate => available != null && !updating,
                WidgetCommand.CheckUpdate or WidgetCommand.ArchiveUpdate => !updating,
                WidgetCommand.UpdateStatus => false,
                WidgetCommand.Refresh => !Controller.IsRefreshing,
                WidgetCommand.ResetOrder => State.CardOrder.Count > 0,
                WidgetCommand.OpacityLess => State.BackgroundOpacity > StateStore.MinBackgroundOpacity + 1e-9,
                WidgetCommand.OpacityMore => State.BackgroundOpacity < 1 - 1e-9,
                WidgetCommand.ScaleLess => State.Scale > StateStore.MinScale + 1e-9,
                WidgetCommand.ScaleMore => State.Scale < StateStore.MaxScale - 1e-9,
                WidgetCommand.LaunchAtLogin => registration.HasValue,
                _ => true
            };
            return (label, check, enabled);
        }

        internal void ExecuteTrayCommand(WidgetCommand command, bool shownAtOpen, string argument = null)
        {
            if (command != WidgetCommand.ShowHide) Execute(command, argument);
            else if (shownAtOpen) HideCard();
            else ShowCard();
        }

        void Execute(WidgetCommand command, string argument = null)
        {
            switch (command)
            {
                case WidgetCommand.Theme: CycleTheme(); return;
                case WidgetCommand.OpenPage: _ = OpenPage(argument); return;
                case WidgetCommand.CheckUpdate: _ = CheckForUpdates(true); return;
                case WidgetCommand.InstallUpdate: _ = InstallAvailable(false); return;
                case WidgetCommand.ArchiveUpdate: _ = ChooseArchive(); return;
                case WidgetCommand.CheckAutomatically: State.CheckUpdates = !State.CheckUpdates; State.Save(); SyncTray(); return;
                case WidgetCommand.InstallAutomatically: State.AutoInstallUpdates = !State.AutoInstallUpdates; State.Save(); SyncTray(); return;
                case WidgetCommand.Refresh: _ = Controller.RefreshAsync(); return;
                case WidgetCommand.AlwaysOnTop: ToggleTopmost(); return;
                case WidgetCommand.Settings: OpenSettings(false); return;
                case WidgetCommand.Subscriptions: OpenSettings(true); return;
                case WidgetCommand.OpenConfig: _ = OpenWidgetData(true); return;
                case WidgetCommand.OpenFolder: _ = OpenWidgetData(false); return;
                case WidgetCommand.Quit:
                    ((IClassicDesktopStyleApplicationLifetime)ApplicationLifetime).Shutdown();
                    return;
                case WidgetCommand.LaunchAtLogin:
                    string error = OperatingSystem.IsWindows() ? windowsLoginItem?.Toggle() : loginItem?.Toggle();
                    if (error != null) ShowMenuError(error);
                    SyncTray();
                    return;
                case WidgetCommand.ResetOrder:
                    State.SaveCardOrder(Array.Empty<string>());
                    Card.SetProviders(VisibleServices());
                    if (previewCard?.IsVisible == true) UpdatePreviewProviders(VisibleServices());
                    SyncTray();
                    return;
                case WidgetCommand.LockPosition:
                    State.Locked = !State.Locked;
                    State.Save();
                    SyncTray();
                    return;
                case WidgetCommand.Compact: State.Compact = !State.Compact; break;
                case WidgetCommand.OpacityLess:
                case WidgetCommand.OpacityMore:
                    State.BackgroundOpacity = Adjust(State.BackgroundOpacity, command == WidgetCommand.OpacityMore, StateStore.MinBackgroundOpacity, 1);
                    break;
                case WidgetCommand.ScaleLess:
                case WidgetCommand.ScaleMore:
                    State.Scale = Adjust(State.Scale, command == WidgetCommand.ScaleMore, StateStore.MinScale, StateStore.MaxScale);
                    break;
                default: return;
            }
            State.Save();
            ApplyAppearance();
            SyncTray();
        }

        static double Adjust(double value, bool increase, double min, double max) =>
            Math.Clamp(Math.Round(value + (increase ? .05 : -.05), 2), min, max);

        // Самопроверка: снимки меню карточки и окна «Подключения» в PNG (проверка вида без снимка экрана ОС).
        internal async Task CaptureUiAsync(string directory)
        {
            static void Save(Control target, Size size, string path)
            {
                target.Measure(size);
                target.Arrange(new Rect(size));
                var pixels = new PixelSize((int)Math.Ceiling(size.Width * 2), (int)Math.Ceiling(size.Height * 2));
                using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(pixels, new Vector(192, 192));
                bitmap.Render(target);
                bitmap.Save(path);
            }
            var registration = LoginRegistration();
            var list = new StackPanel { Width = 330 };
            foreach (var entry in MenuEntries(false)) list.Children.Add(CardMenuControl(entry, registration));
            var menuWindow = new Window { WindowDecorations = WindowDecorations.None, SizeToContent = SizeToContent.WidthAndHeight,
                ShowInTaskbar = false, ShowActivated = Program.Options.SelfTestDir == null,
                Content = new Border { Child = list, Padding = new Thickness(4), Background = Brushes.White, BorderBrush = Brushes.LightGray, BorderThickness = new Thickness(1) } };
            menuWindow.Show();
            await Task.Delay(800);
            Save(menuWindow, menuWindow.Bounds.Size, Path.Combine(directory, "menu.png"));
            menuWindow.Close();

            OpenSettings(true);
            var window = settings;
            for (int i = 0; i < 120 && window?.Checking != false; i++) await Task.Delay(250);
            await Task.Delay(500);
            if (window != null)
            {
                Save(window, window.Bounds.Size, Path.Combine(directory, "connections.png"));
                window.Close();
            }
        }

        async Task OpenPage(string link)
        {
            if (StateStore.UserLink(link) is not { } safe) return;
            try { if (await Card.Launcher.LaunchUriAsync(new Uri(safe))) return; }
            catch (Exception) { }
            ShowMenuError("Не удалось открыть страницу в браузере.");
        }

        async Task OpenWidgetData(bool configuration)
        {
            try
            {
                IStorageItem target;
                if (configuration)
                {
                    if (!File.Exists(State.ConfigPath)) State.Save();
                    target = await Card.StorageProvider.TryGetFileFromPathAsync(new Uri(State.ConfigPath));
                }
                else
                    target = await Card.StorageProvider.TryGetFolderFromPathAsync(new Uri(Controller.Paths.ConfigDirectory));
                using (target)
                {
                    if (target != null && await Card.Launcher.LaunchFileAsync(target)) return;
                }
            }
            catch (Exception ex)
            {
                ShowMenuError(ex.Message);
                return;
            }
            ShowMenuError(configuration ? "Не удалось открыть файл настроек виджета." : "Не удалось открыть папку виджета.");
        }

        void ShowMenuError(string message)
        {
            DismissPreview(true);
            var content = new StackPanel { Margin = new Thickness(16), Spacing = 14 };
            var close = new Button { Content = "Закрыть", HorizontalAlignment = HorizontalAlignment.Right, IsDefault = true, IsCancel = true };
            var window = new Window
            {
                Title = "Лимиты нейросетей", Width = 380, SizeToContent = SizeToContent.Height,
                CanResize = false, Topmost = Card.Topmost, WindowStartupLocation = WindowStartupLocation.CenterScreen, Content = content
            };
            content.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
            content.Children.Add(close);
            close.Click += (_, _) => window.Close();
            if (Card.IsVisible) _ = window.ShowDialog(Card);
            else window.Show();
        }
    }
}
