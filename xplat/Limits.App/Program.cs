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
                    case "--telemetry-dir": o.TelemetryDir = Path.GetFullPath(Next()); break;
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
            try
            {
                Options = Options.Parse(args);
                var paths = new AppPaths(Options.TelemetryDir, Options.ConfigDir);
                if (OperatingSystem.IsWindows())
                {
                    Instance = new WindowsInstance(paths.ConfigDirectory);
                    if (!Instance.IsPrimary) return 0;
                }
                if (Options.ImportWpfDirectory != null)
                {
                    LegacyPreferences.Import(Options.ImportWpfDirectory, paths.ConfigDirectory);
                }
                BuildAvaloniaApp().StartWithClassicDesktopLifetime(Array.Empty<string>(), Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
                return SelfTest.ExitCode;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 2; }
            finally { if (OperatingSystem.IsWindows()) Instance?.Dispose(); }
        }

        public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new MacOSPlatformOptions { ShowInDock = false })   // виджет живёт в строке меню, а не в Dock
            .LogToTrace();
    }
}
