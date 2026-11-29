using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopWidgets.Limits.Platform
{
    public static class MacCliLogin
    {
        static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";

        internal static string ProfileSetup(string provider, Func<string, string> get)
        {
            if (provider == "claude") return "unset -m 'CLAUDE*' 'ANTHROPIC*'\n";
            string key = provider == "kimi" ? "KIMI_CODE_HOME" : "CODEX_HOME";
            string value = get(key);
            return value == null ? "unset " + key + "\n" : "export " + key + "=" + Quote(value) + "\n";
        }

        public static async Task<int?> RunAsync(string executable, string provider)
        {
            if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
            if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable))
                throw new FileNotFoundException("CLI провайдера не найден.");
            string arguments = provider switch
            {
                "claude" => "auth login",
                "kimi" or "codex" => "login",
                _ => throw new ArgumentException("Команда входа неизвестна.", nameof(provider))
            };
            var directory = Directory.CreateTempSubdirectory("limits-login-");
            try
            {
                string result = Path.Combine(directory.FullName, "result");
                string script = Path.Combine(directory.FullName, "Вход.command");
                string pidFile = Path.Combine(directory.FullName, "pid");
                // LaunchServices opens a user-visible Terminal session. Only its numeric exit code
                // leaves the terminal, atomically, inside the user's private temporary directory.
                string body = "#!/bin/zsh -f\n" + "echo $$ > " + Quote(pidFile) + "\n" +
                    "trap 'exit 130' HUP INT TERM\n" + "cd " + Quote(Os.Home) + " || exit 1\n" +
                    ProfileSetup(provider, Environment.GetEnvironmentVariable) +
                    "export PATH=" + Quote(Path.GetDirectoryName(executable) + ":" + string.Join(":", ProcessRunner.SearchDirectories())) + "\n" +
                    Quote(executable) + " " + arguments + "\ncode=$?\n" +
                    "printf '%s' \"$code\" > " + Quote(result + ".tmp") + " && /bin/mv " + Quote(result + ".tmp") + " " + Quote(result) + "\nexit \"$code\"\n";
                await File.WriteAllTextAsync(script, body);
                File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                var open = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
                foreach (var arg in new[] { "-a", "Terminal", script }) open.ArgumentList.Add(arg);
                using var process = Process.Start(open) ?? throw new IOException("Не удалось открыть Терминал.");
                await process.WaitForExitAsync();
                if (process.ExitCode != 0) throw new IOException("Не удалось открыть Терминал.");
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
                var started = Stopwatch.StartNew();
                while (!File.Exists(result))
                {
                    await Task.Delay(400, timeout.Token);
                    if (!File.Exists(pidFile))
                    {
                        if (started.Elapsed > TimeSpan.FromSeconds(45)) return null;
                        continue;
                    }
                    if (!int.TryParse(await File.ReadAllTextAsync(pidFile), out int pid)) continue;
                    try { using var shell = Process.GetProcessById(pid); if (shell.HasExited && !File.Exists(result)) return null; }
                    catch (ArgumentException) when (!File.Exists(result)) { return null; }
                    catch (ArgumentException) { break; }
                }
                return int.TryParse(await File.ReadAllTextAsync(result), out int code) ? code : null;
            }
            finally { try { directory.Delete(true); } catch (IOException) { } }
        }
    }
}
