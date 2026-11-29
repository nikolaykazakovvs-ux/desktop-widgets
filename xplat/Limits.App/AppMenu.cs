using System;
using System.Collections.Generic;
using System.IO;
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
        readonly Dictionary<WidgetCommand, NativeMenuItem> trayCommands = new();
        readonly MacLoginItem loginItem = MacLoginItem.ForCurrentApp();

        readonly WindowsLoginItem windowsLoginItem = WindowsLoginItem.ForCurrentApp();

        MacLoginItem.Registration? LoginRegistration() =>
            OperatingSystem.IsWindows() ? windowsLoginItem?.IsEnabled switch
            {
                true => MacLoginItem.Registration.Enabled,
                false => MacLoginItem.Registration.NotRegistered,
                null => null
            } : loginItem?.Status;

        WidgetMenuEntry[] MenuEntries(bool tray, bool shown = false) => WidgetMenu.Build(tray, shown, loginItem != null || windowsLoginItem != null,
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS());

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
            var (label, check, enabled) = MenuState(entry, registration);
            var item = new MenuItem { Header = label, IsEnabled = enabled };
            if (check.HasValue)
            {
                item.ToggleType = MenuItemToggleType.CheckBox;
                item.IsChecked = check.Value;
            }
            foreach (var child in entry.Children) item.Items.Add(CardMenuControl(child, registration));
            if (entry.Children.Length == 0) item.Click += (_, _) => Execute(entry.Command);
            return item;
        }

        NativeMenuItem VisibilityItem(WidgetMenuEntry entry, bool shown)
        {
            var item = new NativeMenuItem(entry.Label);
            item.Click += (_, _) => ExecuteTrayCommand(WidgetCommand.ShowHide, shown);
            return item;
        }

        NativeMenu CreateTrayMenu()
        {
            bool shown = CardShown;
            NativeMenu Build(WidgetMenuEntry[] entries)
            {
                var menu = new NativeMenu();
                foreach (var entry in entries)
                {
                    if (entry.Command == WidgetCommand.Separator)
                    {
                        menu.Items.Add(new NativeMenuItemSeparator());
                        continue;
                    }
                    var item = entry.Command == WidgetCommand.ShowHide ? VisibilityItem(entry, shown) : new NativeMenuItem(entry.Label);
                    if (entry.Children.Length > 0) item.Menu = Build(entry.Children);
                    else if (entry.Command != WidgetCommand.ShowHide) item.Click += (_, _) => Execute(entry.Command);
                    menu.Items.Add(item);
                    trayCommands.Add(entry.Command, item);
                }
                return menu;
            }
            var menu = Build(MenuEntries(true, shown));
            if (shortcutError != null) menu.Items.Add(new NativeMenuItem(shortcutError) { IsEnabled = false });
            menu.NeedsUpdate += (_, _) => { ReadUpdateStatus(); SyncTray(); };
            menu.Opening += (_, _) => { trayMenuOpen = true; DismissPreview(true); };
            menu.Closed += (_, _) => { trayMenuOpen = false; lastInteraction = Environment.TickCount64; };
            return menu;
        }

        internal void SyncTray()
        {
            if (trayCommands.Count == 0) return;
            bool shown = CardShown;
            var registration = LoginRegistration();
            void Sync(WidgetMenuEntry entry)
            {
                if (entry.Command == WidgetCommand.Separator) return;
                var item = trayCommands[entry.Command];
                if (entry.Command == WidgetCommand.ShowHide)
                {
                    // A presenter can deliver Click after Closed. The old item keeps the
                    // action printed on it even when a subsequent update installs a new item.
                    if (!trayMenuOpen && item.Header != entry.Label && Tray?.Menu is { } menu)
                    {
                        var replacement = VisibilityItem(entry, shown);
                        menu.Items[menu.Items.IndexOf(item)] = replacement;
                        trayCommands[entry.Command] = replacement;
                    }
                    return;
                }
                var (label, check, enabled) = MenuState(entry, registration);
                item.Header = label;
                item.IsEnabled = enabled;
                if (check.HasValue)
                {
                    item.ToggleType = MenuItemToggleType.CheckBox;
                    item.IsChecked = check.Value;
                }
                foreach (var child in entry.Children) Sync(child);
            }
            foreach (var entry in MenuEntries(true, shown)) Sync(entry);
        }

        (string Label, bool? Check, bool Enabled) MenuState(WidgetMenuEntry entry, MacLoginItem.Registration? registration)
        {
            var command = entry.Command;
            string label = command switch
            {
                WidgetCommand.Updates when available != null => $"Обновления · доступна {available.Version}",
                WidgetCommand.InstallUpdate when available != null => $"Установить {available.Version}",
                WidgetCommand.UpdateStatus => updater?.RecoveryFailure ?? updateStatus ?? $"Установлена {AppUpdater.Version}",
                WidgetCommand.Opacity => entry.Label + $" · {State.BackgroundOpacity * 100:0}%",
                WidgetCommand.Scale => entry.Label + $" · {State.Scale * 100:0}%",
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
                WidgetCommand.ThemeSystem => State.Theme == "auto",
                WidgetCommand.ThemeLight => State.Theme == "light",
                WidgetCommand.ThemeDark => State.Theme == "dark",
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
                WidgetCommand.OpacityLess => State.BackgroundOpacity > StateStore.MinBackgroundOpacity,
                WidgetCommand.OpacityMore => State.BackgroundOpacity < 1,
                WidgetCommand.ScaleLess => State.Scale > StateStore.MinScale,
                WidgetCommand.ScaleMore => State.Scale < StateStore.MaxScale,
                WidgetCommand.LaunchAtLogin => registration.HasValue,
                _ => true
            };
            return (label, check, enabled);
        }

        internal void ExecuteTrayCommand(WidgetCommand command, bool shownAtOpen)
        {
            if (command != WidgetCommand.ShowHide) Execute(command);
            else if (shownAtOpen) HideCard();
            else ShowCard();
        }

        void Execute(WidgetCommand command)
        {
            switch (command)
            {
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
                case WidgetCommand.ThemeSystem: State.Theme = "auto"; break;
                case WidgetCommand.ThemeLight: State.Theme = "light"; break;
                case WidgetCommand.ThemeDark: State.Theme = "dark"; break;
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
