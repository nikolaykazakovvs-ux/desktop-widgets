using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
                    foreach (var path in WindowsClaudeHistoryCandidates(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)))
                        yield return path;
                    break;
                case OsKind.MacOS:
                    yield return Path.Combine(MacClaudeProfile(Os.Home), "plan-usage-history.json");
                    break;
                default:
                    yield return Path.Combine(Os.Home, ".config", "Claude", "plan-usage-history.json");
                    break;
            }
        }

        internal static IEnumerable<string> WindowsClaudeHistoryCandidates(string local, string roaming)
        {
            const string filename = "plan-usage-history.json";
            foreach (var path in WindowsClaudeProfiles(local).Select(p => Path.Combine(p, filename)).OrderByDescending(File.GetLastWriteTimeUtc))
                yield return path;
            foreach (var path in WindowsClaudeMsixProfiles(local).Select(p => Path.Combine(p, filename)).OrderByDescending(File.GetLastWriteTimeUtc))
                yield return path;
            if (!string.IsNullOrEmpty(roaming)) yield return Path.Combine(roaming, "Claude", filename);
        }

        internal static IEnumerable<string> WindowsClaudeProfiles(string local) =>
            string.IsNullOrEmpty(local) ? Array.Empty<string>() : ClaudeDirectories(Path.Combine(local, "Claude-Data"), "claude_*");

        internal static IEnumerable<string> WindowsClaudeMsixProfiles(string local) =>
            string.IsNullOrEmpty(local) ? Array.Empty<string>() : ClaudeDirectories(Path.Combine(local, "Packages"), "Claude_*")
                .Select(p => Path.Combine(p, "LocalCache", "Roaming", "Claude"));

        internal static string[] ClaudeDirectories(string root, string pattern)
        {
            try
            {
                return Directory.GetDirectories(root, pattern, new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
        }

        internal static string MacClaudeProfile(string home) => Path.Combine(home, "Library", "Application Support", "Claude");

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
