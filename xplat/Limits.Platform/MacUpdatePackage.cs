using System;
using System.IO;
using System.Threading.Tasks;

namespace DesktopWidgets.Limits.Platform;

// The runner is replaceable so both macOS architectures exercise the native-tool contract on Windows.
public sealed class MacUpdatePackage(Func<string, string[], Task> run)
{
    public Task Extract(string archive, string destination) =>
        run("/usr/bin/ditto", ["-x", "-k", archive, destination]);

    public async Task Verify(string bundle)
    {
        await run("/usr/bin/xattr", ["-cr", bundle]);
        await run("/usr/bin/codesign", ["--verify", "--deep", "--strict", bundle]);
    }

    public static string BundleForExecutable(string exe)
    {
        var binaries = new FileInfo(exe).Directory;
        if (binaries?.Name != "MacOS" || binaries.Parent?.Name != "Contents" ||
            binaries.Parent.Parent == null) throw new IOException("Приложение запущено вне бандла.");
        var bundle = binaries.Parent.Parent;
        if (bundle.Name.EndsWith(".app.bak", StringComparison.Ordinal) && !Directory.Exists(bundle.FullName[..^4]))
            bundle = new DirectoryInfo(bundle.FullName[..^4]);
        if (bundle.Extension != ".app") throw new IOException("Приложение запущено вне бандла.");
        for (var dir = bundle.Parent; dir != null; dir = dir.Parent)
            if (dir.Name == "AppTranslocation" && dir.Parent != null &&
                Path.GetRelativePath(dir.FullName, bundle.FullName).Split(Path.DirectorySeparatorChar) is [var id, "d", ..] &&
                Guid.TryParseExact(id, "D", out _))
                throw new IOException("Переместите «Лимиты.app» в «Программы» и запустите приложение оттуда.");
        return bundle.FullName;
    }
}
