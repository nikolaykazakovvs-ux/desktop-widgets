using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using DesktopWidgets.Limits.Core;
using Microsoft.Win32.SafeHandles;

namespace DesktopWidgets.Limits.Platform
{
    // Поиск и запуск CLI на любой ОС.
    // Главное отличие macOS: приложение, запущенное из Finder/Dock/автозапуска, получает урезанный PATH (/usr/bin:/bin:/usr/sbin:/sbin),
    // поэтому claude из ~/.local/bin или Homebrew без дополнительных каталогов не находится. Те же каталоги добавляются
    // в PATH дочернего процесса — CLI на Node (#!/usr/bin/env node) иначе не запустится.
    public sealed class ProcessRunner : IProcessRunner
    {
        static readonly string[] WindowsExts = { ".exe", ".cmd", ".bat" };
        static readonly TimeSpan MissRetry = TimeSpan.FromMinutes(5);
        readonly object gate = new object();
        readonly Dictionary<string, (string Path, DateTime At)> resolved = new Dictionary<string, (string, DateTime)>(StringComparer.Ordinal);
        readonly ILog log;
        bool warnedMaxProcesses;

        public ProcessRunner(ILog log) { this.log = log; }

        public int Searches { get; private set; }

        public static IReadOnlyList<string> ExtraDirectories()
        {
            if (OperatingSystem.IsWindows())
                return new[]
                {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"),
                    Path.Combine(Os.Home, ".local", "bin")
                };
            return new[]
            {
                Path.Combine(Os.Home, ".local", "bin"),
                Path.Combine(Os.Home, ".claude", "local"),
                Path.Combine(Os.Home, ".npm-global", "bin"),
                Path.Combine(Os.Home, ".bun", "bin"),
                Path.Combine(Os.Home, ".volta", "bin"),
                "/opt/homebrew/bin", "/usr/local/bin", "/usr/bin", "/bin"
            };
        }

        public static List<string> SearchDirectories()
        {
            var dirs = new List<string>();
            foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Concat(ExtraDirectories()))
            {
                string t = d.Trim().Trim('"');
                if (t.Length > 0 && Path.IsPathRooted(t) && !dirs.Contains(t)) dirs.Add(t);
            }
            return dirs;
        }

        public static string ExpandPath(string p)
        {
            p = Environment.ExpandEnvironmentVariables(p.Trim().Trim('"'));
            if (p == "~" || p.StartsWith("~/", StringComparison.Ordinal)) p = Os.Home + p.Substring(1);
            return p;
        }

        static bool IsExecutable(string path)
        {
            if (!File.Exists(path)) return false;
            if (OperatingSystem.IsWindows()) return true;
            var mode = File.GetUnixFileMode(path);
            return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }

        public string Resolve(string configured, string name)
        {
            if (!string.IsNullOrEmpty(configured))
            {
                string p = ExpandPath(configured);
                return IsExecutable(p) ? p : null;   // явный путь не кэшируется
            }
            lock (gate)
            {
                if (resolved.TryGetValue(name, out var hit))
                {
                    if (hit.Path != null && IsExecutable(hit.Path)) return hit.Path;
                    if (hit.Path == null && DateTime.UtcNow - hit.At < MissRetry) return null;
                }
                Searches++;
                string found = null;
                foreach (var dir in SearchDirectories())
                {
                    var names = OperatingSystem.IsWindows() ? WindowsExts.Select(e => name + e) : new[] { name };
                    found = names.Select(n => Path.Combine(dir, n)).FirstOrDefault(IsExecutable);
                    if (found != null) break;
                }
                if (found == null && OperatingSystem.IsMacOS() && name == "codex")
                {
                    var apps = new[] { Path.Combine(Os.Home, "Applications"), "/Applications" };
                    var bundles = new[] { "Codex.app/Contents/Resources/codex", "ChatGPT.app/Contents/Resources/codex-cli/bin/codex" };
                    found = apps.SelectMany(dir => bundles.Select(bundle => Path.Combine(dir, bundle))).FirstOrDefault(IsExecutable);
                }
                if (OperatingSystem.IsWindows() && name == "codex")
                    found = WindowsCodex(found);
                resolved[name] = (found, DateTime.UtcNow);
                return found;
            }
        }

