using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DesktopWidgets.Limits.Core;
using DesktopWidgets.Limits.Platform;
using CoreRect = DesktopWidgets.Limits.Core.Rect;

namespace DesktopWidgets.Limits.App
{
    // Самопроверка в реальном окне: CLI, окно, трей, мониторы, телеметрия, память, сон/пробуждение.
    // Результат — report.json и card.png в каталоге --selftest. Сон проверяется снаружи (SIGSTOP/SIGCONT, см. xplat/scripts).
    static partial class SelfTest
    {
        public static int ExitCode;

        static Dictionary<string, object> Mem(string stage)
        {
            var m = ProcessMemory.Sample();
            return new Dictionary<string, object> { { "stage", stage }, { "working_set_mb", Math.Round(m.WorkingSetMb, 1) },
                { "private_mb", Math.Round(m.PrivateMb, 1) }, { "managed_heap_mb", Math.Round(m.ManagedMb, 1) } };
        }

        [DllImport("user32.dll")]
        static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")]
        static extern bool GetCursorPos(out System.Drawing.Point point);

        static async Task<bool> WaitFor(Func<bool> condition, int milliseconds)
        {
            var watch = Stopwatch.StartNew();
            do
            {
                if (condition()) return true;
                await Task.Delay(100);
            } while (watch.ElapsedMilliseconds < milliseconds);
            return condition();
        }

