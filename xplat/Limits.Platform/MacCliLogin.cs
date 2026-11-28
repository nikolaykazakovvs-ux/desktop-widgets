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
                string profile = provider switch { "kimi" => "KIMI_CODE_HOME", "codex" => "CODEX_HOME", _ => "CLAUDE_CONFIG_DIR" };
                string env = Environment.GetEnvironmentVariable(profile);
                string prepare = env == null ? "" : "export " + profile + "=" + Quote(env) + "\n";
                if (provider == "claude") prepare += "unset ANTHROPIC_API_KEY ANTHROPIC_AUTH_TOKEN CLAUDECODE CLAUDE_CODE_OAUTH_TOKEN\n";
                // LaunchServices opens a user-visible Terminal session. Only its numeric exit code
                // leaves the terminal, atomically, inside the user's private temporary directory.
                string body = "#!/bin/sh\n" + "cd " + Quote(Os.Home) + " || exit 1\n" + prepare +
                    "export PATH=" + Quote(string.Join(":", ProcessRunner.SearchDirectories())) + ":$PATH\n" +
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
                while (!File.Exists(result)) await Task.Delay(400, timeout.Token);
                return int.TryParse(await File.ReadAllTextAsync(result), out int code) ? code : null;
            }
            finally { try { directory.Delete(true); } catch (IOException) { } }
        }
    }
}
