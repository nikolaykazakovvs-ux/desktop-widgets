using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DesktopWidgets.Limits.Platform;

namespace DesktopWidgets.Limits.App;

public sealed partial class App
{
    AppUpdater updater;
    readonly UpdateOffer offer = new();
    ReleaseAsset available => offer.Asset;
    string updateStatus;
    bool updating;
    long lastInteraction = Environment.TickCount64;
    long statusLogSize = -1;

    void InitializeUpdates(Options options, AppPaths paths, IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (options.SelfTestDir != null || (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())) return;
        updater = new AppUpdater(paths, options);
        var inboxLifetime = new CancellationTokenSource();
        desktop.Exit += (_, _) => inboxLifetime.Cancel();
        _ = UpdateInbox.Listen(paths.ConfigDirectory, async request =>
        {
            if (updating) throw new IOException("Уже выполняется обновление.");
            updating = true;
            try { await updater.FromZip(request.Archive, request.Sha256, null); }
            catch { updating = false; throw; }
        }, () => Dispatcher.UIThread.Post(() => desktop.Shutdown()), updater.Log, inboxLifetime.Token);
        if (options.HealthMarker is {} marker)
        {
            var folder = Path.Combine(updater.Updates, "staging", AppUpdater.Version);
            if (!string.Equals(Path.GetDirectoryName(marker), folder, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
                !Path.GetFileName(marker).StartsWith("healthy-", StringComparison.Ordinal) ||
                !Guid.TryParseExact(Path.GetFileName(marker)[8..], "N", out _)) throw new InvalidDataException("Некорректный путь проверки запуска.");
            Dispatcher.UIThread.Post(() =>
            {
                if (Card == null || Tray?.IsVisible != true || Tray.Menu == null) return;
                File.WriteAllText(marker + ".tmp", $"{Environment.ProcessId} {AppUpdater.Version}");
                File.Move(marker + ".tmp", marker);
            });
        }
        else
        {
            async void RecoverOnStartup()
            {
                if (updating) return;
                updating = true;
                try { if (await updater.RecoverOnStartup()) desktop.Shutdown(); }
                catch (Exception ex) { ReportUpdate("Ошибка восстановления: " + ex.Message, false); }
                finally { updating = false; }
            }
            Dispatcher.UIThread.Post(RecoverOnStartup);
        }
        ReadUpdateStatus();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(3) };
        timer.Tick += async (_, _) =>
        {
            timer.Interval = TimeSpan.FromMinutes(1);
            if (updating || !State.CheckUpdates) return;
            if (State.LastUpdateCheck == null || State.LastUpdateCheck > DateTimeOffset.UtcNow ||
                DateTimeOffset.UtcNow - State.LastUpdateCheck >= TimeSpan.FromDays(1)) await CheckForUpdates(false);
            else if (available != null && CanAutoInstall()) await InstallAvailable(true);
        };
        Card.PointerPressed += (_, _) => lastInteraction = Environment.TickCount64;
        Card.PropertyChanged += (_, e) =>
        {
            if (e.Property == Visual.IsVisibleProperty) lastInteraction = Environment.TickCount64;
        };
        timer.Start();
        desktop.Exit += (_, _) => timer.Stop();
    }

    bool CanAutoInstall() => offer.AutomaticAllowed && State.AutoInstallUpdates && State.CheckUpdates && !Card.IsVisible && settings == null &&
        !trayMenuOpen && !previewMenuOpen && VisiblePreview == null && Environment.TickCount64 - lastInteraction >= 60000;

