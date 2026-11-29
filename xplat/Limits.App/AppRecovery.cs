using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DesktopWidgets.Limits.Platform;

namespace DesktopWidgets.Limits.App;

internal sealed partial class AppUpdater
{
    public string RecoveryFailure { get; private set; }
    static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    static string InstallFor(string exe)
    {
        if (Mac) return MacUpdatePackage.BundleForExecutable(exe);
        var dir = new FileInfo(exe).Directory;
        if (dir.Name == "original" && dir.Parent?.Name == ".limits-update-backup" &&
            !File.Exists(Path.Combine(dir.Parent.Parent.FullName, "LimitsXplat.exe"))) return dir.Parent.Parent.FullName;
        return dir.FullName;
    }

    static void SavePlan(string stage, object plan)
    {
        string path = Path.Combine(stage, "plan.json");
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(plan));
        File.Move(path + ".tmp", path, true);
    }

    public async Task<bool> RecoverOnStartup()
    {
        string staging = Path.Combine(Updates, "staging");
        if (!Directory.Exists(staging) || !Directory.EnumerateDirectories(staging).Any()) return false;
        string exe = Environment.ProcessPath;
        if (Path.GetFileName(exe) != (Mac ? "LimitsXplat" : "LimitsXplat.exe")) return false;
        string install = InstallFor(exe);
        using var gate = new FileStream(Path.Combine(Updates, "prepare.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        return await Recover(install, null, null);
    }

    static bool WindowsHelperActive(string install)
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(install.ToUpperInvariant())));
        using var mutex = new Mutex(false, @"Global\DesktopWidgets.LimitsUpdate." + key);
        try { if (!mutex.WaitOne(0)) return true; }
        catch (AbandonedMutexException) { }
        mutex.ReleaseMutex();
        return false;
    }

    static bool ProcessActive(string file)
    {
        if (!File.Exists(file) || !int.TryParse(File.ReadAllText(file), out int pid) || pid <= 0) return false;
        try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
        catch (ArgumentException) { return false; }
    }

    static bool StageName(string name) => ReleaseAsset.IsStable(name) ||
        (name.StartsWith("local-", StringComparison.Ordinal) && Guid.TryParseExact(name[6..], "N", out _));

    async Task<bool> Recover(string install, string local, string suppliedHash, Func<string, Task<bool>> confirm = null, bool manualRetry = false)
    {
        string staging = Path.Combine(Updates, "staging");
        var stages = new DirectoryInfo(staging);
        if (stages.LinkTarget != null) throw new IOException("Каталог подготовки является ссылкой.");
        string backup = Mac ? install + ".bak" : Path.Combine(install, ".limits-update-backup");
        bool interrupted = Path.Exists(backup) || (Mac && Path.Exists(install + ".update-lock"));
        if (Mac ? ProcessActive(Path.Combine(install + ".update-lock", "worker.pid")) : WindowsHelperActive(install))
            throw new IOException("Помощник ещё выполняет обновление.");
        string transaction = null, marker = null;
        bool legacy = false;
        var abandoned = new List<DirectoryInfo>();
        foreach (var dir in stages.EnumerateDirectories().Where(dir => StageName(dir.Name)))
        {
            if (dir.LinkTarget != null) throw new IOException("Ссылка в каталоге подготовки: " + dir.Name);
            string stage = dir.FullName;
            if (Mac && ProcessActive(Path.Combine(stage, "waiting"))) throw new IOException("Помощник ещё выполняет обновление.");
            string plan = Path.Combine(stage, "plan.json");
            if (Mac && !File.Exists(plan) && File.Exists(Path.Combine(stage, "waiting")))
            {
                // The first shell helper recorded no PID or plan. Exclude a live copy before adoption.
                using var probe = Process.Start(UpdateLauncher.Command("/usr/bin/pgrep", "-f",
                    System.Text.RegularExpressions.Regex.Escape(Path.Combine(stage, "apply-update.sh"))));
                await probe.WaitForExitAsync();
                if (probe.ExitCode != 1) throw new IOException("Не удалось подтвердить завершение предыдущего помощника.");
                if (interrupted)
                {
                    await IdentifyLegacyBundle(stage, install, dir.Name);
                    SavePlan(stage, new { install, version = dir.Name, marker = Path.Combine(stage, "healthy-" + Guid.NewGuid().ToString("N")), legacy = true });
                }
            }
            if (File.Exists(plan))
            {
                JsonElement data;
                try
                {
                    using var json = JsonDocument.Parse(File.ReadAllText(plan));
                    data = json.RootElement.Clone();
                }
                catch (JsonException) when (!interrupted)
                {
                    // Pre-journal writers could be interrupted while serializing, before starting a helper.
                    abandoned.Add(dir);
                    continue;
                }
                if (!string.Equals(data.GetProperty("install").GetString(), install, PathComparison)) continue;
                if (interrupted)
                {
                    string health = data.GetProperty("marker").GetString();
                    if (!string.Equals(Path.GetDirectoryName(health), stage, PathComparison) ||
                        Path.GetFileName(health) is not {} name || !name.StartsWith("healthy-", StringComparison.Ordinal) ||
                        !Guid.TryParseExact(name[8..], "N", out _) || data.GetProperty("version").GetString() != dir.Name)
                        throw new InvalidDataException("Неверная запись прерванного обновления.");
                    if (!Mac && (!string.Equals(data.GetProperty("payload").GetString(), Path.Combine(stage, "payload"), PathComparison) ||
                        !string.Equals(data.GetProperty("log").GetString(), LogFile, PathComparison)))
                        throw new InvalidDataException("Пути прерванной установки не совпадают.");
                    string identity = Mac ? Path.Combine(install + ".update-lock", "transaction") : Path.Combine(backup, "transaction");
                    if (File.Exists(identity) && File.ReadAllText(identity).TrimEnd() != name) continue;
                    if (transaction != null) throw new IOException("Найдено несколько планов восстановления. Копии сохранены.");
                    transaction = stage;
                    marker = health;
                    legacy = Mac && data.TryGetProperty("legacy", out var flag) && flag.GetBoolean();
                    continue;
                }
            }
            abandoned.Add(dir);
        }
        if (interrupted && transaction == null)
            throw new IOException("Не удалось связать резервную копию с описью обновления. Копия сохранена: " + backup);
        foreach (var dir in abandoned) dir.Delete(true);
        RecoveryFailure = null;
        if (transaction == null) return false;

        string attempt = Path.Combine(transaction, "recovery-attempt");
        if (!manualRetry && File.Exists(attempt))
        {
            string reason = File.ReadAllText(attempt).Trim();
            RecoveryFailure = "Ошибка восстановления: " + reason;
            throw new IOException(reason);
        }
        var restart = RestartArgs();
        var retry = new List<string>();
        if (local != null && !await AlreadyConfirmed(transaction, marker, local))
        {
            if (suppliedHash == null && confirm != null)
            {
                suppliedHash = await Task.Run(() => PackageInventory.Hash(local));
                if (!await confirm(suppliedHash)) throw new OperationCanceledException("Установка отменена.");
            }
            retry.AddRange(["--apply-update-zip", local]);
            if (suppliedHash != null) retry.AddRange(["--sha256", suppliedHash]);
        }
        File.Delete(Path.Combine(transaction, "waiting"));
        File.WriteAllText(attempt, "Предыдущая попытка прервана. Повторите установку вручную.");
        try
        {
            if (Mac)
                StartMac(transaction, install, Path.Combine(transaction, "payload", PackageInventory.MacBundle), marker,
                    Path.GetFileName(transaction), [restart.Count.ToString(), .. restart, .. retry], legacy ? "legacy" : "recover");
            else
            {
                await File.WriteAllTextAsync(Path.Combine(transaction, "recovery.json"),
                    JsonSerializer.Serialize(new { parent = Environment.ProcessId, restart, retry }));
                Resource("apply-update.ps1", Path.Combine(transaction, "apply-update.ps1"));
                Resource("replace-files.ps1", Path.Combine(transaction, "replace-files.ps1"));
                UpdateLauncher.StartWindows(transaction, recover: true);
            }
            await WaitForHelper(transaction);
        }
        catch (Exception ex)
        {
            File.WriteAllText(attempt, ex.Message);
            throw;
        }
        return true;
    }

    static async Task<bool> AlreadyConfirmed(string stage, string marker, string archive)
    {
        string child = Path.Combine(stage, "child.pid"), prepared = Path.Combine(stage, "package.zip");
        if (Version != Path.GetFileName(stage) || !File.Exists(child) || !File.Exists(marker) || !File.Exists(prepared) ||
            !int.TryParse(File.ReadAllText(child), out int pid) || pid <= 0 || File.ReadAllText(marker) != $"{pid} {Version}") return false;
        return await Task.Run(() => EqualHash(PackageInventory.Hash(prepared), PackageInventory.Hash(archive)));
    }

    static async Task IdentifyLegacyBundle(string stage, string install, string version)
    {
        var payload = Path.Combine(stage, "payload");
        var inventory = PackageInventory.Read(Path.Combine(payload, PackageInventory.FileName), Rid);
        if (inventory.Version != version) throw new InvalidDataException("Версия прерванного обновления не совпадает с описью.");
        string candidate = Directory.Exists(install + ".bak") && Directory.Exists(install) ? install :
            Path.Combine(install + ".update-lock", PackageInventory.MacBundle);
        // A partial copy of the incoming bundle can be discarded when the old installation is intact.
        if (Directory.Exists(install + ".bak") && Directory.Exists(candidate))
            await Task.Run(() => inventory.VerifyPayload(candidate, true));
        await Task.Run(() => inventory.VerifyPayload(Path.Combine(payload, PackageInventory.MacBundle), true));
    }

    void StartMac(string stage, string install, string bundle, string marker, string version, List<string> restart, string mode)
    {
        string script = Path.Combine(stage, "apply-update.sh");
        Resource("apply-update.sh", script);
        Resource("mac-files.sh", Path.Combine(stage, "mac-files.sh"));
        UpdateLauncher.StartMacSession([script, stage, Environment.ProcessId.ToString(), install, bundle, LogFile,
            marker, version, mode, .. restart]);
    }

    static async Task WaitForHelper(string stage)
    {
        for (int i = 0; !File.Exists(Path.Combine(stage, "waiting")); i++)
        {
            if (i == 150) throw new IOException("Помощник не подтвердил запуск.");
            await Task.Delay(100);
        }
    }
}
