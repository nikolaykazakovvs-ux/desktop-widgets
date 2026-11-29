using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;

namespace DesktopWidgets.Limits.App
{
    internal static class WindowsWindowRegion
    {
        // A native region also excludes the margins for windows owned by other threads/processes.
        // WM_NCHITTEST/HTTRANSPARENT alone only guarantees traversal within the same thread.
        public static void Attach(Window window, Func<(Rect Body, Rect Scrollbar)> bounds)
        {
            (nint Handle, PixelRect Body, PixelRect Scrollbar) applied = default;
            void Update()
            {
                if (!window.IsVisible || window.TryGetPlatformHandle()?.Handle is not { } hwnd || hwnd == 0) return;
                var (body, scrollbar) = bounds();
                if (body.Width <= 0 || body.Height <= 0) return;
                PixelRect Pixels(Rect dip)
                {
                    double scale = window.RenderScaling;
                    return new PixelRect(new PixelPoint((int)Math.Floor(dip.X * scale), (int)Math.Floor(dip.Y * scale)),
                        new PixelPoint((int)Math.Ceiling(dip.Right * scale), (int)Math.Ceiling(dip.Bottom * scale)));
                }
                var next = (hwnd, Pixels(body), Pixels(scrollbar));
                if (applied == next) return;
                nint region = Create(next.Item2);
                if (region == 0) return;
                if (scrollbar.Width > 0 && scrollbar.Height > 0)
                {
                    nint extra = Create(next.Item3);
                    if (extra != 0) { CombineRgn(region, region, extra, 2); DeleteObject(extra); } // RGN_OR
                }
                if (SetWindowRgn(hwnd, region, true) != 0) applied = next; // ownership transferred to Windows
                else DeleteObject(region);
            }
            window.LayoutUpdated += (_, _) => Update();
            window.Opened += (_, _) => Update();
            window.ScalingChanged += (_, _) => Update();
        }

        static nint Create(PixelRect rect) => CreateRectRgn(rect.X, rect.Y, rect.Right, rect.Bottom);
        [DllImport("gdi32.dll")] static extern nint CreateRectRgn(int left, int top, int right, int bottom);
        [DllImport("gdi32.dll")] static extern int CombineRgn(nint dest, nint a, nint b, int mode);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);
        [DllImport("user32.dll")] static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);
    }
}
