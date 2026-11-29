using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security;
using Microsoft.Win32;

namespace DesktopWidgets.Limits.Platform
{
    public sealed class WindowsLoginItem
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        internal static bool DisabledByExplorer(object value) => value is byte[] { Length: >= 4 } bytes && (bytes[0] & 1) != 0;

        // Independent from the legacy WPF widget's registration.
        const string ValueName = "DesktopWidgets.LimitsXplat";
        readonly string command;

        WindowsLoginItem(string executable) => command = "\"" + executable + "\"";

        public static WindowsLoginItem ForCurrentApp()
        {
            if (!OperatingSystem.IsWindows() || Environment.ProcessPath is not { } executable ||
                !string.Equals(Path.GetFileName(executable), "LimitsXplat.exe", StringComparison.OrdinalIgnoreCase)) return null;
            return new WindowsLoginItem(executable);
        }

        [SupportedOSPlatform("windows")]
        public bool? IsEnabled
        {
            get
            {
                try
                {
                    using var key = Registry.CurrentUser.OpenSubKey(RunKey);
                    using var approval = Registry.CurrentUser.OpenSubKey(ApprovedKey);
                    return !DisabledByExplorer(approval?.GetValue(ValueName)) && string.Equals(key?.GetValue(ValueName) as string, command, StringComparison.OrdinalIgnoreCase);
                }
                catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException) { return null; }
            }
        }

        [SupportedOSPlatform("windows")]
        public string Toggle()
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
                if (key == null) return "Ключ автозапуска недоступен для записи.";
                if (IsEnabled == true)
                    key.DeleteValue(ValueName, throwOnMissingValue: false);
                else
                {
                    if (command.Length > 260) return "Windows допускает команду автозапуска длиной до 260 символов.";
                    key.SetValue(ValueName, command, RegistryValueKind.String);
                    using var approval = Registry.CurrentUser.OpenSubKey(ApprovedKey, writable: true);
                    if (DisabledByExplorer(approval?.GetValue(ValueName))) approval.DeleteValue(ValueName, false);
                }
                return null;
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
            {
                return "Windows не удалось изменить автозапуск для этой учётной записи.";
            }
        }
    }
}
