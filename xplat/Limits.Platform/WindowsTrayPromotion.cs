using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security;
using Microsoft.Win32;

namespace DesktopWidgets.Limits.Platform
{
    [SupportedOSPlatform("windows")]
    public static class WindowsTrayPromotion
    {
        // Explorer registers the icon asynchronously. Mark the matching entry once, so a
        // later user decision to move it into overflow survives restarts and profile changes.
        internal static bool MatchesExecutable(string registered, string exe) =>
            !string.IsNullOrEmpty(exe) && string.Equals(Path.GetFileName(exe), "LimitsXplat.exe", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(registered, exe, StringComparison.OrdinalIgnoreCase);

        public static bool TryPromote()
        {
            string exe = Environment.ProcessPath;
            if (!string.Equals(Path.GetFileName(exe), "LimitsXplat.exe", StringComparison.OrdinalIgnoreCase)) return true;
            try
            {
                using var root = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings");
                if (root == null) return true;
                foreach (string name in root.GetSubKeyNames())
                {
                    using var entry = root.OpenSubKey(name);
                    if (!MatchesExecutable(entry?.GetValue("ExecutablePath") as string, exe)) continue;
                    const string marker = "LimitsXplatPromotionApplied";
                    if (entry.GetValue(marker) is 1) return true;
                    using var own = root.OpenSubKey(name, writable: true);
                    if (!MatchesExecutable(own?.GetValue("ExecutablePath") as string, exe)) continue;
                    own.SetValue("IsPromoted", 1, RegistryValueKind.DWord);
                    own.SetValue(marker, 1, RegistryValueKind.DWord);
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { }
            return false;
        }
    }
}
