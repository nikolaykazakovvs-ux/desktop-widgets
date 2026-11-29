using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace DesktopWidgets.Limits.Platform;

public static class PrivateFile
{
    public static void CleanTemps(string directory, string prefix, TimeSpan minimumAge)
    {
        try
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles(prefix + ".*.tmp"))
            {
                if (file.Name.Length != prefix.Length + 37) continue;
                string middle = file.Name[(prefix.Length + 1)..^4];
                if (!Guid.TryParseExact(middle, "N", out _) || (file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    DateTime.UtcNow - file.LastWriteTimeUtc < minimumAge) continue;
                if (OperatingSystem.IsWindows())
                {
                    using var identity = WindowsIdentity.GetCurrent();
                    if (!identity.User.Equals(file.GetAccessControl().GetOwner(typeof(SecurityIdentifier)))) continue;
                }
                else if (UnixStat.LStat(file.FullName) is not { IsFile: true } stat || stat.Uid != UnixStat.EffectiveUid) continue;
                file.Delete();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    public static FileStream CreateNew(string path)
    {
        if (!OperatingSystem.IsWindows())
            return new FileStream(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
                Share = FileShare.None, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
        using var identity = WindowsIdentity.GetCurrent();
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(identity.User, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.None, security);
    }
}
