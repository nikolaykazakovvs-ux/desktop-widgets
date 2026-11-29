using System;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopWidgets.Limits.App;

// A CLI invocation beside a running widget asks the owning instance to prepare the archive.
// Only the user owning this profile can connect. A hash or local release metadata is still required.
internal static class UpdateInbox
{
    internal sealed record Request(string Archive, string Sha256);
    static string Name(string profile)
    {
        string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profile));
        string key;
        if (OperatingSystem.IsWindows())
        {
            // Match the profile and logon session used by WindowsInstance, even from a second installation.
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            key = directory.ToUpperInvariant() + "\n" + process.SessionId;
        }
        else key = directory + "\n" + Environment.ProcessPath;
        return "limits-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24];
    }

    public static async Task Send(string profile, Request request)
    {
        using var pipe = new NamedPipeClientStream(".", Name(profile), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(5000);
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request) + "\n"));
        using var reader = new StreamReader(pipe);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        string reply = await reader.ReadLineAsync(timeout.Token);
        if (reply != "OK") throw new IOException(reply ?? "Работающий виджет прервал обновление.");
    }

    public static async Task Listen(string profile, Func<Request, Task> prepare, Action shutdown, Action<string> log, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            bool connected = false;
            try
            {
                using var pipe = new NamedPipeServerStream(Name(profile), PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(token);
                connected = true;
                using var reader = new StreamReader(pipe, leaveOpen: true);
                using var inputTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                inputTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                var line = await reader.ReadLineAsync(inputTimeout.Token);
                var request = JsonSerializer.Deserialize<Request>(line ?? "");
                if (request?.Archive == null || !Path.IsPathFullyQualified(request.Archive)) throw new IOException("Требуется полный путь к архиву.");
                try { await prepare(request); }
                catch (Exception ex) { log(ex.Message); await pipe.WriteAsync(Encoding.UTF8.GetBytes(ex.Message.ReplaceLineEndings(" ") + "\n")); continue; }
                // Once the helper is waiting, a disconnected client must not prevent the owner from exiting.
                try { await pipe.WriteAsync("OK\n"u8.ToArray()); }
                finally { shutdown(); }
                return;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                log(ex.Message);
                if (!connected) return;
            }
        }
    }
}
