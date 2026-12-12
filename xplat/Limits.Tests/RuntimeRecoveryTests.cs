using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DesktopWidgets.Limits.App;
using DesktopWidgets.Limits.Core;
using DesktopWidgets.Limits.Platform;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace DesktopWidgets.Limits.Tests;

[Collection(typeof(LocalClockCollection))]
public class RuntimeRecoveryTests
{
    sealed class Registration : WindowsLoginItem.IRegistration
    {
        public readonly Dictionary<string, object> Values = new();
        public object Read(string path) => Values.GetValueOrDefault(path);
        public void Set(string path, string value) => Values[path] = value;
        public void Remove(string path) => Values.Remove(path);
    }

    // A child process that has just been stopped can keep its working directory open for a moment,
    // so removing the temporary directory is retried instead of failing the test.
    static void DeleteTree(DirectoryInfo directory)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { directory.Delete(true); return; }
            catch (IOException) when (attempt < 30) { Thread.Sleep(100); }
            catch (UnauthorizedAccessException) when (attempt < 30) { Thread.Sleep(100); }
        }
    }

    [Fact]
    public void ToggleEnablesExplorerDisabledRegistrationAndThenRemovesRunEntry()
    {
        const string run = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        const string exe = @"C:\Program Files\Widget\LimitsXplat.exe";
        var registry = new Registration();
        registry.Values[run] = "\"" + exe + "\"";
        registry.Values[approved] = new byte[] { 3, 0, 0, 0 };
        var item = new WindowsLoginItem(exe, registry);
        Assert.False(item.IsEnabled);
        Assert.Null(item.Toggle());
        Assert.True(item.IsEnabled);
        Assert.Equal("\"" + exe + "\"", registry.Read(run));
        Assert.Null(registry.Read(approved));
        Assert.Null(item.Toggle());
        Assert.False(item.IsEnabled);
        Assert.Null(registry.Read(run));
    }

    [Fact]
    public void TempCleanupRequiresExactNameAgeAndOwner()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string Add(string middle, bool old = true)
            {
                var file = Path.Combine(dir.FullName, "state.json." + middle + ".tmp");
                using (PrivateFile.CreateNew(file)) { }
                if (old) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-2));
                return file;
            }
            var old = Add(Guid.NewGuid().ToString("N"));
            var fresh = Add(Guid.NewGuid().ToString("N"), false);
            var bad = Add(new string('z', 32));
            var shortName = Add("abc");
            var foreign = Add(Guid.NewGuid().ToString("N"));
            PrivateFile.CleanTemps(dir.FullName, "state.json", TimeSpan.FromDays(1), f => f.FullName != foreign);
            Assert.False(File.Exists(old));
            foreach (var path in new[] { fresh, bad, shortName, foreign }) Assert.True(File.Exists(path));
            // Exercise the real OS identity check with the current user's file.
            PrivateFile.CleanTemps(dir.FullName, "state.json", TimeSpan.FromDays(1));
            Assert.False(File.Exists(foreign));
        }
        finally { DeleteTree(dir); }
    }

    [Fact]
    public void TempCleanupPreservesSymbolicLinkAndItsTarget()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var target = Path.Combine(dir.FullName, "target");
            File.WriteAllText(target, "keep");
            var link = Path.Combine(dir.FullName, "state.json." + Guid.NewGuid().ToString("N") + ".tmp");
            try { File.CreateSymbolicLink(link, target); }
            catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xffff) == 1314)
            { Assert.Skip("File symbolic links require developer mode or an existing privilege."); }
            PrivateFile.CleanTemps(dir.FullName, "state.json", TimeSpan.Zero, _ => true);
            Assert.NotNull(new FileInfo(link).LinkTarget);
            Assert.Equal("keep", File.ReadAllText(target));
        }
        finally { DeleteTree(dir); }
    }

    [Fact]
    public async Task ShellCanStartAfterFortyFiveSecondsWithinTheLoginBudget()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(65));
            string result = Path.Combine(dir.FullName, "result");
            var waiting = MacCliLogin.WaitForResult(result, Path.Combine(dir.FullName, "pid"), budget.Token);
            await Task.Delay(TimeSpan.FromSeconds(46), budget.Token);
            Assert.False(waiting.IsCompleted);
            File.WriteAllText(result, "7");
            Assert.Equal(7, await waiting);
        }
        finally { DeleteTree(dir); }
    }

    [Fact]
    public async Task UnixServerGroupEndsWhenItsParentsPipeCloses()
    {
        if (OperatingSystem.IsWindows()) { Assert.Skip("Requires Unix process groups and /bin/bash."); return; }
        using var runner = new ProcessRunner(new NullLog());
        var req = new CliRequest { Exe = "/bin/sh", Args = ["-c", "sleep 120 & echo $!; wait"], StopOnParentExit = true };
        using var guard = Process.Start(runner.StartInfo(req, true));
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Process child = null;
        try
        {
            child = Process.GetProcessById(int.Parse(await guard.StandardOutput.ReadLineAsync(budget.Token)));
            guard.StandardInput.Close();
            await guard.WaitForExitAsync(budget.Token);
            await child.WaitForExitAsync(budget.Token);
        }
        finally
        {
            ProcessRunner.KillTree(guard);
            if (child != null) { ProcessRunner.KillTree(child); child.Dispose(); }
        }
    }

    [DllImport("kernel32", SetLastError = true)]
    static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job, out bool member);

    [Fact]
    public void WindowsChildIsInExactJobBeforeFirstInstruction()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires Windows Job Objects."); return; }
        using var job = WindowsProcessJob.Create(1);
        using var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        using var output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        using var error = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        bool observed = false;
        try
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c exit")
                { WorkingDirectory = Path.GetTempPath() };
            using var child = WindowsJobLaunch.Start(info, job, input, output, error, suspended =>
                observed = IsProcessInJob(suspended.SafeHandle, job, out bool member) && member);
            Assert.True(child.WaitForExit(5000));
            Assert.True(observed);
        }
        finally
        {
            input.DisposeLocalCopyOfClientHandle();
            output.DisposeLocalCopyOfClientHandle();
            error.DisposeLocalCopyOfClientHandle();
        }
    }

    [Fact]
    public void ControllerDisposeClosesUnlimitedJobAfterItsRootHasAlreadyExited()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires Windows Job Objects."); return; }
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var paths = new AppPaths(Path.Combine(dir.FullName, "telemetry"), dir.FullName, claudeCliStatePath: "");
            using var runner = new ProcessRunner(new NullLog());
            using var controller = new Controller(new Options(), paths, new StateStore(dir.FullName), runner);
            string ps = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            using var session = runner.Start(new CliRequest { Exe = ps, MaxProcesses = 0,
                Args = ["-NoProfile", "-Command", "(Start-Process powershell -WindowStyle Hidden -ArgumentList '-NoProfile -Command Start-Sleep -Seconds 45' -PassThru).Id"] });
            using var leaf = Process.GetProcessById(int.Parse(session.ReadLine(15000, out _)));
            try
            {
                Assert.True(SpinWait.SpinUntil(() => !session.IsAlive, 10000));
                Assert.False(leaf.HasExited);
                controller.Dispose();
                Assert.True(leaf.WaitForExit(5000));
            }
            finally { ProcessRunner.KillTree(leaf); }
        }
        finally { DeleteTree(dir); }
    }

    [Fact]
    public void WindowsFailedLaunchClosesAllThreeClientPipeHandles()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires Win32 handles."); return; }
        using var runner = new ProcessRunner(new NullLog());
        using var self = Process.GetCurrentProcess();
        var request = new CliRequest { Exe = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".exe") };
        Assert.NotNull(runner.Run(request).StartError);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        // Finalization can mask leaked client handles. Measure deterministic release before any GC.
        Assert.True(GC.TryStartNoGCRegion(64 * 1024 * 1024));
        try
        {
            self.Refresh();
            int before = self.HandleCount;
            for (int i = 0; i < 32; i++) Assert.NotNull(runner.Run(request).StartError);
            self.Refresh();
            Assert.InRange(self.HandleCount - before, -16, 16);
        }
        finally { GC.EndNoGCRegion(); }
    }

    [Fact]
    public async Task ConsoleAndPollBothWaitForThePipeInheritanceWindow()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires Windows process launch."); return; }
        using var runner = new ProcessRunner(new NullLog());
        string exe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var info = new ProcessStartInfo(exe, "/d /c exit") { UseShellExecute = false, CreateNoWindow = true };
        using var ready = new CountdownEvent(2);
        var token = TestContext.Current.CancellationToken;
        Task console, poll;
        lock (WindowsJobLaunch.InheritanceGate)
        {
            console = Task.Run(() =>
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                ready.Signal();
                using var process = WindowsCliLogin.StartConsole(info);
                Assert.True(process.WaitForExit(5000));
            }, token);
            poll = Task.Run(() => { ready.Signal(); Assert.True(runner.Run(new CliRequest { Exe = exe, Args = ["/d", "/c", "exit"] }).Ok); }, token);
            Assert.True(ready.Wait(5000, token));
            Assert.False(SpinWait.SpinUntil(() => console.IsCompleted || poll.IsCompleted, 1000));
        }
        await Task.WhenAll(console, poll).WaitAsync(TimeSpan.FromSeconds(10), token);
    }

    [Fact]
    public void StartupOnlySessionDrainsLargeStdoutAndStderrWithoutReturningLaterLines()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var win = OperatingSystem.IsWindows();
            var exe = win ? Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe") : "/bin/sh";
            var args = win ? new[] { "-NoProfile", "-Command",
                "'ready'; $s='x'*4096; for($i=0;$i -lt 128;$i++){[Console]::Out.WriteLine($s); [Console]::Error.WriteLine($s)}; [IO.File]::WriteAllText((Join-Path $pwd done),'ok')" }
                : new[] { "-c", "echo ready; dd if=/dev/zero bs=4096 count=128 2>/dev/null; dd if=/dev/zero bs=4096 count=128 >&2; touch done" };
            using var runner = new ProcessRunner(new NullLog());
            using var session = runner.Start(new CliRequest { Exe = exe, Args = args, WorkingDirectory = dir.FullName, ReadOnlyStartupLine = true });
            Assert.Equal("ready", session.ReadLine(10000, out _));
            Assert.True(SpinWait.SpinUntil(() => File.Exists(Path.Combine(dir.FullName, "done")), 10000));
            Assert.Null(session.ReadLine(5000, out bool timedOut));
            Assert.False(timedOut);
            Assert.Null(session.StdErrHint());
        }
        finally { DeleteTree(dir); }
    }

    [Fact]
    public void ClassicWriterAcquiresReleasedXplatMutexAndFileLock()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires the Windows .NET Framework classic writer."); return; }
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string dir = Path.Combine(root.FullName, "telemetry");
            string probe = Path.Combine(root.FullName, "classic.exe");
            var compiler = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                @"Microsoft.NET\Framework64\v4.0.30319\csc.exe")) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { "/nologo", "/codepage:65001", "/out:" + probe,
                Path.Combine(AppContext.BaseDirectory, "classic", "TelemetrySnapshotWriter.cs"),
                Path.Combine(AppContext.BaseDirectory, "Fixtures", "ClassicWriter.cs.txt") }) compiler.ArgumentList.Add(arg);
            using (var build = Process.Start(compiler))
            {
                Assert.True(build.WaitForExit(20000));
                Assert.Equal(0, build.ExitCode);
            }
            using var first = TelemetrySinks.Create(dir, true);
            first.Submit(_ => "{}");
            Assert.True(SpinWait.SpinUntil(() => first.PublishedCount == 1, 5000), first.LastError);
            string target = Path.Combine(dir, "quotas-snapshot.json");
            using var identity = WindowsIdentity.GetCurrent();
            string key = identity.User.Value + "|" + target.ToUpperInvariant();
            string mutexName = @"Global\DesktopWidgets.Telemetry." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
            void AssertLocks()
            {
                using var mutex = Mutex.OpenExisting(mutexName);
                Assert.False(mutex.WaitOne(0));
                Assert.Throws<IOException>(() => File.OpenRead(Path.Combine(dir, ".quotas-snapshot.json.writer.lock")).Dispose());
            }
            AssertLocks();
            using var classic = Process.Start(new ProcessStartInfo(probe) { ArgumentList = { dir }, UseShellExecute = false, CreateNoWindow = true });
            try
            {
                Assert.True(SpinWait.SpinUntil(() => File.Exists(Path.Combine(dir, "waiting")), 6000));
                first.Dispose();
                // The classic writer replaces the snapshot atomically; a read that races the replacement is "not yet", not a failure.
                Assert.True(SpinWait.SpinUntil(() =>
                {
                    try { return File.ReadAllText(target) == "{\"classic\":true}"; }
                    catch (IOException) { return false; }
                }, 6000));
                AssertLocks();
                File.WriteAllText(Path.Combine(dir, "done"), "");
                Assert.True(classic.WaitForExit(5000));
                Assert.Equal(0, classic.ExitCode);
            }
            finally { ProcessRunner.KillTree(classic); }
        }
        finally { DeleteTree(root); }
    }
}
