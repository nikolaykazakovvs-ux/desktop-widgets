using System;
using System.Drawing;
using System.Runtime.InteropServices;

namespace DesktopWidgets.Limits.Platform
{
    // Avalonia exposes clicks but no enter event for an NSStatusItem. Look exclusively
    // at our own AppKit windows on the UI thread. The point and rectangle use Avalonia's
    // top-down macOS desktop coordinates (points, including on Retina displays).
    public static class MacTrayHover
    {
        public const string Tooltip = "Лимиты нейросетей";

        const string StatusPrefix = Tooltip + " · ";

        internal static bool IsWidgetTooltip(string value) =>
            value == Tooltip || (value != null && value.StartsWith(StatusPrefix, StringComparison.Ordinal)
                && !value.AsSpan(StatusPrefix.Length).IsWhiteSpace());

        public static bool TrySample(out Rectangle tray, out Point cursor)
        {
            tray = default;
            cursor = default;
            if (!OperatingSystem.IsMacOS()) return false;
            var screens = Send(GetClass("NSScreen"), Select("screens"));
            if (Count(screens) == 0) return false;
            var primary = Frame(At(screens, 0));
            var position = Mouse(GetClass("NSEvent"), Select("mouseLocation"));
            double primaryTop = primary.Y + primary.Height;
            cursor = new Point((int)Math.Floor(position.X), (int)Math.Floor(primaryTop - position.Y));
            // A point away from the menu bar is still a valid sample for an open preview.
            bool nearBar = false;
            for (int i = 0; i < Count(screens); i++)
            {
                var screen = Frame(At(screens, i));
                var top = screen.Y + screen.Height;
                if (position.X >= screen.X && position.X < screen.X + screen.Width &&
                    position.Y >= top - 48 && position.Y <= top) { nearBar = true; break; }
            }
            if (!nearBar) return true;
            var app = Send(GetClass("NSApplication"), Select("sharedApplication"));
            var windows = Send(app, Select("windows"));
            var type = GetClass("NSStatusBarButton");
            for (int i = 0; i < Count(windows); i++)
            {
                var window = At(windows, i);
                var frame = Frame(window);
                if (frame.Width <= 0 || frame.Height <= 0 || frame.Height > 50 ||
                    position.X < frame.X || position.X >= frame.X + frame.Width ||
                    position.Y < frame.Y || position.Y > frame.Y + frame.Height ||
                    !Bool(window, Select("isVisible"))) continue;
                if (!ContainsTrayButton(Send(window, Select("contentView")), type)) continue;
                tray = Rectangle.FromLTRB((int)Math.Floor(frame.X), (int)Math.Floor(primaryTop - frame.Y - frame.Height),
                    (int)Math.Ceiling(frame.X + frame.Width), (int)Math.Ceiling(primaryTop - frame.Y));
                break;
            }
            return true;
        }

        static bool ContainsTrayButton(nint view, nint type)
        {
            if (view == 0) return false;
            if (Kind(view, Select("isKindOfClass:"), type))
            {
                var tooltip = Send(view, Select("toolTip"));
                return IsWidgetTooltip(Marshal.PtrToStringUTF8(Send(tooltip, Select("UTF8String"))));
            }
            var children = Send(view, Select("subviews"));
            for (int i = 0; i < Count(children); i++)
                if (ContainsTrayButton(At(children, i), type)) return true;
            return false;
        }

        static int Count(nint array) => (int)Send(array, Select("count"));
        static nint At(nint array, int i) => SendIndex(array, Select("objectAtIndex:"), i);
        static NativeRect Frame(nint obj)
        {
            if (RuntimeInformation.ProcessArchitecture != Architecture.X64) return GetRect(obj, Select("frame"));
            GetRectIntel(out var rect, obj, Select("frame"));
            return rect;
        }

        [StructLayout(LayoutKind.Sequential)] struct NativePoint { public double X, Y; }
        [StructLayout(LayoutKind.Sequential)] struct NativeRect { public double X, Y, Width, Height; }
        const string ObjC = "/usr/lib/libobjc.A.dylib";
        [DllImport(ObjC, EntryPoint = "objc_getClass")] static extern nint GetClass(string name);
        [DllImport(ObjC, EntryPoint = "sel_registerName")] static extern nint Select(string name);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern nint Send(nint target, nint selector);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern nint SendIndex(nint target, nint selector, nint index);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")][return: MarshalAs(UnmanagedType.I1)] static extern bool Bool(nint target, nint selector);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")][return: MarshalAs(UnmanagedType.I1)] static extern bool Kind(nint target, nint selector, nint type);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern NativePoint Mouse(nint target, nint selector);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern NativeRect GetRect(nint target, nint selector);
        [DllImport(ObjC, EntryPoint = "objc_msgSend_stret")] static extern void GetRectIntel(out NativeRect rect, nint target, nint selector);
    }
}
