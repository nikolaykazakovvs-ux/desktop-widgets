using System;
using System.Drawing;
using System.Runtime.InteropServices;

namespace DesktopWidgets.Limits.Platform
{
    public static class WindowsTrayHover
    {
        // Avalonia.Win32 12.1.5 registers this application's single TrayIcon with uID=1 on its
        // hidden Win32Platform window (TrayIconImpl.UpdateIcon). Shell32 supplies actual screen pixels.
        const uint IconId = 1;
        static nint owner;
        static long lastDiscovery = -2000;

        public static bool TrySample(out Rectangle tray, out Point cursor)
        {
            tray = default;
            cursor = default;
            if (!OperatingSystem.IsWindows() || !GetCursorPos(out var point)) return false;
            cursor = new Point(point.X, point.Y);
            if (owner != 0 && TryRectangle(owner, out tray)) return true;
            long now = Environment.TickCount64;
            if (now - lastDiscovery < 2000) return false;
            lastDiscovery = now;
            owner = 0;
            // Only this process's UI thread windows are considered. No Explorer hooks or global input hooks.
            Rectangle found = default;
            EnumThreadWindows(GetCurrentThreadId(), (handle, _) =>
            {
                if (!TryRectangle(handle, out found)) return true;
                owner = handle;
                return false;
            }, 0);
            tray = found;
            return owner != 0;
        }

        static bool TryRectangle(nint handle, out Rectangle rectangle)
        {
            var id = new NotifyIconIdentifier { Size = (uint)Marshal.SizeOf<NotifyIconIdentifier>(), Window = handle, Id = IconId };
            if (Shell_NotifyIconGetRect(ref id, out var position) == 0 && position.Right > position.Left && position.Bottom > position.Top)
            {
                rectangle = Rectangle.FromLTRB(position.Left, position.Top, position.Right, position.Bottom);
                return true;
            }
            rectangle = default;
            return false;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct NotifyIconIdentifier { public uint Size; public nint Window; public uint Id; public Guid Guid; }
        [StructLayout(LayoutKind.Sequential)] struct ScreenRect { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] struct CursorPoint { public int X, Y; }
        delegate bool EnumWindowsCallback(nint handle, nint state);
        [DllImport("shell32.dll")] static extern int Shell_NotifyIconGetRect(ref NotifyIconIdentifier id, out ScreenRect rectangle);
        [DllImport("user32.dll")] static extern bool GetCursorPos(out CursorPoint point);
        [DllImport("user32.dll")] static extern bool EnumThreadWindows(uint thread, EnumWindowsCallback callback, nint state);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    }
}
