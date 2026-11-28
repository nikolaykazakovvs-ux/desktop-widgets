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
        readonly nint hwnd;
        readonly Window window;
        readonly Action toggle;

        WindowsShortcut(Window window, nint hwnd, Action toggle)
        {
            this.window = window;
            this.hwnd = hwnd;
            this.toggle = toggle;
            Win32Properties.AddWndProcHookCallback(window, OnMessage);
        }

        public static WindowsShortcut Register(Window window, string spec, Action toggle)
        {
            if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(spec)) return null;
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
            var handle = window.TryGetPlatformHandle()?.Handle ?? 0;
            return handle != 0 && modifiers != 0 && key != 0 && RegisterHotKey(handle, Id, modifiers | 0x4000, (uint)key)
                ? new WindowsShortcut(window, handle, toggle) : null;
        }

        nint OnMessage(nint hwnd, uint message, nint wParam, nint lParam, ref bool handled)
        {
            if (message == 0x0312 && wParam == Id) { handled = true; toggle(); }
            return 0;
        }

        public void Dispose()
        {
            Win32Properties.RemoveWndProcHookCallback(window, OnMessage);
            UnregisterHotKey(hwnd, Id);
        }

        [DllImport("user32.dll")] static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(nint window, int id);
    }
}
