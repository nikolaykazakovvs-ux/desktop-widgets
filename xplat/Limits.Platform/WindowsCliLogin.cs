using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace DesktopWidgets.Limits.Platform
{
    public static class WindowsCliLogin
    {
        public static async Task<int?> RunAsync(string absoluteExecutable, string providerId)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            if (string.IsNullOrWhiteSpace(absoluteExecutable) || !Path.IsPathFullyQualified(absoluteExecutable) || !File.Exists(absoluteExecutable))
                throw new FileNotFoundException("CLI провайдера не найден.");
            string[] arguments = providerId switch
            {
                "claude" => new[] { "auth", "login" },
                "kimi" or "codex" => new[] { "login" },
                _ => throw new ArgumentException("Команда входа неизвестна.", nameof(providerId))
            };
            // The installed WinExe has no console; the console-subsystem provider (or cmd shim) gets
            // its own visible console. Its browser flow and input/output stay with the user.
            var start = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = false, WorkingDirectory = Os.Home };
            if (providerId == "claude")
                foreach (string key in start.Environment.Keys.ToArray())
                    if (key.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase) || key.StartsWith("ANTHROPIC", StringComparison.OrdinalIgnoreCase))
                        start.Environment.Remove(key);
            SetCommand(start, absoluteExecutable, arguments);
            using var process = StartConsole(start) ?? throw new InvalidOperationException("Не удалось открыть CLI.");
            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode;
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        internal static Process StartConsole(ProcessStartInfo start)
        {
            lock (WindowsJobLaunch.InheritanceGate) return Process.Start(start);
        }

        internal static void SetCommand(ProcessStartInfo start, string executable, IReadOnlyList<string> arguments)
        {
            var ext = Path.GetExtension(executable);
            if (!ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".bat", StringComparison.OrdinalIgnoreCase))
            {
                start.FileName = executable;
                foreach (string arg in arguments) start.ArgumentList.Add(arg);
                return;
            }

            // Only fixed provider switches/arguments go to the interpreter. Indirect expansion
            // keeps literal %, &, ^ and spaces in the installation path intact; delayed expansion is off.
            if (executable.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0 ||
                arguments.Any(arg => string.IsNullOrEmpty(arg) || !arg.All(c => char.IsAsciiLetterOrDigit(c) || "-_/.:".Contains(c))))
                throw new ArgumentException("Неподдерживаемый аргумент пакетного CLI.");
            start.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            start.Environment["DESKTOP_WIDGETS_PROVIDER_SHIM"] = executable;
            start.Arguments = "/d /v:off /s /c \"\"%DESKTOP_WIDGETS_PROVIDER_SHIM%\" " + string.Join(" ", arguments) + "\"";
        }
    }
}