        // Opt-in only in the isolated Windows GUI self-test. Exercise the real tray poller,
        // including its exit grace period, and put the cursor back even if a check fails.
        static async Task<(string Status, string Detail)> CheckWindowsTrayPointer(App app, bool physical)
        {
            System.Drawing.Rectangle icon = default;
            if (!physical)
            {
                var area = app.Card.Screens.Primary.WorkingArea;
                icon = new System.Drawing.Rectangle(area.X + 40, area.Y, 24, 24);
                app.TestTrayRectangle = icon;
            }
            else if (!await WaitFor(() => app.WindowsHover.TryShellRectangle(out icon), 4500))
                return ("unavailable", "Shell_NotifyIconGetRect did not return an icon rectangle.");
            var center = new PixelPoint(icon.X + icon.Width / 2, icon.Y + icon.Height / 2);
            var screen = app.Card.Screens.ScreenFromPoint(center);
            System.Drawing.Point original = default;
            if (screen == null || !screen.Bounds.Contains(center) || (physical && !GetCursorPos(out original)))
                return ("unavailable", "The notification area or system cursor is outside the input desktop.");

            if (physical && await OverflowButtonReason(center) is { } overflow) return ("unavailable", overflow);

            var work = screen.WorkingArea;
            var corners = new[] { new PixelPoint(work.X + 3, work.Y + 3), new PixelPoint(work.Right - 4, work.Y + 3),
                new PixelPoint(work.X + 3, work.Bottom - 4), new PixelPoint(work.Right - 4, work.Bottom - 4) };
            PixelPoint away = corners.OrderByDescending(p => Math.Abs(p.X - center.X) + Math.Abs(p.Y - center.Y)).First();
            bool cursorWasMoved = false;
            bool Move(PixelPoint p)
            {
                if (!physical)
                {
                    app.TestCursor = new System.Drawing.Point(p.X, p.Y);
                    return true;
                }
                if (!SetCursorPos(p.X, p.Y)) return false;
                cursorWasMoved = true;
                return GetCursorPos(out var actual) && actual.X == p.X && actual.Y == p.Y;
            }
            var card = app.Card;
            var state = app.State;
            var before = (card.Position, card.IsVisible, state.Left, state.Top, state.Hidden, state.SelectedProvider, state.Layout);
            try
            {
                if (!Move(away)) return ("unavailable", "The runner does not allow positioning the desktop cursor.");
                await Task.Delay(900);
                if (app.VisiblePreview != null) return ("failed", "The preview stayed open away from the tray.");
                if (physical)
                {
                    // The physical cursor is over the desktop. Offer the poller a rectangle
                    // there, without any Explorer callback; this must never open the preview.
                    app.TestTrayRectangle = new System.Drawing.Rectangle(away.X - 2, away.Y - 2, 5, 5);
                    await Task.Delay(650);
                    app.TestTrayRectangle = null;
                    if (app.VisiblePreview != null) return ("failed", "A rectangle alone opened the preview under the physical cursor.");
                }
                else
                {
                    Move(center);
                    await Task.Delay(650);
                    if (app.VisiblePreview != null) return ("failed", "A rectangle without an icon callback opened the preview.");
                    // Replay Explorer's addressed move on this application's own tray window.
                    if (!PostMessage(app.WindowsHover.Owner, 0x0800, 1, 0x0200)) return ("failed", "Tray callback could not be posted.");
                }
                if (!Move(center)) return ("failed", "The cursor was available but did not reach the notification icon.");
                // Explorer may still be publishing the icon when we first enter its rectangle.
                // A second real move inside it requests fresh hit testing without faking its callback.
                if (physical && !await WaitFor(() => app.VisiblePreview != null, 900) && icon.Width > 2)
                {
                    if (!Move(new PixelPoint(center.X + 1, center.Y))) return ("failed", "Cannot move within the notification icon.");
                }
                if (!await WaitFor(() => app.VisiblePreview != null, 4000)) return ("failed", "Hovering the icon did not open the preview: " + icon);

                var preview = app.VisiblePreview;
                SaveScreenshot(preview, Path.Combine(Program.Options.SelfTestDir, "tray-preview.png"));
                var bounds = preview.PixelBounds();
                var inside = new PixelPoint(bounds.X + bounds.W / 2, bounds.Y + Math.Min(24, bounds.H / 2));
                if (icon.Contains(inside.X, inside.Y) || !Move(inside)) return ("failed", "The pointer could not enter the independent preview.");
                await Task.Delay(1100);
                if (app.VisiblePreview != preview || app.VisiblePreview.TryGetPlatformHandle()?.Handle == card.TryGetPlatformHandle()?.Handle)
                    return ("failed", "Moving into the preview did not keep its own window visible.");
                if (!PostMessage(app.WindowsHover.Owner, 0x0800, 1, 0x0204) ||
                    !await WaitFor(() => app.VisiblePreview == null, 1200))
                    return ("failed", "Addressed right-button-down left the preview open.");
                if (!Move(away)) return ("failed", "Cannot leave the icon.");
                await Task.Delay(350);
                if (!Move(center)) return ("failed", "Cannot reenter the icon.");
                if (!physical) PostMessage(app.WindowsHover.Owner, 0x0800, 1, 0x0200);
                if (!await WaitFor(() => app.VisiblePreview != null, 3000))
                    return ("failed", "Preview did not recover after right click.");
                if (!Move(away) || !await WaitFor(() => app.VisiblePreview == null, 4000))
                    return ("failed", "Leaving the preview did not dismiss it.");
                if (before != (card.Position, card.IsVisible, state.Left, state.Top, state.Hidden, state.SelectedProvider, state.Layout))
                    return ("failed", "Persistent desktop state changed during tray hover.");
                return ("passed", (physical ? "Desktop cursor. " : "Replayed icon callback and cursor coordinates. ") + "Icon " + icon + " → independent preview → right-click dismissal → reentry → leave; desktop state retained.");
            }
            finally
            {
                app.TestCursor = null;
                app.TestTrayRectangle = null;
                if (cursorWasMoved && !SetCursorPos(original.X, original.Y)) throw new IOException("Failed to restore the test cursor.");
            }
        }

