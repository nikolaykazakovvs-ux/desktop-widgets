using System;
using System.IO;
using Avalonia;
using DesktopWidgets.Limits.Platform;

namespace DesktopWidgets.Limits.App
{
    public sealed class Options
    {
        public string TelemetryDir, ConfigDir, SelfTestDir, FixtureUsage, ClaudeCommand, CodexCommand;
        public string KimiCommand, AntigravityCommand, ImportWpfDirectory;
        public string UpdateZip, Sha256, HealthMarker;
        public bool UpdateProbe;
        public int RefreshSeconds = 300;
        public int SelfTestSeconds = 75;

        public static Options Parse(string[] args)
        {
            var o = new Options();
            for (int i = 0; i < args.Length; i++)
            {
                string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException("value required: " + args[i]);
                switch (args[i])
                {
                    case "--telemetry-dir": o.TelemetryDir = DesktopWidgets.Limits.Platform.AppPaths.TelemetryArgument(Next()); break;
                    case "--apply-update-zip": o.UpdateZip = Path.GetFullPath(Next()); break;
                    case "--sha256": o.Sha256 = Next(); break;
                    case "--update-probe": o.UpdateProbe = true; break;
                    case "--update-health": o.HealthMarker = Path.GetFullPath(Next()); break;
                    case "--import-wpf-settings": o.ImportWpfDirectory = Path.GetFullPath(Next()); break;
                    case "--config-dir": o.ConfigDir = Path.GetFullPath(Next()); break;
                    case "--selftest": o.SelfTestDir = Path.GetFullPath(Next()); break;
                    case "--selftest-seconds": o.SelfTestSeconds = int.Parse(Next()); break;
                    case "--fixture-usage": o.FixtureUsage = Path.GetFullPath(Next()); break;
                    case "--claude-command": o.ClaudeCommand = Next(); break;
                    case "--codex-command": o.CodexCommand = Next(); break;
                    case "--kimi-command": o.KimiCommand = Next(); break;
                    case "--antigravity-command": o.AntigravityCommand = Next(); break;
                    case "--refresh-seconds": o.RefreshSeconds = Math.Clamp(int.Parse(Next()), 60, 86400); break;
                    default: throw new ArgumentException("unknown argument: " + args[i]);
                }
            }
            if (o.FixtureUsage != null && o.TelemetryDir == null)
                throw new ArgumentException("--fixture-usage requires --telemetry-dir");
            if (o.UpdateProbe && (o.ConfigDir == null || o.TelemetryDir == null || o.SelfTestDir == null || o.FixtureUsage == null))
                throw new ArgumentException("Пробному запуску нужны отдельные профиль, телеметрия, отчёт и тестовые данные.");
            return o;
        }
    }

    static class Program
    {
        public static Options Options;
        public static WindowsInstance Instance;

        [STAThread]
        public static int Main(string[] args)
        {
            AppPaths paths;
            FileStream macProfile = null;
            try
            {
                Options = Options.Parse(args);
                paths = new AppPaths(Options.TelemetryDir, Options.ConfigDir);
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
            {
                Console.Error.WriteLine(ex.Message);
                return 2;
            }

            try
            {
                if (OperatingSystem.IsWindows())
                {
                    Instance = new WindowsInstance(paths.ConfigDirectory, requestShow: Options.ImportWpfDirectory == null && Options.UpdateZip == null);
                    if (!Instance.IsPrimary)
                    {
                        if (Options.UpdateZip != null) { ForwardUpdate(paths); return 0; }
                        if (Options.ImportWpfDirectory == null) return 0;
                        const string message = "Импорт настроек отменён. Завершите работающий виджет с этим профилем и повторите импорт.";
                        new FileLog(paths.ConfigDirectory).Write(message);
                        Console.Error.WriteLine(message);
                        return 2;
                    }
                }
                if (OperatingSystem.IsMacOS())
                {
                    Directory.CreateDirectory(paths.ConfigDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    try { macProfile = new FileStream(Path.Combine(paths.ConfigDirectory, ".instance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                    catch (IOException) when (Options.UpdateZip != null) { ForwardUpdate(paths); return 0; }
                }
                if (Options.UpdateZip != null)
                {
                    var update = new AppUpdater(paths, Options);
                    try { update.FromZip(Options.UpdateZip, Options.Sha256, null).GetAwaiter().GetResult(); }
                    catch (Exception ex) { update.Log(ex.Message); throw; }
                    return 0;
                }
                if (Options.ImportWpfDirectory != null)
                {
                    try { LegacyPreferences.Import(Options.ImportWpfDirectory, paths.ConfigDirectory); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                    {
                        Console.Error.WriteLine(ex.Message);
                        return 2;
                    }
                }

                RunDesktop(new FileLog(paths.ConfigDirectory), () =>
                    BuildAvaloniaApp().StartWithClassicDesktopLifetime(Array.Empty<string>(), Avalonia.Controls.ShutdownMode.OnExplicitShutdown));
                return SelfTest.ExitCode;
            }
            catch (Exception ex) when (Options.UpdateZip != null || (OperatingSystem.IsMacOS() && macProfile == null))
            {
                Console.Error.WriteLine(ex.Message);
                return 2;
            }
            finally { macProfile?.Dispose(); if (OperatingSystem.IsWindows()) Instance?.Dispose(); }
        }

        internal static void RunDesktop(FileLog log, Action start)
        {
            try { start(); }
            catch (Exception ex)
            {
                log.Write(ex.ToString());
                throw; // Preserve runtime termination and the native crash reporter.
            }
        }

        static void ForwardUpdate(AppPaths paths) => UpdateInbox.Send(paths.ConfigDirectory,
            new UpdateInbox.Request(Options.UpdateZip, Options.Sha256)).GetAwaiter().GetResult();

        public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new MacOSPlatformOptions { ShowInDock = false })   // виджет живёт в строке меню, а не в Dock
            .LogToTrace();
    }
}
