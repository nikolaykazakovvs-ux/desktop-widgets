using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DesktopWidgets.Limits.App;
using DesktopWidgets.Limits.Platform;
using Xunit;

namespace DesktopWidgets.Limits.Tests;

public class UpdaterTests
{
    const string Rid = "win-x64", Name = "Limits-win-x64.zip";
    static readonly string Sha = new('a', 64);

    static string Manifest(string version, string product = "limits-xplat") => JsonSerializer.Serialize(new
    {
        schemaVersion = 1, version, tag = "v" + version, product, publishedAt = "2026-11-29T12:00:00Z",
        assets = new Dictionary<string, object> { [Rid] = new { name = Name, url = ReleaseAsset.Download("v" + version, Name), sha256 = Sha, sizeBytes = 13 } }
    });

    sealed class Handler(Func<string, string> body) : HttpMessageHandler
    {
        public readonly List<string> Requests = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string url = request.RequestUri.AbsoluteUri;
            Requests.Add(url);
            var text = body(url);
            return Task.FromResult(new HttpResponseMessage(text == null ? HttpStatusCode.NotFound : HttpStatusCode.OK)
                { Content = new StringContent(text ?? "") });
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MixedFeedUsesOneApiRequestAndHighestPublishedProductVersion(bool missing)
    {
        object Row(string tag, bool draft = false, bool prerelease = false) =>
            new { tag_name = tag, draft, prerelease, assets = new[] { new { name = "release-manifest.json" } } };
        var list = JsonSerializer.Serialize(new[] { Row("v1.2.0"), Row("v2.0.0"), Row("v1.10.0"), Row("v3.0.0", true), Row("v4.0.0", false, true) });
        using var handler = new Handler(url => url.Contains("/latest/") ? (missing ? null : Manifest("2.0.0", "resources")) :
            url.Contains("api.github.com") ? list : url.Contains("v2.0.0") ? Manifest("2.0.0", "resources") :
            url.Contains("v1.10.0") ? Manifest("1.10.0") : throw new Exception(url));
        using var client = new HttpClient(handler);
        var asset = await new ReleaseFeed(client).Find(Rid, "1.2.5", TestContext.Current.CancellationToken);
        Assert.Equal("1.10.0", asset.Version);
        Assert.Equal(4, handler.Requests.Count);
        Assert.Single(handler.Requests, s => s.Contains("api.github.com"));
    }

    [Fact]
    public void ChecksumsManifestAndStableSemverRejectAmbiguousMetadata()
    {
        Assert.True(ReleaseAsset.Compare("1.10.0", "1.9.9") > 0);
        Assert.True(ReleaseAsset.Compare("1.10.0", "1.10.0-rc.4") > 0);
        Assert.Equal(0, ReleaseAsset.Compare("1.10.0", "1.10.0+build.3"));
        Assert.Throws<InvalidDataException>(() => ReleaseAsset.Compare("1.01.1", "1.1.0"));
        Assert.Throws<InvalidDataException>(() => ReleaseAsset.Parse(Manifest("1.0.0"), Rid, "v2.0.0"));
        Assert.Null(ReleaseAsset.Parse(Manifest("1.0.0"), "osx-x64"));
        string line = Sha + " *" + Name + "\r\n";
        Assert.Equal(Sha, ReleaseAsset.Checksum(line, Name));
        Assert.Throws<InvalidDataException>(() => ReleaseAsset.Checksum(line + line, Name));
        Assert.Throws<InvalidDataException>(() => ReleaseAsset.Checksum(line, "other.zip"));
    }

