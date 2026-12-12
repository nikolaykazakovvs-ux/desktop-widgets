using System;
using System.Collections.Generic;
using System.IO;
using DesktopWidgets.Limits.Core;

namespace DesktopWidgets.Limits.Platform
{
    public enum OsKind { Windows, MacOS, Linux }

    public static class Os
    {
        public static OsKind Current => OperatingSystem.IsWindows() ? OsKind.Windows : OperatingSystem.IsMacOS() ? OsKind.MacOS : OsKind.Linux;
        public static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    // Оба виджета публикуют в каталог Bridge. Настройки xplat живут отдельно.
    public sealed class AppPaths : IAppPaths
    {
        readonly string claudeCliStatePath;

        public AppPaths(string telemetryDir = null, string configDir = null, string claudeCliStatePath = null)
        {
            ConfigDirectory = configDir ?? Path.Combine(StandardRoot(), "limits-xplat");
            string configured = Environment.GetEnvironmentVariable("DESKTOP_WIDGETS_TELEMETRY_DIR");
            TelemetryDirectory = telemetryDir ?? (string.IsNullOrEmpty(configured) ? StandardTelemetryDirectory() : configured);
            this.claudeCliStatePath = claudeCliStatePath ?? (string.IsNullOrEmpty(Os.Home) ? null : Path.Combine(Os.Home, ".claude.json"));
        }

        // Preserve relative CLI paths; let the publisher report an invalid explicit path in the UI.
        public static string TelemetryArgument(string value)
        {
            try { return Path.GetFullPath(value); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return value; }
        }

        internal static bool WithinUnixRoot(string path, string root, bool mac)
        {
            var comparison = mac ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(path, root, comparison) || path.StartsWith(root + "/", comparison);
        }

        public static string StandardRoot()
        {
            switch (Os.Current)
            {
                case OsKind.Windows: return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopWidgets");
                case OsKind.MacOS: return Path.Combine(Os.Home, "Library", "Application Support", "DesktopWidgets");
                default:
                    string state = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
                    return Path.Combine(string.IsNullOrEmpty(state) || !Path.IsPathRooted(state) ? Path.Combine(Os.Home, ".local", "state") : state, "DesktopWidgets");
            }
        }

        public static string StandardTelemetryDirectory() => Path.Combine(StandardRoot(), "telemetry");
        public static string LocalTelemetryDirectory() => Path.Combine(StandardRoot(), "limits-xplat", "telemetry");
        public string TelemetryDirectory { get; }
        public string ConfigDirectory { get; }

        public IEnumerable<string> ClaudeDesktopHistoryCandidates()
        {
            switch (Os.Current)
            {
                case OsKind.Windows:
                    string packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
                    if (Directory.Exists(packages))
                        foreach (var d in Directory.GetDirectories(packages, "Claude_*"))
                            yield return Path.Combine(d, "LocalCache", "Roaming", "Claude", "plan-usage-history.json");
                    yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Claude", "plan-usage-history.json");
                    break;
                case OsKind.MacOS:
                    yield return Path.Combine(Os.Home, "Library", "Application Support", "Claude", "plan-usage-history.json");
                    break;
                default:
                    yield return Path.Combine(Os.Home, ".config", "Claude", "plan-usage-history.json");
                    break;
            }
        }

        public string ClaudeCliStatePath() => claudeCliStatePath;
    }

    public sealed class FileLog : ILog
    {
        readonly string path;
        readonly object gate = new object();

        public FileLog(string directory)
        {
            Directory.CreateDirectory(directory);
            path = Path.Combine(directory, "widget.log");
        }

        public void Write(string line)
        {
            lock (gate)
            {
                try
                {
                    var fi = new FileInfo(path);
                    if (fi.Exists && fi.Length > 512 * 1024) File.Move(path, path + ".1", true);
                    File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + line + Environment.NewLine);
                }
                catch { }
            }
        }
    }
}
