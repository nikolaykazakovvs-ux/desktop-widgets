using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using DesktopWidgets.Limits.Core;
using DesktopWidgets.Limits.Core.Claude;

namespace DesktopWidgets.Limits.Platform;

// Persist only normalized display data. Neither the response nor the Desktop cache key belongs here.
public sealed class ClaudeDuetCache(string directory, ILog log) : IClaudeDuetCache
{
    public const string FileName = "last-good-claude-duet.json";
    const int MaxBytes = 16 * 1024;
    readonly string path = Path.Combine(directory, FileName);
    sealed record Entry(DateTime SavedAt, ClaudeDuetCredit Credit);

    public void Update(ClaudeDuetCredit credit, DateTime now)
    {
        try
        {
            if (credit == null || credit.IsExpired(now))
            {
                File.Delete(path);
                return;
            }
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = PrivateFile.CreateNew(temp))
                    JsonSerializer.Serialize(file, new Entry(now.ToUniversalTime(), credit));
                File.Move(temp, path, overwrite: true);
            }
            finally { File.Delete(temp); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            log.Write("запись кэша Duet: " + ex.GetType().Name);
        }
    }

    public ClaudeDuetCredit Restore(DateTime now, out DateTime? savedAt)
    {
        savedAt = null;
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length > MaxBytes || (file.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            Entry entry;
            using (var stream = file.OpenRead()) entry = JsonSerializer.Deserialize<Entry>(stream);
            var credit = entry?.Credit;
            if (credit?.EndsAt == null || credit.IsExpired(now) || entry.SavedAt.Kind != DateTimeKind.Utc
                || entry.SavedAt > now.ToUniversalTime() || !Enum.IsDefined(credit.State)
                || credit.Limit <= 0 || credit.Used < 0 || credit.Used > credit.Limit
                || credit.Remaining < 0 || credit.Remaining > credit.Limit || credit.Utilization is < 0 or > 100
                || credit.Parts == null || credit.Parts.Count > 3
                || credit.Parts.Any(p => p == null || !Enum.IsDefined(p.Category) || p.Percent is < 0 or > 100))
            {
                File.Delete(path);
                return null;
            }
            savedAt = entry.SavedAt;
            return credit;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            log.Write("чтение кэша Duet: " + ex.GetType().Name);
            return null;
        }
    }
}