    void ReadUpdateStatus()
    {
        lastInteraction = Environment.TickCount64;
        if (updater == null || !File.Exists(updater.LogFile)) return;
        try
        {
            using var file = new FileStream(updater.LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (file.Length != statusLogSize)
            {
                file.Position = statusLogSize >= 0 && statusLogSize < file.Length ? statusLogSize : 0;
                using var reader = new StreamReader(file);
                while (reader.ReadLine() is {} line)
                {
                    string message = line[(line.IndexOf(' ') + 1)..];
                    updateStatus = message;
                }
                statusLogSize = file.Position;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    void ReportUpdate(string message, bool display)
    {
        updateStatus = message;
        updater.Log(message);
        if (Tray != null) Tray.ToolTipText = "Лимиты нейросетей · " + message;
        SyncTray();
        if (display) ShowMenuError(message);
    }

    async Task CheckForUpdates(bool manual)
    {
        if (updater == null || updating) return;
        bool install = false;
        updating = true;
        try
        {
            State.LastUpdateCheck = DateTimeOffset.UtcNow;
            State.Save();
            offer.Checked(await updater.Find());
            string status = available == null ? $"Установлена последняя версия ({AppUpdater.Version})." : $"Доступна версия {available.Version}.";
            ReportUpdate(status, manual && available == null);
            if (available != null) install = manual ? await ConfirmUpdate(status, "Установить") : CanAutoInstall();
        }
        catch (Exception ex) { ReportUpdate("Ошибка проверки: " + ex.Message, manual); }
        finally { updating = false; SyncTray(); }
        if (install) await InstallAvailable(!manual);
    }

    async Task InstallAvailable(bool automatic)
    {
        if (available == null || updating || (automatic && !CanAutoInstall())) return;
        updating = true;
        try
        {
            if (!await offer.TryInstall(automatic, async () =>
            {
                ReportUpdate($"Подготовка версии {available.Version}. После проверки виджет перезапустится.", false);
                await updater.Download(available, automatic ? CanAutoInstall : null);
            })) return;
            ((IClassicDesktopStyleApplicationLifetime)ApplicationLifetime).Shutdown();
        }
        catch (Exception ex)
        {
            ReportUpdate($"Ошибка обновления {available.Version}: {ex.Message} Повтор — вручную или после следующей проверки.", !automatic);
        }
        finally { updating = false; SyncTray(); }
    }

    async Task ChooseArchive()
    {
        if (updater == null || updating) return;
        updating = true;
        try
        {
            var files = await Card.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions {
                Title = "Выберите архив обновления", FileTypeFilter = [new FilePickerFileType("ZIP") { Patterns = ["*.zip"] }] });
            if (files.Count != 1) return;
            using var file = files[0];
            string path = file.TryGetLocalPath() ?? throw new IOException("Требуется локальный ZIP-файл.");
            await updater.FromZip(path, null, hash => ConfirmUpdate("Сверьте SHA-256 архива:\n" + hash, "Установить"));
            ((IClassicDesktopStyleApplicationLifetime)ApplicationLifetime).Shutdown();
        }
        catch (Exception ex) { ReportUpdate(ex.Message, true); }
        finally { updating = false; SyncTray(); }
    }

    Task<bool> ConfirmUpdate(string message, string action)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var panel = new StackPanel { Margin = new Thickness(16), Spacing = 12 };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var apply = new Button { Content = action };
        var cancel = new Button { Content = "Отмена", IsCancel = true };
        var window = new Window { Title = "Обновление Лимитов", Width = 440, SizeToContent = SizeToContent.Height, Content = panel };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        buttons.Children.Add(cancel);
        buttons.Children.Add(apply);
        panel.Children.Add(buttons);
        cancel.Click += (_, _) => window.Close();
        apply.Click += (_, _) => { answer.TrySetResult(true); window.Close(); };
        window.Closed += (_, _) => answer.TrySetResult(false);
        if (Card.IsVisible) _ = window.ShowDialog(Card);
        else window.Show();
        return answer.Task;
    }
}

// The minute timer may retry an idle check. Only a fresh release check renews a failed offer.
internal sealed class UpdateOffer
{
    public ReleaseAsset Asset { get; private set; }
    public bool AutomaticAllowed { get; private set; }

    public void Checked(ReleaseAsset asset)
    {
        Asset = asset;
        AutomaticAllowed = asset != null;
    }

    public async Task<bool> TryInstall(bool automatic, Func<Task> install)
    {
        if (Asset == null || (automatic && !AutomaticAllowed)) return false;
        try { await install(); return true; }
        catch { AutomaticAllowed = false; throw; }
    }
}
