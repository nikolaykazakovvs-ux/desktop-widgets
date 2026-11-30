using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;

namespace DesktopWidgets.Limits.Platform
{
    public sealed class WindowsTrayHover : IDisposable
    {
        // Avalonia.Win32 12.1.5 registers this application's single TrayIcon with uID=1 on its
        // hidden Win32Platform window (TrayIconImpl.UpdateIcon). Shell32 supplies actual screen pixels.
        const uint IconId = 1;
        const uint TrayMouse = 0x0400 + 1024; // Avalonia.Win32 CustomWindowsMessage.WM_TRAYMOUSE
        readonly SubclassProc callback;
        readonly Action dismiss;
        readonly Func<Rectangle?> rectangleOverride;
        readonly Action<nint> openMenu;
        nint owner;
        long lastDiscovery = -2000;
        Rectangle witnessed;

        public WindowsTrayHover(Action dismiss, Action<nint> openMenu, Func<Rectangle?> rectangleOverride = null)
        {
            this.dismiss = dismiss;
            this.rectangleOverride = rectangleOverride;
            this.openMenu = openMenu;
            callback = OnMessage;
            FindOwner();
        }

        public nint Owner => owner;
        public int IconMoveCount { get; private set; }

        public bool TrySample(out Rectangle tray, out Point cursor)
        {
            tray = default;
            cursor = default;
            if (!OperatingSystem.IsWindows() || !GetCursorPos(out var point)) return false;
            cursor = new Point(point.X, point.Y);
            tray = IconAt(cursor);
            return true;
        }

        public Rectangle IconAt(Point cursor)
        {
            // The shell can return the overflow *button* for a hidden icon. Explorer
            // only sends WM_MOUSEMOVE to our owner when the pointer actually enters our icon.
            if (!TryShellRectangle(out var rectangle) || !rectangle.Contains(cursor) || witnessed != rectangle)
                witnessed = default;
            return witnessed;
        }

        public bool TryShellRectangle(out Rectangle rectangle)
        {
            FindOwner();
            rectangle = default;
            return owner != 0 && TryRectangle(owner, out rectangle);
        }

        void FindOwner()
        {
            if (owner != 0) return;
            long now = Environment.TickCount64;
            if (now - lastDiscovery < 2000) return;
            lastDiscovery = now;
            // Only this process's UI thread windows are considered. No Explorer hooks or global input hooks.
            var name = new StringBuilder(96);
            EnumThreadWindows(GetCurrentThreadId(), (handle, _) =>
            {
                // The message window exists even before Explorer publishes an icon rectangle.
                if (GetClassName(handle, name, name.Capacity) == 0 ||
                    !name.ToString().StartsWith("AvaloniaMessageWindow ", StringComparison.Ordinal)) return true;
                if (!SetWindowSubclass(handle, callback, 1, 0)) return true;
                owner = handle;
                return false;
            }, 0);
        }

        nint OnMessage(nint hwnd, uint message, nint wParam, nint lParam, nuint id, nuint data)
        {
            if (message == TrayMouse && wParam == IconId)
            {
                switch ((int)lParam)
                {
                    case 0x0200: // WM_MOUSEMOVE from our icon, never the chevron
                        IconMoveCount++;
                        TryRectangle(hwnd, out witnessed);
                        break;
                    case 0x0204: // WM_RBUTTONDOWN
                        dismiss();
                        break;
                    case 0x0205: // WM_RBUTTONUP
                        dismiss();
                        openMenu(hwnd);
                        return 0;
                }
            }
            return DefSubclassProc(hwnd, message, wParam, lParam);
        }

        public void Dispose()
        {
            if (owner != 0) RemoveWindowSubclass(owner, callback, 1);
            owner = 0;
        }

        bool TryRectangle(nint handle, out Rectangle rectangle)
        {
            if (rectangleOverride?.Invoke() is { } fixture)
            {
                rectangle = fixture;
                return !rectangle.IsEmpty;
            }
            var id = new NotifyIconIdentifier { Size = (uint)Marshal.SizeOf<NotifyIconIdentifier>(), Window = handle, Id = IconId };
            if (Shell_NotifyIconGetRect(ref id, out var position) == 0 && position.Right > position.Left && position.Bottom > position.Top)
            {
                rectangle = Rectangle.FromLTRB(position.Left, position.Top, position.Right, position.Bottom);
                return true;
            }
            rectangle = default;
            return false;
        }

        delegate nint SubclassProc(nint hwnd, uint message, nint wParam, nint lParam, nuint id, nuint data);
        [DllImport("comctl32.dll")] static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);
        [DllImport("comctl32.dll")] static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc proc, nuint id);
        [DllImport("comctl32.dll")] static extern nint DefSubclassProc(nint hwnd, uint message, nint wParam, nint lParam);

        [StructLayout(LayoutKind.Sequential)]
        struct NotifyIconIdentifier { public uint Size; public nint Window; public uint Id; public Guid Guid; }
        [StructLayout(LayoutKind.Sequential)] struct ScreenRect { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] struct CursorPoint { public int X, Y; }
        delegate bool EnumWindowsCallback(nint handle, nint state);
        [DllImport("shell32.dll")] static extern int Shell_NotifyIconGetRect(ref NotifyIconIdentifier id, out ScreenRect rectangle);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(nint hwnd, StringBuilder name, int length);
        [DllImport("user32.dll")] static extern bool GetCursorPos(out CursorPoint point);
        [DllImport("user32.dll")] static extern bool EnumThreadWindows(uint thread, EnumWindowsCallback callback, nint state);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    }
}
