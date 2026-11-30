using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DesktopWidgets.Limits.Core;

namespace DesktopWidgets.Limits.App
{
    static partial class SelfTest
    {
        static async Task<(bool Visible, IList<object> Buttons)> ReadTaskbarButtons()
        {
            string script = Environment.GetEnvironmentVariable("LIMITS_SELFTEST_TRAY_TARGET_PROBE");
            if (!File.Exists(script)) throw new FileNotFoundException("Missing taskbar UI Automation probe.", script);
            var start = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8, RedirectStandardError = true
            };
            foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-File", script }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start);
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            var limit = TimeSpan.FromSeconds(6);
            using var timeout = new CancellationTokenSource(limit);
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                throw new TimeoutException($"Taskbar UI Automation probe timed out after {limit.TotalSeconds} s.");
            }
            if (process.ExitCode != 0) throw new IOException("Taskbar UI Automation failed: " + await error);
            var snapshot = Json.Parse(await output);
            if (Json.Get(snapshot, "taskbar_visible") is not bool visible ||
                Json.Arr(Json.Get(snapshot, "buttons")) is not { } buttons)
                throw new InvalidDataException("Invalid taskbar UI Automation snapshot.");
            return (visible, buttons);
        }

        internal static bool HasVisibleTrayButton(IList<object> buttons, string tooltip, Rectangle shell)
        {
            return shell.Width > 0 && shell.Height > 0 && buttons.Any(button =>
                Equals(Json.Get(button, "name"), tooltip) && Equals(Json.Get(button, "offscreen"), false) &&
                Json.Arr(Json.Get(button, "rect")) is { Count: 4 } bounds &&
                Json.Num(bounds[0]) == shell.X && Json.Num(bounds[1]) == shell.Y &&
                Json.Num(bounds[2]) == shell.Width && Json.Num(bounds[3]) == shell.Height);
        }

        // Explorer can publish the icon rectangle before promotion is reflected in the taskbar.
        static async Task<(Rectangle Icon, string ProbeError)> WaitForVisibleTrayIcon(App app, Dictionary<string, object> target)
        {
            var watch = Stopwatch.StartNew();
            do
            {
                bool visible;
                IList<object> buttons;
                try { (visible, buttons) = await ReadTaskbarButtons(); }
                catch (Exception ex) when (ex is TimeoutException or IOException or InvalidDataException or
                    System.ComponentModel.Win32Exception or System.Text.Json.JsonException or FormatException)
                {
                    target["taskbar_visible"] = null;
                    target["buttons"] = Array.Empty<object>();
                    target["shell_rect"] = null;
                    target["identified"] = false;
                    return (Rectangle.Empty, $"Could not identify tray icon via UI Automation: {ex.Message}");
                }
                bool hasRect = app.WindowsHover.TryShellRectangle(out var shell);
                int[] rect = hasRect ? new[] { shell.X, shell.Y, shell.Width, shell.Height } : null;
                bool identified = visible && hasRect && HasVisibleTrayButton(buttons, app.Tray.ToolTipText, shell);
                target["taskbar_visible"] = visible;
                target["buttons"] = buttons;
                target["shell_rect"] = rect;
                target["identified"] = identified;
                if (identified) return (shell, null);
                await Task.Delay(400);
            } while (watch.Elapsed < TimeSpan.FromSeconds(20));
            return (Rectangle.Empty, null);
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MouseInput
        {
            public int X, Y;
            public uint Data, Flags, Time;
            public nuint ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct Input { public uint Type; public MouseInput Mouse; }

        [DllImport("user32.dll")] static extern uint SendInput(uint count, ref Input input, int size);
        [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);

        static bool MoveDesktopPointer(int x, int y)
        {
            // Absolute input addresses the entire virtual desktop, including negative origins.
            int left = GetSystemMetrics(76), top = GetSystemMetrics(77);
            int width = GetSystemMetrics(78), height = GetSystemMetrics(79);
            if (!new Rectangle(left, top, width, height).Contains(x, y)) return false;
            int Normalize(int offset, int extent) => (int)(((long)offset * 65536 + 32768) / extent);
            var input = new Input { Mouse = new MouseInput { X = Normalize(x - left, width),
                Y = Normalize(y - top, height), Flags = 0x8000 | 0x4000 | 0x0001 } };
            return SendInput(1, ref input, Marshal.SizeOf<Input>()) == 1;
        }
    }
}
