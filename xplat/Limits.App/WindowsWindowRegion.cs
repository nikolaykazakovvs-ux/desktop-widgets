using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.Rendering.Composition;

namespace DesktopWidgets.Limits.App
{
    // SetWindowRgn affects both input and composition. Keep every nonzero alpha run,
    // including antialiased edges, shadows, the moving card and the scrollbar.
    internal sealed class WindowsWindowRegion
    {
        readonly Window window;
        bool pending, dirty;
        int[] previous = [];
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Window, WindowsWindowRegion> attached = new();

        static WindowsWindowRegion()
        {
            // Scrolling, fading and dragging can change coverage without a layout pass.
            Visual.OpacityProperty.Changed.AddClassHandler<Visual>(Changed);
            Visual.RenderTransformProperty.Changed.AddClassHandler<Visual>(Changed);
            Border.BoxShadowProperty.Changed.AddClassHandler<Border>(Changed);
            ScrollViewer.OffsetProperty.Changed.AddClassHandler<ScrollViewer>(Changed);
        }

        static void Changed(Visual visual, AvaloniaPropertyChangedEventArgs args)
        {
            if (TopLevel.GetTopLevel(visual) is Window w && attached.TryGetValue(w, out var mask)) mask.Schedule();
        }

        public static void Attach(Window window) => attached.Add(window, new WindowsWindowRegion(window));

        WindowsWindowRegion(Window window)
        {
            this.window = window;
            window.LayoutUpdated += (_, _) => Schedule();
            window.Opened += (_, _) => Schedule();
            window.ScalingChanged += (_, _) => Schedule();
            window.PropertyChanged += (_, e) => { if (e.Property == Visual.IsVisibleProperty) Schedule(); };
        }

        void Schedule()
        {
            if (!window.IsVisible) return;
            dirty = true;
            if (pending) return;
            pending = true;
            Dispatcher.UIThread.Post(Update, DispatcherPriority.Loaded);
        }

        async void Update()
        {
            dirty = false;
            try
            {
                if (!window.IsVisible || window.TryGetPlatformHandle()?.Handle is not { } hwnd || hwnd == 0) return;
                var visual = ElementComposition.GetElementVisual(window);
                var size = window.ClientSize;
                if (visual == null || size.Width <= 0 || size.Height <= 0) return;
                double scale = window.RenderScaling;
                // Read the compositor's own pixels: an independent software render rounds
                // some shadow and corner alpha values differently from the GPU surface.
                using var bitmap = await visual.Compositor.CreateCompositionVisualSnapshot(visual, scale);
                if (bitmap == null || !window.IsVisible || window.ClientSize != size || window.RenderScaling != scale ||
                    window.TryGetPlatformHandle()?.Handle != hwnd) return;
                using var readable = ReadablePixels(bitmap);
                int[] data = RegionData(readable);
                if (data.AsSpan().SequenceEqual(previous)) return;
                nint region = ExtCreateRegion(0, data.Length * sizeof(int), data);
                if (region == 0) return;
                if (SetWindowRgn(hwnd, region, true) != 0) previous = data; // Windows owns it now.
                else DeleteObject(region);
            }
            catch (OperationCanceledException) when (!window.IsVisible) { }
            finally
            {
                pending = false;
                if (dirty) Schedule();
            }
        }

        internal static RenderTargetBitmap ReadablePixels(Bitmap frame)
        {
            // GPU snapshots can be drawn but do not expose CopyPixels. Blit the finished
            // frame 1:1 into a readable bitmap, preserving its composited alpha.
            var target = new RenderTargetBitmap(frame.PixelSize, new Vector(96, 96));
            using var context = target.CreateDrawingContext();
            context.DrawImage(frame, new Rect(0, 0, frame.PixelSize.Width, frame.PixelSize.Height));
            return target;
        }

        static unsafe int[] RegionData(RenderTargetBitmap bitmap)
        {
            int width = bitmap.PixelSize.Width, height = bitmap.PixelSize.Height;
            int stride = checked(width * 4);
            int length = checked(stride * height);
            var pixels = System.Buffers.ArrayPool<byte>.Shared.Rent(length);
            try
            {
                // RGNDATAHEADER followed by non-overlapping RECTs sorted top-to-bottom, left-to-right.
                var data = new List<int>(8 + 4 * height) { 32, 1, 0, 0, 0, 0, width, height };
                fixed (byte* address = pixels) bitmap.CopyPixels(default, (nint)address, length, stride);
                for (int y = 0; y < height; y++)
                {
                    int row = y * stride + 3; // Skia BGRA/RGBA, alpha is byte 3 in both formats.
                    int x = 0;
                    while (x < width)
                    {
                        while (x < width && pixels[row + x * 4] == 0) x++;
                        int left = x;
                        while (x < width && pixels[row + x * 4] != 0) x++;
                        if (left < x)
                        {
                            data.Add(left); data.Add(y); data.Add(x); data.Add(y + 1);
                        }
                    }
                }
                data[2] = (data.Count - 8) / 4;
                data[3] = (data.Count - 8) * sizeof(int);
                return data.ToArray();
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(pixels); }
        }

        [DllImport("gdi32.dll")] static extern nint ExtCreateRegion(nint transform, int size, int[] data);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);
        [DllImport("user32.dll")] static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);
    }
}