        static string WindowsCodex(string launcher)
        {
            if (launcher != null)
            {
                if (Path.GetExtension(launcher).Equals(".exe", StringComparison.OrdinalIgnoreCase)) return launcher;
                string arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";
                string triplet = arch == "arm64" ? "aarch64-pc-windows-msvc" : "x86_64-pc-windows-msvc";
                string package = Path.Combine(Path.GetDirectoryName(launcher), "node_modules", "@openai", "codex");
                var roots = new[] { Path.Combine(package, "node_modules", "@openai", "codex-win32-" + arch), package };
                return roots.SelectMany(root => new[] { "bin", "codex" }
                    .Select(bin => Path.Combine(root, "vendor", triplet, bin, "codex.exe"))).FirstOrDefault(File.Exists) ?? launcher;
            }
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenAI", "Codex", "bin");
            if (!Directory.Exists(dir)) return null;
            try
            {
                var search = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint, MaxRecursionDepth = 4 };
                return new DirectoryInfo(dir).EnumerateFiles("codex.exe", search).OrderByDescending(file => file.LastWriteTimeUtc)
                    .Select(file => file.FullName).FirstOrDefault();
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        ProcessStartInfo StartInfo(CliRequest req, bool stdin)
        {
            var psi = new ProcessStartInfo(req.Exe)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = stdin,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = req.WorkingDirectory ?? Os.Home
            };
            if (OperatingSystem.IsWindows()) WindowsCliLogin.SetCommand(psi, req.Exe, req.Args);
            else foreach (var a in req.Args) psi.ArgumentList.Add(a);
            foreach (var k in psi.Environment.Keys.ToArray())
                if (req.DropEnvPrefixes.Any(p => k.StartsWith(p, StringComparison.OrdinalIgnoreCase))) psi.Environment.Remove(k);
            if (!OperatingSystem.IsWindows() && !psi.Environment.ContainsKey("USER"))
                psi.Environment["USER"] = Environment.UserName;
            var path = new List<string> { Path.GetDirectoryName(req.Exe) };
            path.AddRange(SearchDirectories());
            psi.Environment["PATH"] = string.Join(Path.PathSeparator, path.Distinct());
            psi.Environment["NO_COLOR"] = "1";
            if (!OperatingSystem.IsWindows() && req.MaxProcesses > 0 && !warnedMaxProcesses)
            {
                warnedMaxProcesses = true;
                log.Write("maxProcesses: лимит числа процессов доступен в Windows; по тайм-ауту завершается дерево CLI");
            }
            return psi;
        }

        Process StartProcess(CliRequest req, bool stdin, out SafeFileHandle job)
        {
            var info = StartInfo(req, stdin);
            job = WindowsProcessJob.Create(req.MaxProcesses);
            Process p = null;
            try
            {
                p = Process.Start(info) ?? throw new IOException("Не удалось запустить CLI.");
                WindowsProcessJob.Assign(job, p);
                return p;
            }
            catch
            {
                if (p != null) { KillTree(p); p.Dispose(); }
                job?.Dispose();
                throw;
            }
        }

        public CliResult Run(CliRequest req)
        {
            var res = new CliResult();
            Process p;
            SafeFileHandle job;
            try { p = StartProcess(req, false, out job); }
            catch (Exception ex) { res.StartError = ex.Message; return res; }
            using (job)
            using (p)
            {
                var stdout = p.StandardOutput.ReadToEndAsync();
                var stderr = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(req.TimeoutMs))
                {
                    res.TimedOut = true;
                    KillTree(p);
                }
                else p.WaitForExit();
                try { if (stdout.Wait(2000)) res.StdOut = stdout.Result; } catch { }
                try { if (stderr.Wait(2000)) res.StdErr = stderr.Result; } catch { }
                if (!res.TimedOut) res.ExitCode = p.ExitCode;
            }
            return res;
        }

        public ICliSession Start(CliRequest req)
        {
            var process = StartProcess(req, true, out var job);
            try { return new Session(process, req.TerminateOnDispose, job); }
            catch { KillTree(process); process.Dispose(); job?.Dispose(); throw; }
        }

        public static void KillTree(Process p)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
            catch { }
        }

        sealed class Session : ICliSession
        {
            readonly Process p;
            readonly bool terminateOnDispose;
            readonly SafeFileHandle job;
            readonly BlockingCollection<string> lines = new BlockingCollection<string>();
            readonly System.Threading.Tasks.Task<string> stderr;

            public Session(Process p, bool terminateOnDispose, SafeFileHandle job)
            {
                this.p = p;
                this.terminateOnDispose = terminateOnDispose;
                this.job = job;
                stderr = p.StandardError.ReadToEndAsync();
                new Thread(() =>
                {
                    try { string l; while ((l = p.StandardOutput.ReadLine()) != null) lines.Add(l); }
                    catch { }
                    finally { lines.CompleteAdding(); }
                }) { IsBackground = true, Name = "cli-stdout" }.Start();
            }

            public void WriteLine(string line)
            {
                p.StandardInput.WriteLine(line);
                p.StandardInput.Flush();
            }

            public string ReadLine(int timeoutMs, out bool timedOut)
            {
                timedOut = false;
                if (lines.TryTake(out string line, Math.Max(0, timeoutMs))) return line;
                timedOut = !lines.IsCompleted;
                return null;
            }

            // Только на пути ошибки: закрыть stdin, дождаться выхода (или завершить дерево) и взять первую строку stderr.
            public string StdErrHint()
            {
                try { p.StandardInput.Close(); } catch { }
                try { if (!p.WaitForExit(3000)) KillTree(p); } catch { }
                try { return stderr.Wait(500) ? Text.FirstLine(stderr.Result) : null; }
                catch { return null; }
            }

            public void Dispose()
            {
                if (terminateOnDispose) KillTree(p);
                try { p.StandardInput.Close(); } catch { }
                try { if (!p.WaitForExit(3000)) KillTree(p); } catch { }
                p.Dispose();
                job?.Dispose();
            }
        }
    }
}
