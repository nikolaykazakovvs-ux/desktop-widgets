using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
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
    public sealed class ProcessRunner : IProcessRunner, IDisposable
    {
        static readonly string[] WindowsExts = { ".exe", ".cmd", ".bat" };
        static readonly TimeSpan MissRetry = TimeSpan.FromMinutes(5);
        readonly object gate = new object();
        readonly Dictionary<string, (string Path, DateTime At, string SearchPath)> resolved = new Dictionary<string, (string, DateTime, string)>(StringComparer.Ordinal);
        readonly ILog log;
        bool warnedMaxProcesses;

        readonly Func<EnvironmentVariableTarget, string> readPath;
        public ProcessRunner(ILog log) : this(log, ReadPath) { }
        internal ProcessRunner(ILog log, Func<EnvironmentVariableTarget, string> readPath)
        {
            this.log = log;
            this.readPath = readPath;
        }
        static string ReadPath(EnvironmentVariableTarget target) => Environment.GetEnvironmentVariable("PATH", target);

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
            }.Concat(ManagerDirectories(Os.Home)).ToArray();
        }

        internal static IEnumerable<string> ManagerDirectories(string home)
        {
            yield return Path.Combine(home, ".asdf", "shims");
            yield return Path.Combine(home, ".local", "share", "mise", "shims");
            yield return Path.Combine(home, "Library", "pnpm");
            foreach (var root in new[] { Path.Combine(home, ".nvm", "versions", "node"),
                Path.Combine(home, "Library", "Application Support", "fnm", "node-versions"),
                Path.Combine(home, ".local", "share", "fnm", "node-versions") })
            {
                DirectoryInfo[] versions;
                try { versions = new DirectoryInfo(root).GetDirectories("v*"); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                foreach (var version in versions.Where(v => Version.TryParse(v.Name[1..], out _)).OrderByDescending(v => Version.Parse(v.Name[1..])))
                    yield return root.EndsWith("node-versions", StringComparison.Ordinal)
                        ? Path.Combine(version.FullName, "installation", "bin") : Path.Combine(version.FullName, "bin");
            }
        }

        internal static IEnumerable<string> PathValues(Func<EnvironmentVariableTarget, string> read, bool windows)
        {
            yield return read(EnvironmentVariableTarget.Process) ?? "";
            if (windows)
            {
                yield return read(EnvironmentVariableTarget.Machine) ?? "";
                yield return read(EnvironmentVariableTarget.User) ?? "";
            }
        }

        public static List<string> SearchDirectories() => SearchDirectories(ReadPath);

        static List<string> SearchDirectories(Func<EnvironmentVariableTarget, string> readPath)
        {
            var dirs = new List<string>();
            foreach (var d in PathValues(readPath, OperatingSystem.IsWindows())
                .SelectMany(value => value.Split(Path.PathSeparator)).Concat(ExtraDirectories()))
            {
                string t = Environment.ExpandEnvironmentVariables(d.Trim().Trim('"'));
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
                List<string> directories = null;
                if (resolved.TryGetValue(name, out var hit))
                {
                    if (hit.Path != null && IsExecutable(hit.Path)) return hit.Path;
                    if (hit.Path == null && DateTime.UtcNow - hit.At < MissRetry)
                    {
                        directories = SearchDirectories(readPath);
                        if (string.Join(Path.PathSeparator, directories) == hit.SearchPath) return null;
                    }
                }
                Searches++;
                string found = null;
                directories ??= SearchDirectories(readPath);
                foreach (var dir in directories)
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
                resolved[name] = (found, DateTime.UtcNow, found == null ? string.Join(Path.PathSeparator, directories) : null);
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

        internal ProcessStartInfo StartInfo(CliRequest req, bool stdin)
        {
            var psi = new ProcessStartInfo(req.Exe)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = stdin,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = req.WorkingDirectory ?? Os.Home
            };
            if (OperatingSystem.IsWindows()) WindowsCliLogin.SetCommand(psi, req.Exe, req.Args);
            else if (req.StopOnParentExit)
            {
                // bash monitor mode gives the server a dedicated process group. A separate
                // reader receives EOF even on SIGKILL of the widget and terminates that group.
                psi.FileName = "/bin/bash";
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add("""
                    set -m
                    "$@" </dev/null &
                    server=$!
                    { while IFS= read -r line; do :; done; kill -KILL -- "-$server" 2>/dev/null; } <&0 &
                    watcher=$!
                    wait "$server"
                    status=$?
                    kill -KILL -- "-$server" 2>/dev/null
                    kill -KILL -- "-$watcher" 2>/dev/null
                    wait "$watcher" 2>/dev/null
                    exit "$status"
                    """);
                psi.ArgumentList.Add("widget-server");
                psi.ArgumentList.Add(req.Exe);
                foreach (var arg in req.Args) psi.ArgumentList.Add(arg);
            }
            else foreach (var a in req.Args) psi.ArgumentList.Add(a);
            foreach (var k in psi.Environment.Keys.ToArray())
                if (req.DropEnvPrefixes.Any(p => k.StartsWith(p, StringComparison.OrdinalIgnoreCase))) psi.Environment.Remove(k);
            if (!OperatingSystem.IsWindows() && !psi.Environment.ContainsKey("USER"))
                psi.Environment["USER"] = Environment.UserName;
            var path = new List<string> { Path.GetDirectoryName(req.Exe) };
            path.AddRange(SearchDirectories(readPath));
            psi.Environment["PATH"] = string.Join(Path.PathSeparator, path.Distinct());
            psi.Environment["NO_COLOR"] = "1";
            if (!OperatingSystem.IsWindows() && req.MaxProcesses > 0 && !warnedMaxProcesses)
            {
                warnedMaxProcesses = true;
                log.Write("maxProcesses: лимит числа процессов доступен в Windows; по тайм-ауту завершается дерево CLI");
            }
            return psi;
        }

        readonly HashSet<Child> children = new();
        bool disposed;

        sealed class Child(ProcessRunner owner, Process process, SafeFileHandle job, StreamWriter input,
            StreamReader output, StreamReader error) : IDisposable
        {
            public Process Process => process;
            public StreamWriter Input => input;
            public StreamReader Output => output;
            public StreamReader Error => error;
            public void Stop()
            {
                job?.Dispose();
                KillTree(process);
            }
            public void Dispose()
            {
                lock (owner.gate)
                {
                    if (!owner.children.Remove(this)) return;
                    Stop();
                }
                try { input?.Dispose(); } catch (IOException) { }
                output.Dispose();
                error.Dispose();
                process.Dispose();
            }
        }

        Child StartProcess(CliRequest req, bool stdin)
        {
            var info = StartInfo(req, stdin);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                Child child;
                if (OperatingSystem.IsWindows())
                {
                    var job = WindowsProcessJob.Create(req.MaxProcesses);
                    AnonymousPipeServerStream input = null, output = null, error = null;
                    Process process = null;
                    try
                    {
                        lock (WindowsJobLaunch.InheritanceGate)
                        {
                            try
                            {
                                input = new(PipeDirection.Out, HandleInheritability.Inheritable);
                                output = new(PipeDirection.In, HandleInheritability.Inheritable);
                                error = new(PipeDirection.In, HandleInheritability.Inheritable);
                                process = WindowsJobLaunch.Start(info, job, input, output, error);
                            }
                            finally
                            {
                                input?.DisposeLocalCopyOfClientHandle();
                                output?.DisposeLocalCopyOfClientHandle();
                                error?.DisposeLocalCopyOfClientHandle();
                            }
                        }
                        if (!stdin) input.Dispose();
                        child = new(this, process, job, stdin ? new StreamWriter(input, new UTF8Encoding(false)) : null,
                            new StreamReader(output, Encoding.UTF8), new StreamReader(error, Encoding.UTF8));
                    }
                    catch
                    {
                        job.Dispose();
                        process?.Dispose();
                        input?.Dispose();
                        output?.Dispose();
                        error?.Dispose();
                        throw;
                    }
                }
                else
                {
                    var process = Process.Start(info) ?? throw new IOException("Не удалось запустить CLI.");
                    child = new(this, process, null, stdin ? process.StandardInput : null, process.StandardOutput, process.StandardError);
                }
                children.Add(child);
                return child;
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
                foreach (var child in children) child.Stop();
            }
        }

        public CliResult Run(CliRequest req)
        {
            var res = new CliResult();
            Child child;
            try { child = StartProcess(req, false); }
            catch (Exception ex) { res.StartError = ex.Message; return res; }
            using (child)
            {
                var stdout = child.Output.ReadToEndAsync();
                var stderr = child.Error.ReadToEndAsync();
                if (!child.Process.WaitForExit(req.TimeoutMs))
                {
                    res.TimedOut = true;
                    child.Stop();
                }
                try { if (stdout.Wait(2000)) res.StdOut = stdout.Result; } catch { }
                try { if (stderr.Wait(2000)) res.StdErr = stderr.Result; } catch { }
                if (!res.TimedOut) res.ExitCode = child.Process.ExitCode;
            }
            return res;
        }

        public ICliSession Start(CliRequest req)
        {
            var child = StartProcess(req, true);
            try { return new Session(child, req); }
            catch { child.Dispose(); throw; }
        }

        public static void KillTree(Process p)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
            catch { }
        }

        sealed class Session : ICliSession
        {
            readonly Child child;
            Process p => child.Process;
            public bool IsAlive => !p.HasExited;
            readonly bool terminateOnDispose;
            readonly BlockingCollection<string> lines = new BlockingCollection<string>();
            readonly System.Threading.Tasks.Task<string> stderr;

            public Session(Child child, CliRequest request)
            {
                this.child = child;
                terminateOnDispose = request.TerminateOnDispose;
                stderr = request.ReadOnlyStartupLine ? DrainServerErrors(child.Error) : child.Error.ReadToEndAsync();
                new Thread(() =>
                {
                    try
                    {
                        if (request.ReadOnlyStartupLine)
                        {
                            if (child.Output.ReadLine() is string startup) lines.Add(startup);
                            child.Output.BaseStream.CopyTo(Stream.Null);
                        }
                        else
                            while (child.Output.ReadLine() is string line) lines.Add(line);
                    }
                    catch { }
                    finally { lines.CompleteAdding(); }
                }) { IsBackground = true, Name = "cli-stdout" }.Start();
            }

            static async System.Threading.Tasks.Task<string> DrainServerErrors(StreamReader reader)
            {
                try { await reader.BaseStream.CopyToAsync(Stream.Null).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
                return null;
            }

            public void WriteLine(string line)
            {
                child.Input.WriteLine(line);
                child.Input.Flush();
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
                try { child.Input.Close(); } catch { }
                try { if (!p.WaitForExit(3000)) KillTree(p); } catch { }
                try { return stderr.Wait(500) ? Text.FirstLine(stderr.Result) : null; }
                catch { return null; }
            }

            public void Dispose()
            {
                if (terminateOnDispose) child.Stop();
                try { child.Input.Close(); } catch { }
                try { if (!p.WaitForExit(3000)) KillTree(p); } catch { }
                child.Dispose();
            }
        }
    }
}
