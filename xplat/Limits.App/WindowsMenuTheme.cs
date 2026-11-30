using System;
using System.Runtime.InteropServices;

namespace DesktopWidgets.Limits.App
{
    // UxTheme ordinals 135/136 on Windows 10 1903+. On 1809 ordinal 135 has a different ABI.
    internal sealed class WindowsMenuTheme : IDisposable
    {
        const int ForceDark = 2, ForceLight = 3;
        readonly int previous;
        WindowsMenuTheme(int previous) => this.previous = previous;

        internal static WindowsMenuTheme Apply(bool dark)
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362)) return null;
            try
            {
                FlushMenuThemes(); // Resolve both exports before changing the process preference.
                var scope = new WindowsMenuTheme(SetPreferredAppMode(dark ? ForceDark : ForceLight));
                FlushMenuThemes();
                return scope;
            }
            catch (EntryPointNotFoundException) { return null; }
            catch (DllNotFoundException) { return null; }
        }

        public void Dispose()
        {
            SetPreferredAppMode(previous);
            FlushMenuThemes();
        }

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("uxtheme.dll", EntryPoint = "#135")] static extern int SetPreferredAppMode(int mode);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("uxtheme.dll", EntryPoint = "#136")] static extern void FlushMenuThemes();
    }
}
