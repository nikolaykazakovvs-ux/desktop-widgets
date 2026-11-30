using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace DesktopWidgets.Limits.Platform;

public static class PrivateFile
{
    public static void CleanTemps(string directory, string prefix, TimeSpan minimumAge)
        => CleanTemps(directory, prefix, minimumAge, OwnedByCurrentUser);

    internal static void CleanTemps(string directory, string prefix, TimeSpan minimumAge, Func<FileInfo, bool> isOwned)
    {
        try
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles(prefix + ".*.tmp"))
            {
                try
                {
                    if (file.Name.Length != prefix.Length + 37) continue;
                    string middle = file.Name[(prefix.Length + 1)..^4];
                    if (!Guid.TryParseExact(middle, "N", out _) || (file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                        DateTime.UtcNow - file.LastWriteTimeUtc < minimumAge || !isOwned(file)) continue;
                    file.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    static bool OwnedByCurrentUser(FileInfo file)
    {
        if (!OperatingSystem.IsWindows())
            return UnixStat.LStat(file.FullName) is { IsFile: true } stat && stat.Uid == UnixStat.EffectiveUid;
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User.Equals(file.GetAccessControl().GetOwner(typeof(SecurityIdentifier)));
    }

    public static FileStream CreateNew(string path)
    {
        if (!OperatingSystem.IsWindows())
            return new FileStream(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
                Share = FileShare.None, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
        using var identity = WindowsIdentity.GetCurrent();
        var security = new FileSecurity();
        security.SetOwner(identity.User);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(identity.User, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.None, security);
    }
}
