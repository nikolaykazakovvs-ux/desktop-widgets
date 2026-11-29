using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DesktopWidgets.Limits.Platform;

namespace DesktopWidgets.Limits.App;

internal sealed partial class AppUpdater(AppPaths paths, Options options)
{
    static readonly HttpClient Http = ReleaseFeed.CreateClient();
    static readonly ReleaseFeed Feed = new(Http);
    public static string Version => typeof(AppUpdater).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>().InformationalVersion.Split('+')[0];
    static readonly bool Mac = OperatingSystem.IsMacOS();
    internal static string RidFor(OsKind os, Architecture cpu) => (os, cpu) switch
    {
        (OsKind.Windows, Architecture.X64) => "win-x64",
        (OsKind.MacOS, Architecture.Arm64) => "osx-arm64",
        (OsKind.MacOS, Architecture.X64) => "osx-x64",
        _ => throw new PlatformNotSupportedException("Для этой платформы нет пакета обновления.")
    };
    static string Rid => RidFor(Os.Current, RuntimeInformation.ProcessArchitecture);
    public string Updates => Path.Combine(paths.ConfigDirectory, "updates");
    public string LogFile => Path.Combine(Updates, "update.log");

    public void Log(string text)
    {
        Directory.CreateDirectory(Updates);
        File.AppendAllText(LogFile, $"{DateTimeOffset.Now:O} {text}{Environment.NewLine}", new UTF8Encoding(false));
    }

