using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia.VisualTree;
using DesktopWidgets.Limits.Core;
using DesktopWidgets.Limits.Menu;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;

namespace DesktopWidgets.Limits.App
{
    static partial class SelfTest
    {
        static async Task<int> LaunchProbe(Options options, string config, string telemetry, string output, string import = null)
        {
            var start = new ProcessStartInfo(Environment.ProcessPath) { UseShellExecute = false, CreateNoWindow = true };
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "LimitsXplat.dll"));
            foreach (string arg in new[] { "--selftest", output, "--config-dir", config, "--telemetry-dir", telemetry,
                "--fixture-usage", options.FixtureUsage }) start.ArgumentList.Add(arg);
            if (import != null)
            {
                start.ArgumentList.Add("--import-wpf-settings");
                start.ArgumentList.Add(import);
            }
            start.Environment["LIMITS_SELFTEST_PLACEMENT_PROBE"] = "1";
            using var child = Process.Start(start);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await child.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
                throw new TimeoutException("Widget placement probe timed out.");
            }
            return child.ExitCode;
        }

        // Only used on a dedicated CI input desktop: a genuine native menu takes foreground.
        static async Task<(bool Closed, int Color)> CheckMenuEscape(App app)
        {
            nint owner = app.WindowsHover.Owner;
            uint thread = GetWindowThreadProcessId(owner, out _);
            if (thread == 0) return (false, -1);
            if (!app.WindowsHover.TryShellRectangle(out var anchor))
            {
                var work = app.Card.Screens.Primary.WorkingArea;
                anchor = new System.Drawing.Rectangle(work.X + 60, work.Y, 24, 24);
            }
            app.ShowPreview(anchor);
            nint preview = app.VisiblePreview.TryGetPlatformHandle().Handle;
            bool InMenu()
            {
                var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
                return GetGUIThreadInfo(thread, ref info) && (info.Flags & 4) != 0 && info.MenuOwner == owner;
            }
            int color = -1;
            var watch = Task.Run(async () =>
            {
                if (!await WaitFor(InMenu, 2500))
                {
                    PostMessage(owner, 0x001f, 0, 0); // WM_CANCELMODE releases a failed probe
                    return false;
                }
                // The modal loop can start before the popup has painted its first frame.
                await WaitFor(() => (color = MenuBackground(thread)) >= 0, 1500);
                bool dismissed = !IsWindowVisible(preview);
                PostMessage(owner, 0x0100, 0x1b, 0); // WM_KEYDOWN/VK_ESCAPE, scoped to this menu
                if (await WaitFor(() => !InMenu(), 1500)) return dismissed;
                PostMessage(owner, 0x001f, 0, 0);
                return false;
            });
            PostMessage(owner, 0x0800, 1, 0x0205);
            bool closed = await watch && app.VisiblePreview == null;
            return (closed, color);
        }

        static nint VisibleMenuPopup(uint thread)
        {
            nint popup = 0;
            while ((popup = FindWindowEx(0, popup, "#32768", null)) != 0)
                if (GetWindowThreadProcessId(popup, out _) == thread && IsWindowVisible(popup)) return popup;
            return 0;
        }

        // Read and select the first item in the actual TrackPopupMenuEx modal loop.
        static async Task<(string Label, bool Applied)> SelectFirstTrayItem(App app, bool expectVisible)
        {
            nint owner = app.WindowsHover.Owner;
            uint thread = GetWindowThreadProcessId(owner, out _);
            string label = null;
            var selection = Task.Run(async () =>
            {
                try
                {
                    nint popup = 0;
                    if (!await WaitFor(() => (popup = VisibleMenuPopup(thread)) != 0, 2500) ||
                        SendMessageTimeout(popup, 0x01e1, 0, 0, 2, 700, out var menu) == 0 || menu == 0)
                        return false; // MN_GETHMENU
                    var text = new StringBuilder(128);
                    const uint byPosition = 0x400;
                    if (GetMenuString(menu, 0, text, text.Capacity, byPosition) == 0) return false;
                    label = text.ToString();
                    await Task.Delay(500); // Let the deactivation grace expire while the menu is open.
                    bool Highlighted()
                    {
                        uint state = GetMenuState(menu, 0, byPosition);
                        return state != uint.MaxValue && (state & 0x80) != 0;
                    }
                    if (!Highlighted() && (!PostMessage(owner, 0x0100, 0x28, 0x00500001) || !await WaitFor(Highlighted, 800)))
                        return false; // VK_DOWN
                    return PostMessage(owner, 0x0100, 0x0d, 0x001c0001) && await WaitFor(() => VisibleMenuPopup(thread) == 0, 1500);
                }
                finally { PostMessage(owner, 0x001f, 0, 0); } // Release a stuck menu on probe failure.
            });
            PostMessage(owner, 0x0800, 1, 0x0205);
            bool applied = await selection && app.Card.IsVisible == expectVisible && app.State.Hidden == !expectVisible;
            return (label, applied);
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetMenuString(nint menu, uint item, StringBuilder text, int size, uint flags);
        [DllImport("user32.dll")] static extern uint GetMenuState(nint menu, uint item, uint flags);

        // WM_PRINT into our own DC works on the private desktop too. Sample the menu
        // gutter between the glyphs. Only inspect the popup on the widget's UI thread.
        static int MenuBackground(uint thread)
        {
            nint popup = VisibleMenuPopup(thread);
            if (popup != 0)
            {
                nint dc = CreateCompatibleDC(0);
                nint bitmap = CreateBitmap(120, 48, 1, 32, 0);
                nint old = SelectObject(dc, bitmap);
                try
                {
                    const int x = 90, y = 5;
                    SetPixel(dc, x, y, 0xff00ff);
                    if (SendMessageTimeout(popup, 0x317, dc, 0x1e, 2, 700, out _) == 0) return -1;
                    int color = GetPixel(dc, x, y);
                    return color == 0xff00ff ? -1 : color;
                }
                finally { SelectObject(dc, old); DeleteObject(bitmap); DeleteDC(dc); }
            }
            return -1;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint FindWindowEx(nint parent, nint after, string cls, string title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint SendMessageTimeout(nint hwnd, uint msg, nint wParam, nint lParam, uint flags, uint timeout, out nint result);
        [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
        [DllImport("gdi32.dll")] static extern nint CreateBitmap(int width, int height, uint planes, uint bits, nint data);
        [DllImport("gdi32.dll")] static extern nint SelectObject(nint dc, nint obj);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);
        [DllImport("gdi32.dll")] static extern int GetPixel(nint dc, int x, int y);
        [DllImport("gdi32.dll")] static extern int SetPixel(nint dc, int x, int y, int color);

        static async Task CheckNativeMenus(App app, Action<string, bool, object> check)
        {
            var original = app.RequestedThemeVariant;
            try
            {
                var card = app.Card;
                bool topmost = card.Topmost;
                try
                {
                    card.SetTopmost(false);
                    nint handle = card.TryGetPlatformHandle().Handle;
                    // Address the widget only. Deactivation immediately before opening the
                    // menu gives it a Hide action that must survive the modal delay.
                    PostMessage(handle, 0x0006, 1, 0); // WM_ACTIVATE/WA_ACTIVE
                    PostMessage(handle, 0x0006, 0, 0); // WM_ACTIVATE/WA_INACTIVE
                    var hide = await SelectFirstTrayItem(app, false);
                    var show = await SelectFirstTrayItem(app, true);
                    check("windows_native_tray_menu_matches_label", hide.Label == "Скрыть виджет" && hide.Applied &&
                        show.Label == "Показать виджет" && show.Applied, $"hide={hide}, show={show}");
                }
                finally
                {
                    card.SetTopmost(topmost);
                    if (!card.IsVisible) app.ShowCard();
                }
                app.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light;
                var light = await CheckMenuEscape(app);
                app.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
                var dark = await CheckMenuEscape(app);
                app.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Default;
                bool systemDark = app.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
                var system = await CheckMenuEscape(app);
                check("windows_tray_escape", light.Closed && dark.Closed && system.Closed, null);
                bool supported;
                using (var probe = WindowsMenuTheme.Apply(true)) supported = probe != null;
                check("windows_tray_theme", light.Color >= 0 && dark.Color >= 0 && system.Color == (systemDark ? dark.Color : light.Color) &&
                    (light.Color & 255) > 140 &&
                    (supported ? (dark.Color & 255) < 120 : dark.Color == light.Color),
                    $"light={light.Color:X6}, dark={dark.Color:X6}, system={system.Color:X6}, systemDark={systemDark}, dark menu API={supported}");
            }
            finally { app.RequestedThemeVariant = original; }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct GuiThreadInfo
        {
            public int Size, Flags;
            public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
            public int Left, Top, Right, Bottom;
        }
        [DllImport("user32.dll")] static extern bool IsWindowVisible(nint hwnd);
        [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);

        [DllImport("user32.dll")] static extern nint GetForegroundWindow();

        static async Task RecordShortcutProbe(App app, string output)
        {
            string result;
            if (app.ShortcutHandle != 0)
            {
                bool distinct = app.ShortcutHandle != app.Card.TryGetPlatformHandle().Handle;
                bool posted = PostMessage(app.ShortcutHandle, 0x0312, 0x4c58, 0);
                bool hidden = await WaitFor(() => !app.Card.IsVisible && app.State.Hidden, 1500);
                bool shown = hidden && PostMessage(app.ShortcutHandle, 0x0312, 0x4c58, 0) &&
                    await WaitFor(() => app.Card.IsVisible && !app.State.Hidden, 1500);
                result = distinct && posted && shown ? "handled" : "not handled";
            }
            else
            {
                var reason = app.ShortcutError;
                bool visible = reason?.Contains(app.State.Hotkey) == true && app.Tray.Menu.Items.OfType<NativeMenuItem>()
                    .Any(item => !item.IsEnabled && item.Header == reason);
                result = visible ? "menu: " + reason : "missing registration or reason";
            }
            File.WriteAllText(Path.Combine(output, "shortcut.txt"), result);
        }

        static void CheckFeedViewport(App app, PixelPoint position, int height, Action<string, bool, object> check)
        {
            var view = new StateStore(app.State) { Left = position.X, Top = position.Y };
            view.SetLayout(WidgetLayout.Feed);
            var providers = new[] { ServiceConfig.CodexDefaults(), ServiceConfig.AntigravityDefaults(),
                ServiceConfig.ClaudeDefaults(), ServiceConfig.KimiDefaults() };
            var feed = new CardWindow(view, providers, new WidgetHeader());
            try
            {
                foreach (var provider in providers)
                {
                    var sample = new ServiceSnapshot { Id = provider.Id, Title = provider.Title };
                    for (int i = 0; i < 18; i++) sample.Notes.Add("Fixture row " + i);
                    feed.Render(sample);
                }
                feed.ShowPlaced();
                feed.UpdateLayout();
                var scroll = feed.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Content is StackPanel);
                scroll.ScrollToEnd();
                feed.UpdateLayout();
                check("feed_scrolls_on_target_monitor", feed.PixelBounds().H <= height &&
                    scroll.Extent.Height > scroll.Viewport.Height && scroll.Offset.Y > 0,
                    $"window {feed.PixelBounds().H}px, work {height}px, viewport {scroll.Viewport.Height}, extent {scroll.Extent.Height}");
            }
            finally { feed.Close(); }
        }

        static async Task CheckInputRegion(CardWindow card, Action<string, bool, object> check)
        {
            var visual = Avalonia.Rendering.Composition.ElementComposition.GetElementVisual(card);
            using var bitmap = await visual.Compositor.CreateCompositionVisualSnapshot(visual, card.RenderScaling);
            using var readable = WindowsWindowRegion.ReadablePixels(bitmap);
            CheckAlphaMask(card, readable, check);
        }

        static unsafe void CheckAlphaMask(CardWindow card, Avalonia.Media.Imaging.Bitmap bitmap, Action<string, bool, object> check)
        {
            double scale = card.RenderScaling;
            var size = bitmap.PixelSize;
            byte[] pixels = new byte[size.Width * size.Height * 4];
            fixed (byte* ptr = pixels) bitmap.CopyPixels(default, (nint)ptr, pixels.Length, size.Width * 4);
            nint region = CreateRectRgn(0, 0, 0, 0);
            try
            {
                int mismatch = 0, transparent = 0, shadow = 0;
                bool applied = GetWindowRgn(card.TryGetPlatformHandle().Handle, region) > 0;
                for (int y = 0; y < size.Height; y++)
                for (int x = 0; x < size.Width; x++)
                {
                    byte alpha = pixels[4 * (y * size.Width + x) + 3];
                    if (alpha == 0) transparent++;
                    if (x < 14 * scale && alpha > 0 && alpha < 128) shadow++;
                    if ((alpha > 0) != PtInRegion(region, x, y)) mismatch++;
                }
                check("transparent_margins", applied && transparent > 0 && shadow > 0 && mismatch == 0,
                    $"transparent={transparent}, outer shadow={shadow}, mask mismatches={mismatch}");
            }
            finally { DeleteObject(region); }
        }

        [DllImport("gdi32.dll")] static extern nint CreateRectRgn(int left, int top, int right, int bottom);
        [DllImport("user32.dll")] static extern int GetWindowRgn(nint hwnd, nint region);
        [DllImport("gdi32.dll")] static extern bool PtInRegion(nint region, int x, int y);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);

        static async Task CheckMenuAction(App app, Action<string, bool, object> check)
        {
            app.SyncTray();
            var item = (NativeMenuItem)app.Tray.Menu.Items[0];
            bool hide = item.Header == "Скрыть виджет";
            app.Card.SetTopmost(false);
            await Task.Delay(450);
            app.SyncTray(); // A late state update must not reverse the old item's action.
            ((INativeMenuItemExporterEventsImplBridge)item).RaiseClicked();
            hide &= !app.Card.IsVisible;
            app.SyncTray();
            item = (NativeMenuItem)app.Tray.Menu.Items[0];
            bool show = item.Header == "Показать виджет";
            ((INativeMenuItemExporterEventsImplBridge)item).RaiseClicked();
            check("tray_menu_matches_label", hide && show && app.Card.IsVisible, null);
            app.Card.SetTopmost(true);
        }

        static async Task CheckWindowsLifecycle(App app, Options options, Action<string, bool, object> check)
        {
            var card = app.Card;
            var handle = card.TryGetPlatformHandle().Handle;
            PostMessage(handle, 0x0010, 0, 0); // WM_CLOSE, the same close request as Alt+F4
            bool hidden = await WaitFor(() => !card.IsVisible, 2000);
            check("wm_close_hides", hidden && card.TryGetPlatformHandle()?.Handle == handle && app.State.Hidden, null);

            string probe = Directory.CreateDirectory(Path.Combine(options.SelfTestDir, "instance-" + Guid.NewGuid().ToString("N"))).FullName;
            int refused = await LaunchProbe(options, app.Controller.Paths.ConfigDirectory, app.Controller.Paths.TelemetryDirectory, probe, probe);
            check("second_instance_import_refused", refused == 2 && !card.IsVisible &&
                File.ReadAllText(Path.Combine(app.Controller.Paths.ConfigDirectory, "widget.log")).Contains("Импорт настроек отменён"), refused);
            int second = await LaunchProbe(options, app.Controller.Paths.ConfigDirectory, app.Controller.Paths.TelemetryDirectory, probe);
            check("second_instance_shows", second == 0 && await WaitFor(() => card.IsVisible, 3000) &&
                card.TryGetPlatformHandle()?.Handle == handle && !app.State.Hidden && !File.Exists(Path.Combine(probe, "position.txt")), second);

            card.SetTopmost(false);
            app.ToggleCard();
            check("raise_inactive_unpinned_card", card.IsVisible && !app.State.Hidden, null);
            card.SetTopmost(true);
            var screen = card.Screens.All.FirstOrDefault(s => !s.IsPrimary) ?? card.Screens.Primary;
            var area = screen.WorkingArea;
            // The placement margin fits both startup and refreshed content at this screen's DPI.
            var expected = new PixelPoint(area.X + 8, area.Y + 8);
            card.Position = expected;
            await Task.Delay(400);
            var config = Path.Combine(options.SelfTestDir, "restart-profile");
            Directory.CreateDirectory(config);
            File.Copy(app.State.ConfigPath, Path.Combine(config, "state.json"), true);
            string copiedState = Path.Combine(config, "state.json");
            var data = Json.Obj(Json.Parse(File.ReadAllText(copiedState)));
            const string chord = "Ctrl+Alt+Shift+F24";
            data["hotkey"] = chord;
            File.WriteAllText(copiedState, Json.Serialize(data, true));
            string telemetry = Path.Combine(options.SelfTestDir, "restart-telemetry");
            int restarted;
            using (var blocker = WindowsShortcut.Register(chord, () => { }, out var error))
            {
                restarted = await LaunchProbe(options, config, telemetry, probe);
                string reason = File.ReadAllText(Path.Combine(probe, "shortcut.txt"));
                check("hotkey_conflict_reported", blocker != null && restarted == 0 && reason.StartsWith("menu: ") &&
                    reason.Contains(chord) && reason.Contains("занята"), error ?? reason);
            }
            var actual = File.ReadAllText(Path.Combine(probe, "position.txt"));
            var saved = new StateStore(config);
            check("placement_restart", restarted == 0 && actual == expected.ToString() &&
                saved.Left == expected.X && saved.Top == expected.Y, $"expected {expected}, restarted {actual}");
            File.Delete(Path.Combine(probe, "shortcut.txt"));
            int free = await LaunchProbe(options, config, telemetry, probe);
            check("hotkey_service_window", free == 0 && File.ReadAllText(Path.Combine(probe, "shortcut.txt")) == "handled", free);
            CheckFeedViewport(app, expected, area.Height, check);
            await CheckMenuAction(app, check);
            await Task.Delay(150);
            await CheckInputRegion(card, check);
            check("height_by_monitor", card.MaxHeight <= area.Height / screen.Scaling &&
                card.PixelBounds().H <= area.Height, $"max DIP {card.MaxHeight}, work px {area.Height}, scale {screen.Scaling}");
        }
    }
}
