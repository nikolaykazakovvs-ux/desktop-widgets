using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using DesktopWidgets.Limits.Core;

namespace DesktopWidgets.Limits.Platform;

// Local, provider-scoped quota windows. Restore only after this poll identifies the same account.
public sealed class LastGoodQuotaCache(string directory, ILog log)
{
    sealed record Row(string Chip, string Label, string Pool, string Window, double Used, DateTime Measured, DateTime? Reset);
    sealed record Entry(string Account, Row[] Rows);
    const int MaxBytes = 65536;
    static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    string FileName(string provider) => Path.Combine(directory, "last-good-" + provider + ".json");
    static bool Supported(string provider) => provider == "codex" || provider == "kimi";

    public void Forget(string provider)
    {
        if (!Supported(provider)) return;
        try { File.Delete(FileName(provider)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.Write("очистка кэша квот: " + ex.GetType().Name); }
    }

    public void Apply(ServiceSnapshot snap)
    {
        if (!Supported(snap.Id)) return;
        if (snap.ForgetLastGood) { Forget(snap.Id); return; }
        if (snap.AccountScope == null || !snap.LastAttemptAt.HasValue) return;
        try
        {
            if (snap.Status == SvcStatus.Ok && !snap.ObservationTimeUnknown)
            {
                var rows = snap.Bars.Where(b => b.Quota?.UsedPercent != null && b.Quota.MeasuredAt.HasValue &&
                        b.Quota.MeasuredAt.Value <= snap.LastAttemptAt.Value)
                    .Take(32).Select(b => new Row(b.Chip, b.Label, b.Quota.PoolId, b.Quota.WindowId,
                        b.Quota.UsedPercent.Value, b.Quota.MeasuredAt.Value.ToUniversalTime(), b.Quota.ResetsAt)).ToArray();
                if (rows.Length > 0) Save(FileName(snap.Id), new Entry(snap.AccountScope, rows));
            }
            else if (snap.Status == SvcStatus.Error)
                Restore(snap);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            log.Write("локальный кэш квот: " + ex.GetType().Name);
        }
    }

    static void Save(string path, Entry entry)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(entry);
        if (json.Length > MaxBytes) return;
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temp, options)) file.Write(json);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    void Restore(ServiceSnapshot snap)
    {
        var file = new FileInfo(FileName(snap.Id));
        if (!file.Exists || file.Length > MaxBytes) return;
        using var stream = file.OpenRead();
        var entry = JsonSerializer.Deserialize<Entry>(stream);
        if (entry == null || entry.Account != snap.AccountScope || entry.Rows == null || entry.Rows.Length > 32) return;
        DateTime attempt = snap.LastAttemptAt.Value.ToUniversalTime();
        var bars = new List<LimitBar>();
        foreach (var row in entry.Rows)
        {
            if (row == null || string.IsNullOrWhiteSpace(row.Label) || row.Measured.Kind != DateTimeKind.Utc ||
                row.Measured > attempt || attempt - row.Measured > Retention || row.Reset?.ToUniversalTime() <= attempt) continue;
            var quota = QuotaObservation.Create(snap.Id, row.Pool, row.Window, null, row.Used, row.Reset);
            if (quota?.UsedPercent == null) continue;
            quota.MeasuredAt = row.Measured;
            bars.Add(new LimitBar { Chip = row.Chip, Label = row.Label, Used = quota.UsedPercent, Quota = quota, ResetsAt = quota.ResetsAt });
        }
        if (bars.Count == 0) return;
        snap.Bars = bars;
        snap.DataTime = bars.Max(b => b.Quota.MeasuredAt);
        snap.ObservationTimeUnknown = false;
        snap.Status = SvcStatus.Stale;
        snap.StatusText = "устарело · " + Fmt.Clock(snap.DataTime.Value);
        snap.Message = "Опрос не удался. Показаны последние подтверждённые квоты этого аккаунта.";
        snap.Attention = true;
    }
}
