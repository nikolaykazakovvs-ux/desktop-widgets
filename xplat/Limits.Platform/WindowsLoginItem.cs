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
        internal interface IRegistration
        {
            object Read(string path);
            void Set(string path, string value);
            void Remove(string path);
        }

        [SupportedOSPlatform("windows")]
        sealed class Registration : IRegistration
        {
            public object Read(string path)
            {
                using var key = Registry.CurrentUser.OpenSubKey(path);
                return key?.GetValue(ValueName);
            }
            public void Set(string path, string value)
            {
                using var key = Registry.CurrentUser.CreateSubKey(path, writable: true);
                if (key == null) throw new IOException();
                key.SetValue(ValueName, value, RegistryValueKind.String);
            }
            public void Remove(string path)
            {
                using var key = Registry.CurrentUser.OpenSubKey(path, writable: true);
                key?.DeleteValue(ValueName, false);
            }
        }

        readonly IRegistration registration;

        internal WindowsLoginItem(string executable, IRegistration registration)
        {
            this.registration = registration;
            command = "\"" + executable + "\"";
        }

        public static WindowsLoginItem ForCurrentApp()
        {
            if (!OperatingSystem.IsWindows() || Environment.ProcessPath is not { } executable ||
                !string.Equals(Path.GetFileName(executable), "LimitsXplat.exe", StringComparison.OrdinalIgnoreCase)) return null;
            return new WindowsLoginItem(executable, new Registration());
        }

        public bool? IsEnabled
        {
            get
            {
                try
                {
                    return !DisabledByExplorer(registration.Read(ApprovedKey)) &&
                        string.Equals(registration.Read(RunKey) as string, command, StringComparison.OrdinalIgnoreCase);
                }
                catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException) { return null; }
            }
        }

        public string Toggle()
        {
            try
            {
                if (IsEnabled == true)
                    registration.Remove(RunKey);
                else
                {
                    if (command.Length > 260) return "Windows допускает команду автозапуска длиной до 260 символов.";
                    registration.Set(RunKey, command);
                    if (DisabledByExplorer(registration.Read(ApprovedKey))) registration.Remove(ApprovedKey);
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
