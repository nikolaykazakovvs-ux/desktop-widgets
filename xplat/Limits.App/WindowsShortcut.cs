using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Win32.Input;

namespace DesktopWidgets.Limits.App
{
    internal sealed class WindowsShortcut : IDisposable
    {
        const int Id = 0x4c58;
        internal nint Handle { get; }
        readonly Window window;
        readonly Action toggle;

        WindowsShortcut(Window window, nint hwnd, Action toggle)
        {
            this.window = window;
            Handle = hwnd;
            this.toggle = toggle;
            Win32Properties.AddWndProcHookCallback(window, OnMessage);
        }

        public static WindowsShortcut Register(string spec, Action toggle, out string error)
        {
            error = null;
            if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(spec)) return null;
            error = $"Некорректная горячая клавиша: {spec}";
            uint modifiers = 0;
            int key = 0;
            foreach (string raw in spec.Split('+'))
            {
                var part = raw.Trim();
                switch (part.ToLowerInvariant())
                {
                    case "ctrl": case "control": modifiers |= 2; break;
                    case "alt": modifiers |= 1; break;
                    case "shift": modifiers |= 4; break;
                    case "win": case "windows": modifiers |= 8; break;
                    default:
                        if (key != 0) return null;
                        if (part.Length == 1 && char.IsAsciiLetterOrDigit(part[0])) key = char.ToUpperInvariant(part[0]);
                        else if (Enum.TryParse<Key>(part, true, out var parsed) && !int.TryParse(part, out _))
                            key = KeyInterop.VirtualKeyFromKey(parsed);
                        if (key == 0) return null;
                        break;
                }
            }
            if (modifiers == 0 || key == 0) return null;
            var window = new Window { ShowActivated = false, ShowInTaskbar = false };
            var handle = window.TryGetPlatformHandle()?.Handle ?? 0;
            if (handle == 0 || !RegisterHotKey(handle, Id, modifiers | 0x4000, (uint)key))
            {
                int code = Marshal.GetLastWin32Error();
                error = code == 1409 ? $"Горячая клавиша {spec} занята" : $"Не удалось зарегистрировать {spec} (Win32 {code})";
                window.Close();
                return null;
            }
            error = null;
            return new WindowsShortcut(window, handle, toggle);
        }

        nint OnMessage(nint hwnd, uint message, nint wParam, nint lParam, ref bool handled)
        {
            if (message == 0x0312 && wParam == Id) { handled = true; toggle(); }
            return 0;
        }

        public void Dispose()
        {
            Win32Properties.RemoveWndProcHookCallback(window, OnMessage);
            UnregisterHotKey(Handle, Id);
            window.Close();
        }

        [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(nint window, int id);
    }
}
