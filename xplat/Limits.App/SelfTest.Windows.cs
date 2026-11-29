using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia.VisualTree;
using DesktopWidgets.Limits.Core;
using DesktopWidgets.Limits.Menu;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;

namespace DesktopWidgets.Limits.App
{
    static partial class SelfTest
    {
        static async Task<int> LaunchProbe(Options options, string config, string telemetry, string output)
        {
            var start = new ProcessStartInfo(Environment.ProcessPath) { UseShellExecute = false, CreateNoWindow = true };
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "LimitsXplat.dll"));
            foreach (string arg in new[] { "--selftest", output, "--config-dir", config, "--telemetry-dir", telemetry,
                "--fixture-usage", options.FixtureUsage }) start.ArgumentList.Add(arg);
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
        static async Task<bool> CheckMenuEscape(App app)
        {
            nint owner = app.WindowsHover.Owner;
            uint thread = GetWindowThreadProcessId(owner, out _);
            if (thread == 0) return false;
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
            var watch = Task.Run(async () =>
            {
                if (!await WaitFor(InMenu, 2500))
                {
                    PostMessage(owner, 0x001f, 0, 0); // WM_CANCELMODE releases a failed probe
                    return false;
                }
                bool dismissed = !IsWindowVisible(preview);
                PostMessage(owner, 0x0100, 0x1b, 0); // WM_KEYDOWN/VK_ESCAPE, scoped to this menu
                if (await WaitFor(() => !InMenu(), 1500)) return dismissed;
                PostMessage(owner, 0x001f, 0, 0);
                return false;
            });
            PostMessage(owner, 0x0800, 1, 0x0205);
            return await watch && app.VisiblePreview == null;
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

        static async Task CheckShortcut(nint card, Action<string, bool, object> check)
        {
            // Never send a global keystroke. Address the service HWND while the card is hidden.
            const string chord = "Ctrl+Alt+Shift+F24";
            bool received = false;
            using var shortcut = WindowsShortcut.Register(chord, () => received = true, out string error);
            if (shortcut == null) { check("hotkey_service_window", false, error); return; }
            using var conflict = WindowsShortcut.Register(chord, () => { }, out string conflictError);
            check("hotkey_conflict_reported", conflict == null && conflictError?.Contains(chord) == true, conflictError);
            check("hotkey_service_window", shortcut.Handle != card && PostMessage(shortcut.Handle, 0x0312, 0x4c58, 0) &&
                await WaitFor(() => received, 1000), null);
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

        static void CheckInputRegion(nint hwnd, int middle, Action<string, bool, object> check)
        {
            nint region = CreateRectRgn(0, 0, 0, 0);
            try
            {
                check("transparent_margins", GetWindowRgn(hwnd, region) > 0 &&
                    !PtInRegion(region, 1, 1) && PtInRegion(region, middle, 24), null);
            }
            finally { DeleteObject(region); }
        }

        [DllImport("gdi32.dll")] static extern nint CreateRectRgn(int left, int top, int right, int bottom);
        [DllImport("user32.dll")] static extern int GetWindowRgn(nint hwnd, nint region);
        [DllImport("gdi32.dll")] static extern bool PtInRegion(nint region, int x, int y);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);

        static async Task CheckWindowsLifecycle(App app, Options options, Action<string, bool, object> check)
        {
            var card = app.Card;
            var handle = card.TryGetPlatformHandle().Handle;
            PostMessage(handle, 0x0010, 0, 0); // WM_CLOSE, the same close request as Alt+F4
            bool hidden = await WaitFor(() => !card.IsVisible, 2000);
            check("wm_close_hides", hidden && card.TryGetPlatformHandle()?.Handle == handle && app.State.Hidden, null);

            await CheckShortcut(handle, check);
            string probe = Directory.CreateDirectory(Path.Combine(options.SelfTestDir, "instance-" + Guid.NewGuid().ToString("N"))).FullName;
            int second = await LaunchProbe(options, app.Controller.Paths.ConfigDirectory, app.Controller.Paths.TelemetryDirectory, probe);
            check("second_instance_shows", second == 0 && await WaitFor(() => card.IsVisible, 3000) &&
                card.TryGetPlatformHandle()?.Handle == handle && !app.State.Hidden && !File.Exists(Path.Combine(probe, "position.txt")), second);

            card.SetTopmost(false);
            app.ToggleCard();
            check("raise_inactive_unpinned_card", card.IsVisible && !app.State.Hidden, null);
            card.SetTopmost(true);
            var screen = card.Screens.All.FirstOrDefault(s => !s.IsPrimary) ?? card.Screens.Primary;
            var area = screen.WorkingArea;
            var expected = new PixelPoint(area.X + 32, area.Y + 40);
            card.Position = expected;
            await Task.Delay(400);
            var config = Path.Combine(options.SelfTestDir, "restart-profile");
            Directory.CreateDirectory(config);
            File.Copy(app.State.ConfigPath, Path.Combine(config, "state.json"), true);
            int restarted = await LaunchProbe(options, config, Path.Combine(options.SelfTestDir, "restart-telemetry"), probe);
            var actual = File.ReadAllText(Path.Combine(probe, "position.txt"));
            var saved = new StateStore(config);
            check("placement_restart", restarted == 0 && actual == expected.ToString() &&
                saved.Left == expected.X && saved.Top == expected.Y, $"expected {expected}, restarted {actual}");
            CheckFeedViewport(app, expected, area.Height, check);
            CheckInputRegion(handle, (int)(card.Bounds.Width * card.RenderScaling / 2), check);
            check("height_by_monitor", card.MaxHeight <= area.Height / screen.Scaling &&
                card.PixelBounds().H <= area.Height, $"max DIP {card.MaxHeight}, work px {area.Height}, scale {screen.Scaling}");
        }
    }
}