    public async Task<ReleaseAsset> Find()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        return await Feed.Find(Rid, Version, timeout.Token);
    }

    public Task Download(ReleaseAsset asset, Func<bool> canApply) => Prepare(null, asset, null, null, canApply);

    public async Task FromZip(string zip, string suppliedHash, Func<string, Task<bool>> confirm)
    {
        string folder = Path.GetDirectoryName(zip);
        string manifest = Path.Combine(folder, "release-manifest.json"), sumPath = Path.Combine(folder, "SHA256SUMS.txt");
        ReleaseAsset asset = null;
        if (File.Exists(manifest))
        {
            asset = ReleaseAsset.Parse(await File.ReadAllTextAsync(manifest), Rid) ?? throw new InvalidDataException("Архив другого продукта или платформы.");
            if (Path.GetFileName(zip) != asset.Name) throw new InvalidDataException("Имя архива отличается от манифеста.");
        }
        string sums = File.Exists(sumPath) ? await File.ReadAllTextAsync(sumPath) : null;
        if (sums != null)
        {
            string expected = ReleaseAsset.Checksum(sums, Path.GetFileName(zip));
            if (suppliedHash != null && !EqualHash(expected, suppliedHash)) throw new InvalidDataException("SHA-256 отличается от SHA256SUMS.txt.");
            suppliedHash = expected;
        }
        if (asset != null && suppliedHash != null && !EqualHash(asset.Sha256, suppliedHash))
            throw new InvalidDataException("SHA-256 отличается от манифеста.");
        await Prepare(zip, asset, suppliedHash, confirm, null);
    }

    static bool EqualHash(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    static void Resource(string name, string destination)
    {
        using var source = typeof(AppUpdater).Assembly.GetManifestResourceStream("update." + name) ?? throw new FileNotFoundException(name);
        string temp = destination + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                // Windows PowerShell 5.1 requires a BOM to recognize UTF-8 script text.
                if (name.EndsWith(".ps1", StringComparison.Ordinal)) output.Write(Encoding.UTF8.GetPreamble());
                source.CopyTo(output);
            }
            File.Move(temp, destination, true);
        }
        finally { File.Delete(temp); }
    }

    List<string> RestartArgs()
    {
        var args = new List<string>();
        void Add(string key, string value) { if (value != null) { args.Add(key); args.Add(value); } }
        Add("--config-dir", options.ConfigDir);
        Add("--telemetry-dir", options.TelemetryDir);
        Add("--fixture-usage", options.FixtureUsage);
        Add("--refresh-seconds", options.RefreshSeconds.ToString());
        Add("--claude-command", options.ClaudeCommand);
        Add("--codex-command", options.CodexCommand);
        Add("--kimi-command", options.KimiCommand);
        Add("--antigravity-command", options.AntigravityCommand);
        return args;
    }

    async Task Prepare(string local, ReleaseAsset asset, string suppliedHash, Func<string, Task<bool>> confirm, Func<bool> canApply)
    {
        string exe = Environment.ProcessPath;
        if (Path.GetFileName(exe) != (Mac ? "LimitsXplat" : "LimitsXplat.exe"))
            throw new IOException("Обновление доступно для распакованного приложения.");
        string install = InstallFor(exe);
        var macPackage = new MacUpdatePackage((tool, args) => UpdateLauncher.Run(tool, TimeSpan.FromMinutes(2), args));

        var staging = Path.Combine(Updates, "staging");
        Directory.CreateDirectory(staging);
        var stage = Path.Combine(staging, asset?.Version ?? "local-" + Guid.NewGuid().ToString("N"));
        using var gate = new FileStream(Path.Combine(Updates, "prepare.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (await Recover(install, local, suppliedHash ?? asset?.Sha256, confirm, manualRetry: canApply == null)) return;
        if (Directory.Exists(stage)) throw new IOException("Каталог занят другой установкой: " + stage);
        Directory.CreateDirectory(stage);
        bool handedOff = false;
        try
        {
            var zip = Path.Combine(stage, "package.zip");
            if (local == null)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                string sums = await Feed.OptionalText(ReleaseAsset.Download("v" + asset.Version, "SHA256SUMS.txt"), timeout.Token);
                if (sums != null && !EqualHash(ReleaseAsset.Checksum(sums, asset.Name), asset.Sha256))
                    throw new InvalidDataException("Манифест и SHA256SUMS.txt расходятся.");
                using var response = await Http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                response.EnsureSuccessStatusCode();
                using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                using var output = File.Create(zip);
                var buffer = new byte[81920];
                int count;
                while ((count = await stream.ReadAsync(buffer, timeout.Token)) > 0)
                {
                    if (output.Length + count > asset.Size) throw new IOException("Архив больше размера в манифесте.");
                    await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
                }
            }
            else await Task.Run(() => File.Copy(local, zip));
            string expected = asset?.Sha256 ?? suppliedHash;
            if (expected == null)
            {
                if (confirm == null) throw new InvalidDataException("Укажите --sha256 или положите рядом манифест или SHA256SUMS.txt.");
                string hash = await Task.Run(() => PackageInventory.Hash(zip));
                if (!await confirm(hash)) throw new OperationCanceledException("Установка отменена.");
                expected = hash;
            }
            await Task.Run(() => { PackageInventory.VerifyFile(zip, expected, asset?.Size); PackageInventory.CheckZip(zip, Mac); });
            string payload = Path.Combine(stage, "payload");
            if (Mac) await macPackage.Extract(zip, payload);
            else await Task.Run(() => ZipFile.ExtractToDirectory(zip, payload));
            var inventory = PackageInventory.Read(Path.Combine(payload, PackageInventory.FileName), Rid);
            if ((asset != null && inventory.Version != asset.Version) || ReleaseAsset.Compare(inventory.Version, Version) <= 0)
                throw new InvalidDataException("Архив не содержит ожидаемую более новую версию.");
            if (asset == null)
            {
                string final = Path.Combine(staging, inventory.Version);
                if (Directory.Exists(final)) throw new IOException("Каталог занят другой установкой: " + final);
                Directory.Move(stage, final);
                stage = final;
                payload = Path.Combine(stage, "payload");
            }
            string bundle = Mac ? Path.Combine(payload, PackageInventory.MacBundle) : payload;
            string next = Mac ? Path.Combine(bundle, "Contents/MacOS/LimitsXplat") : Path.Combine(bundle, "LimitsXplat.exe");
            await Task.Run(() => inventory.VerifyPayload(bundle, Mac));
            PackageInventory old = null;
            if (Mac)
            {
                await macPackage.Verify(bundle);
            }
            else
            {
                old = PackageInventory.Read(Path.Combine(install, PackageInventory.FileName), Rid);
                old = await Task.Run(() => inventory.CheckWindowsTarget(install, old));
            }
            var report = Path.Combine(stage, "probe");
            string fixture = Path.Combine(stage, "fixture.json");
            Resource("fixture.json", fixture);
            await UpdateLauncher.Run(next, TimeSpan.FromMinutes(3), "--update-probe", "--selftest", report, "--selftest-seconds", "5",
                "--fixture-usage", fixture, "--config-dir", Path.Combine(stage, "probe-profile"), "--telemetry-dir", Path.Combine(stage, "probe-telemetry"));
            using var result = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(report, "report.json")));
            var root = result.RootElement;
            var checks = root.GetProperty("checks").EnumerateArray().ToArray();
            if (root.TryGetProperty("exception", out _) || root.GetProperty("version").GetString() != inventory.Version ||
                checks.Any(c => !c.GetProperty("pass").GetBoolean()) || new[] { "tray_created", "window_visible", "telemetry_published", "cli_collect_claude" }
                    .Any(required => !checks.Any(c => c.GetProperty("name").GetString() == required)))
                throw new InvalidDataException("Новая версия не прошла самопроверку.");

            var restart = RestartArgs();
            string marker = Path.Combine(stage, "healthy-" + Guid.NewGuid().ToString("N"));
            if (Mac)
            {
                SavePlan(stage, new { install, marker, version = inventory.Version });
                if (canApply != null && !canApply()) throw new OperationCanceledException("Автоустановка отложена.");
                StartMac(stage, install, bundle, marker, inventory.Version, restart, "install");
            }
            else
            {
                var plan = new { parent = Environment.ProcessId, install, payload, log = LogFile, marker, version = inventory.Version, restart,
                    oldFiles = old.Files, newFiles = inventory.Files, oldIndex = PackageInventory.Hash(Path.Combine(install, PackageInventory.FileName)),
                    newIndex = PackageInventory.Hash(Path.Combine(payload, PackageInventory.FileName)) };
                SavePlan(stage, plan);
                Resource("apply-update.ps1", Path.Combine(stage, "apply-update.ps1"));
                Resource("replace-files.ps1", Path.Combine(stage, "replace-files.ps1"));
                if (canApply != null && !canApply()) throw new OperationCanceledException("Автоустановка отложена.");
                UpdateLauncher.StartWindows(stage);
            }
            // The helper will not touch the installation until this process exits.
            await WaitForHelper(stage);
            handedOff = true;
        }
        finally { if (!handedOff && Directory.Exists(stage)) Directory.Delete(stage, true); }
    }
}