        static async Task<string> OverflowButtonReason(PixelPoint center)
        {
            string script = Environment.GetEnvironmentVariable("LIMITS_SELFTEST_TRAY_TARGET_PROBE");
            if (string.IsNullOrEmpty(script)) return null;
            var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-File", script, center.X.ToString(), center.Y.ToString() })
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start);
            var output = process.StandardOutput.ReadToEndAsync();
            using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(6));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                return null; // An unidentified rectangle still requires the pointer test.
            }
            string detail = (await output).Trim();
            return process.ExitCode == 10 && detail.Length > 0 ? detail : null;
        }

        [DllImport("user32.dll")] static extern bool PostMessage(nint hwnd, uint message, nint wParam, nint lParam);

        static void SaveScreenshot(CardWindow window, string path)
        {
            var size = new PixelSize((int)Math.Ceiling(window.Bounds.Width), (int)Math.Ceiling(window.Bounds.Height));
            using var bitmap = new RenderTargetBitmap(size, new Vector(96, 96));
            bitmap.Render(window);
            bitmap.Save(path, PngBitmapEncoderOptions.Default);
        }

        public static async Task RunAsync(App app, Options o, IClassicDesktopStyleApplicationLifetime desktop)
        {
            var report = new Dictionary<string, object>();
            var checks = new List<object>();
            var memory = new List<object>();
            void Check(string name, bool pass, object detail) => checks.Add(new Dictionary<string, object> { { "name", name }, { "pass", pass }, { "detail", detail } });
            var total = Stopwatch.StartNew();
            try
            {
                Directory.CreateDirectory(o.SelfTestDir);
                report["os"] = Os.Current.ToString();
                report["os_description"] = System.Runtime.InteropServices.RuntimeInformation.OSDescription;
                report["arch"] = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString();
                report["dotnet"] = Environment.Version.ToString();
                report["pid"] = Environment.ProcessId;
                File.WriteAllText(Path.Combine(o.SelfTestDir, "pid"), Environment.ProcessId.ToString());
                await Task.Delay(1500);
                if (OperatingSystem.IsWindows() && o.FixtureUsage != null &&
                    Environment.GetEnvironmentVariable("LIMITS_SELFTEST_PLACEMENT_PROBE") == "1")
                {
                    File.WriteAllText(Path.Combine(o.SelfTestDir, "position.txt"), app.Card.Position.ToString());
                    await RecordShortcutProbe(app, o.SelfTestDir);
                    desktop.Shutdown();
                    return;
                }
                memory.Add(Mem("started"));

                // 1. Первый опрос каждого включённого CLI
                var deadline = DateTime.UtcNow.AddSeconds(90);
                var providers = app.Controller.Services.Select(service => service.Id).ToArray();
                while (providers.Any(id => app.Controller.Last(id) == null) && DateTime.UtcNow < deadline) await Task.Delay(250);
                foreach (string id in providers)
                {
                    var s = app.Controller.Last(id);
                    Check("cli_collect_" + id, s != null && (s.Status == SvcStatus.Ok || s.Status == SvcStatus.Fixture) && s.Bars.Any(b => b.Used.HasValue),
                        s == null ? "нет результата" : new Dictionary<string, object> { { "status", s.Status.ToString() }, { "status_text", s.StatusText },
                            { "observation_time", s.DataTime }, { "last_attempt", s.LastAttemptAt },
                            { "bars", s.Bars.Select(b => b.Label + " = " + (b.Used.HasValue ? b.Used.Value + "%" : "нет данных")).ToArray() } });
                }
                await Task.Delay(500);
                memory.Add(Mem("after_first_collect"));

                if (OperatingSystem.IsWindows()) Check("startup_without_activation",
                    !app.Card.ShowActivated && !app.StartupActivated && GetForegroundWindow() != app.Card.TryGetPlatformHandle().Handle,
                    $"ShowActivated={app.Card.ShowActivated}, activation observed={app.StartupActivated}");

                // 2. Окно
                var card = app.Card;
                Check("window_visible", card.IsVisible && card.Bounds.Height > 50, new Dictionary<string, object> { { "position", card.Position.ToString() },
                    { "size_dip", card.Bounds.Size.ToString() }, { "render_scaling", card.RenderScaling }, { "desktop_scaling", card.DesktopScaling }, { "topmost", card.Topmost },
                    { "decorations", card.WindowDecorations.ToString() } });
                card.SetTopmost(false); bool off = !card.Topmost; card.SetTopmost(true);
                Check("topmost_toggle", off && card.Topmost, null);

                // 3. Мониторы
                var (areas, primary) = card.WorkAreas();
                report["screens"] = card.Screens.All.Select(sc => new Dictionary<string, object> { { "bounds", sc.Bounds.ToString() },
                    { "working_area", sc.WorkingArea.ToString() }, { "scaling", sc.Scaling }, { "primary", sc.IsPrimary }, { "name", sc.DisplayName } }).ToArray();
                var placed = card.Place();
                bool InsideAny(CoreRect r) => areas.Any(a => r.X >= a.X && r.Y >= a.Y && r.Right <= a.Right && r.Bottom <= a.Bottom);
                Check("placement_initial", InsideAny(placed), placed.ToString());
                // Сохранённая позиция на отключённом мониторе: далеко справа от всех экранов.
                int farX = areas.Max(a => a.Right) + 2000, farY = areas.Max(a => a.Bottom) + 500;
                app.State.SavePosition(farX, farY);
                var restored = card.Place();
                await Task.Delay(300);
                var actual = new CoreRect(card.Position.X, card.Position.Y, placed.W, placed.H);
                Check("placement_disconnected_monitor", InsideAny(restored) && InsideAny(actual),
                    new Dictionary<string, object> { { "saved", farX + "," + farY }, { "restored", restored.ToString() }, { "actual", actual.ToString() } });
                // Позиция на «втором мониторе» слева от основного (отрицательные координаты) — сохраняется, пока он подключён.
                var virtualAreas = new List<CoreRect>(areas) { new CoreRect(areas[primary].X - 1920, areas[primary].Y, 1920, 1080) };
                var onSecond = Placement.Fit(new CoreRect(areas[primary].X - 1500, areas[primary].Y + 100, placed.W, placed.H), virtualAreas, primary);
                Check("placement_virtual_second_monitor", onSecond.X == areas[primary].X - 1500, onSecond.ToString());

                // 4. Трей / строка меню
                var tray = app.Tray;
                Check("tray_created", tray != null && tray.IsVisible && tray.Menu != null && tray.Menu.Items.Count >= 4,
                    new Dictionary<string, object> { { "menu_items", tray?.Menu?.Items.Count }, { "tooltip", tray?.ToolTipText } });
                if (OperatingSystem.IsWindows() && o.FixtureUsage != null)
                    await CheckWindowsLifecycle(app, o, Check);
                app.ToggleCard(); bool hidden = !card.IsVisible; app.ToggleCard();
                Check("tray_toggle_card", hidden && card.IsVisible, null);

                if (OperatingSystem.IsMacOS() || OperatingSystem.IsWindows())
                {
                    Check("preview_with_desktop", card.IsVisible && app.CheckPreviewIndependence(), null);
                    app.ToggleCard();
                    Check("preview_without_desktop", !card.IsVisible && app.CheckPreviewIndependence(), null);
                    app.ToggleCard();
                    if (o.FixtureUsage != null)
                        Check("preview_forgets_disabled_provider", app.CheckFixturePreviewReset(o.SelfTestDir), null);
                }

                await Task.Delay(500);
                if (OperatingSystem.IsWindows() && o.FixtureUsage != null && Environment.GetEnvironmentVariable("LIMITS_SELFTEST_TRAY_HOVER") == "1")
                {
                    var replay = await CheckWindowsTrayPointer(app, false);
                    Check("windows_tray_replay", replay.Status == "passed", replay.Detail);
                    if (Environment.GetEnvironmentVariable("LIMITS_SELFTEST_PHYSICAL_POINTER") == "1")
                    {
                        var hover = await CheckWindowsTrayPointer(app, true);
                        report["windows_tray_hover"] = new Dictionary<string, object> { { "status", hover.Status == "unavailable" ? "skipped" : hover.Status }, { "detail", hover.Detail } };
                        if (hover.Status != "unavailable") Check("windows_tray_pointer", hover.Status == "passed", hover.Detail);
                    }
                }
                if (OperatingSystem.IsWindows() && o.FixtureUsage != null &&
                    Environment.GetEnvironmentVariable("LIMITS_SELFTEST_MENU_ESCAPE") == "1")
                    await CheckNativeMenus(app, Check);

                // 5. Снимок карточки
                string png = Path.Combine(o.SelfTestDir, "card.png");
                SaveScreenshot(card, png);
                Check("card_screenshot", File.Exists(png) && new FileInfo(png).Length > 1000, png);

                // 6. Телеметрия по контракту
                var sink = app.Controller.Publisher.Sink;
                deadline = DateTime.UtcNow.AddSeconds(15);
                while (sink.PublishedCount < 2 && DateTime.UtcNow < deadline) await Task.Delay(200);
                var tele = new Dictionary<string, object> { { "path", sink.TargetPath }, { "published", sink.PublishedCount }, { "last_error", sink.LastError } };
                if (File.Exists(sink.TargetPath))
                {
                    File.Copy(sink.TargetPath, Path.Combine(o.SelfTestDir, "quotas-snapshot.json"), true);
                    if (!OperatingSystem.IsWindows())
                    {
                        tele["file_mode"] = Convert.ToString((int)File.GetUnixFileMode(sink.TargetPath), 8);
                        tele["dir_mode"] = Convert.ToString((int)File.GetUnixFileMode(Path.GetDirectoryName(sink.TargetPath)), 8);
                    }
                }
                Check("telemetry_published", sink.PublishedCount >= 1 && sink.LastError == null && File.Exists(sink.TargetPath), tele);

                // 7. Ожидание: память в простое и окно для внешней проверки сна (SIGSTOP/SIGCONT)
                File.WriteAllText(Path.Combine(o.SelfTestDir, "ready"), "");
                int idle = Math.Max(5, o.SelfTestSeconds);
                var idleWatch = Stopwatch.StartNew();
                while (idleWatch.Elapsed.TotalSeconds < idle) await Task.Delay(1000);
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                await Task.Delay(1000);
                memory.Add(Mem("idle_after_gc"));
                report["wake"] = new Dictionary<string, object> { { "wake_events", app.Controller.Wake.WakeCount }, { "collections", app.Controller.Collections } };
                report["memory"] = memory;
                ExitCode = checks.All(c => (bool)((Dictionary<string, object>)c)["pass"]) ? 0 : 1;
            }
            catch (Exception ex)
            {
                report["exception"] = ex.ToString();
                ExitCode = 3;
            }
            report["checks"] = checks;
            report["elapsed_s"] = Math.Round(total.Elapsed.TotalSeconds, 1);
            File.WriteAllText(Path.Combine(o.SelfTestDir, "report.json"), Json.Serialize(report, true));
            Dispatcher.UIThread.Post(() => desktop.Shutdown(ExitCode));
        }
    }

    public sealed partial class App
    {
        internal bool CheckFixturePreviewReset(string testDirectory)
        {
            const string provider = "claude";
            var original = State;
            bool ShowsQuota() => previewCard.GetVisualDescendants().OfType<TextBlock>()
                .Any(text => text.IsEffectivelyVisible && text.Text?.EndsWith('%') == true);
            bool SetEnabled(bool enabled) => State.TryApplySettings(State.Theme, State.BackgroundOpacity, State.Scale,
                State.Compact, State.RefreshSeconds, new Dictionary<string, ProviderPreferences>
                { [provider] = new(enabled, true, null, null, null) });
            try
            {
                ShowPreview(previewAnchor);
                if (!ShowsQuota()) return false;
                DismissPreview(true);
                State = new StateStore(Path.Combine(testDirectory, "preview-reset-profile"));
                if (!SetEnabled(false)) return false;
                ApplySettings();
                if (!SetEnabled(true)) return false;
                // Install the new configuration without starting its next fixture poll yet.
                Controller.ApplySettings(State);
                ApplySettings();
                ShowPreview(previewAnchor);
                return Controller.Last(provider) == null && !ShowsQuota();
            }
            finally
            {
                DismissPreview(true);
                State = original;
                ApplySettings();
                _ = Controller.RefreshAsync();
            }
        }
    }
}