    [Fact]
    public void MigrationKeepsOriginalAndFutureSettingsOnRepeatedSaves()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "state.json");
            string original = """{"theme":"dark","future":{"nested":[9,7]}}""";
            File.WriteAllText(path, original);
            var state = new StateStore(dir.FullName);
            Assert.True(state.CheckUpdates);
            Assert.False(state.AutoInstallUpdates);
            state.AutoInstallUpdates = true;
            state.Save();
            state.Save();
            Assert.Equal(original, File.ReadAllText(Path.Combine(dir.FullName, "state.prev.json")));
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(7, doc.RootElement.GetProperty("future").GetProperty("nested")[1].GetInt32());
            Assert.True(new StateStore(dir.FullName).AutoInstallUpdates);
            File.WriteAllText(path, """{"schemaVersion":17,"theme":"light","other":true}""");
            new StateStore(dir.FullName).Save();
            Assert.Contains("\"schemaVersion\": 17", File.ReadAllText(path));
            Assert.Equal(original, File.ReadAllText(Path.Combine(dir.FullName, "state.prev.json")));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task FailedAutomaticOfferWaitsForFreshCheckAndRemainsAvailableManually()
    {
        var offer = new UpdateOffer();
        var asset = ReleaseAsset.Parse(Manifest("1.1.0"), Rid);
        offer.Checked(asset);
        Assert.True(offer.AutomaticAllowed);
        await Assert.ThrowsAsync<IOException>(() => offer.TryInstall(true, () => throw new IOException("probe")));
        Assert.False(offer.AutomaticAllowed);
        Assert.Same(asset, offer.Asset);
        bool retried = false;
        for (int minute = 1; minute < 1440; minute++)
            Assert.False(await offer.TryInstall(true, () => throw new InvalidOperationException("Unexpected retry")));
        Assert.True(await offer.TryInstall(false, () => { retried = true; return Task.CompletedTask; }));
        Assert.True(retried);
        offer.Checked(asset);
        Assert.True(offer.AutomaticAllowed);
    }

    [Fact]
    public void TranslocatedMacBundleGivesRelocationAdvice()
    {
        string path = Path.GetFullPath("private/var/folders/x/AppTranslocation/73116932-2e19-4113-b882-65cc7a85fc8c/d/Лимиты.app/Contents/MacOS/LimitsXplat");
        Assert.Contains("Переместите «Лимиты.app» в «Программы»", Assert.Throws<IOException>(() => MacUpdatePackage.BundleForExecutable(path)).Message);
    }

    [Fact]
    public void ReplacementChecksOwnershipSizeAndBothHashes()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string app = Path.Combine(dir.FullName, "LimitsXplat.exe");
            File.WriteAllText(app, "old");
            var old = new PackageInventory("1.0.0", new() { ["LimitsXplat.exe"] = PackageInventory.Hash(app) });
            var next = new PackageInventory("1.1.0", new() { ["LimitsXplat.exe"] = Sha, ["LICENSE.txt"] = Sha });
            string foreign = Path.Combine(dir.FullName, "LICENSE.txt");
            File.WriteAllText(foreign, "owner document");
            Assert.Throws<IOException>(() => next.CheckWindowsTarget(dir.FullName, old));
            Assert.Equal("owner document", File.ReadAllText(foreign));
            Assert.Throws<InvalidDataException>(() => PackageInventory.VerifyFile(app, PackageInventory.Hash(app), 4));
            Assert.Throws<InvalidDataException>(() => PackageInventory.VerifyFile(app, Sha, 3));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("Versions/A", false, true)]
    [InlineData("../../outside", false, false)]
    [InlineData("Versions/A", true, false)]
    public void MacArchiveKeepsInternalLinksAndRejectsWritesThroughThem(string target, bool throughLink, bool valid)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "bundle.zip");
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                string prefix = PackageInventory.MacBundle + "/Contents/";
                zip.CreateEntry(prefix + "Versions/A/pkg");
                var link = zip.CreateEntry(prefix + "Current");
                link.ExternalAttributes = unchecked((int)0xa1ff0000);
                using (var writer = new StreamWriter(link.Open())) writer.Write(target);
                if (throughLink) zip.CreateEntry(prefix + "Current/injected");
            }
            if (valid) PackageInventory.CheckZip(path, mac: true);
            else Assert.Throws<InvalidDataException>(() => PackageInventory.CheckZip(path, mac: true));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("osx-arm64")]
    [InlineData("osx-x64")]
    public async Task MacPackagePreservesBundleAndRunsStrictVerification(string rid)
    {
        var calls = new List<string>();
        var mac = new MacUpdatePackage((tool, args) => { calls.Add(tool + " " + string.Join(" ", args)); return Task.CompletedTask; });
        string zip = "Limits-" + rid + ".zip";
        await mac.Extract(zip, "stage");
        await mac.Verify("stage/Лимиты.app");
        Assert.Equal(new[] { "/usr/bin/ditto -x -k " + zip + " stage", "/usr/bin/xattr -cr stage/Лимиты.app",
            "/usr/bin/codesign --verify --deep --strict stage/Лимиты.app" }, calls);
        var bundle = Path.GetFullPath("Install/Лимиты.app");
        Assert.Equal(bundle, MacUpdatePackage.BundleForExecutable(Path.Combine(bundle, "Contents/MacOS/LimitsXplat")));
        Assert.Throws<IOException>(() => MacUpdatePackage.BundleForExecutable(Path.GetFullPath("LimitsXplat")));
    }
}
