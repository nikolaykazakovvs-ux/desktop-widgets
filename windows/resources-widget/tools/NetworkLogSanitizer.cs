using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ResourcesWidgetSanitizer
{
    public static class NetworkLogSanitizer
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
        const string Nbsp = "\u00A0";
        const long UsbRndisLinkBps = 425984000L;
        const long MaxPhysicalLinkBps = 1000000000L;

        public sealed class FileHashEntry
        {
            public string Name;
            public long SizeBytes;
            public string Sha256;
        }

        public sealed class CsvDayStats
        {
            public string Day;
            public int TotalRows;
            public int CounterResetRowsCleared;
            public int JitterRowsClamped;
            public long FalseBytesDownRemoved;
            public long FalseBytesUpRemoved;
            public long MaxDownBps;
            public string MaxDownAt = "";
            public long MaxUpBps;
            public string MaxUpAt = "";
            public long MinDownBps;
            public string MinDownAt = "";
            public long MinUpBps;
            public string MinUpAt = "";
            public long WiredLinkMinBps;
            public long WiredLinkMaxBps;
            public long UsbLinkMinBps;
            public long UsbLinkMaxBps;
            public Dictionary<string, long> LinkByMinute = new Dictionary<string, long>(StringComparer.Ordinal);
            public HashSet<string> CorruptedMinutes = new HashSet<string>(StringComparer.Ordinal);
            public bool FileModified;
            public string CsvPath;
            public string PendingContent;
        }

        const string MigrationMarkerFileName = "migration-in-progress.marker";

        public sealed class EventItem
        {
            public int OriginalIndex;
            public DateTime Start;
            public DateTime End;
            public string Kind;
            public bool Bad;
            public string Text;
            public string Adapter;
            public int MaxPing;
            public int WarnMs;   // порог высокого пинга из текста исходного события (0 — не указан)
            public bool HasRouterOk;
            public string GwIp;
            public int MergedCount = 1;

            public EventItem Clone()
            {
                return (EventItem)MemberwiseClone();
            }
        }

        static readonly Regex RxLagPing = new Regex(@"Высокий пинг до\s+(\d+)\s*мс", RegexOptions.Compiled);
        static readonly Regex RxLagWarn = new Regex(@"порог\s+(\d+)\s*мс", RegexOptions.Compiled);
        static readonly Regex RxGwIp = new Regex(@"\(([\d\.]+)\s+не отвечал\)", RegexOptions.Compiled);
        static readonly Regex RxTrailingAdapter = new Regex(@"\(([^()]+)\)\s*$", RegexOptions.Compiled);

        // По умолчанию длинные отключения (down) не переклассифицируются в «сон» (resume).
        public static string Run(string logDir, string backupDir)
        {
            return Run(logDir, backupDir, false);
        }

        // convertLongDownsToResume — явный параметр: каждое down длительностью час и больше переписывается в resume.
        public static string Run(string logDir, string backupDir, bool convertLongDownsToResume)
        {
            if (string.IsNullOrWhiteSpace(logDir))
                throw new ArgumentException("LogDir must not be empty.", "logDir");

            logDir = Path.GetFullPath(logDir);
            if (!Directory.Exists(logDir))
                throw new DirectoryNotFoundException("LogDir not found: " + logDir);

            string daysJsonPath = Path.Combine(logDir, "days.json");
            string eventsCsvPath = Path.Combine(logDir, "events.csv");
            if (!File.Exists(daysJsonPath))
                throw new FileNotFoundException("days.json not found in LogDir.", daysJsonPath);
            if (!File.Exists(eventsCsvPath))
                throw new FileNotFoundException("events.csv not found in LogDir.", eventsCsvPath);

            if (string.IsNullOrWhiteSpace(backupDir))
            {
                string parent = Path.GetDirectoryName(logDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                backupDir = Path.Combine(parent ?? logDir, "network-log-backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", Inv));
            }
            else
            {
                backupDir = Path.GetFullPath(backupDir);
            }

            // 1. Ensure Backup with SHA-256 manifest before any mutation
            //    If a previous run left migration-in-progress.marker in backupDir, restore from verified backup first.
            bool restoredFromIncompleteMigration;
            bool backupCreatedNow = EnsureBackup(logDir, backupDir, out restoredFromIncompleteMigration);

            // Capture pre-run hashes
            var beforeHashes = ComputeDirectoryHashes(logDir);

            // 2. Process all YYYY-MM-DD.csv files in memory (stage output before commit)
            var csvFiles = Directory.GetFiles(logDir, "????-??-??.csv");
            Array.Sort(csvFiles, StringComparer.OrdinalIgnoreCase);

            var csvStatsByDay = new Dictionary<string, CsvDayStats>(StringComparer.Ordinal);
            var modifiedFiles = new List<string>();
            var stagedWrites = new List<KeyValuePair<string, string>>();
            int totalCounterResetsCleared = 0;
            int totalJitterRowsClamped = 0;

            foreach (string csvPath in csvFiles)
            {
                string dayName = Path.GetFileNameWithoutExtension(csvPath);
                DateTime dummyDate;
                if (!DateTime.TryParseExact(dayName, "yyyy-MM-dd", Inv, DateTimeStyles.None, out dummyDate))
                    continue;

                CsvDayStats stats = ProcessDayCsv(csvPath, dayName);
                csvStatsByDay[dayName] = stats;
                totalCounterResetsCleared += stats.CounterResetRowsCleared;
                totalJitterRowsClamped += stats.JitterRowsClamped;
                if (stats.FileModified)
                {
                    modifiedFiles.Add(Path.GetFileName(csvPath));
                    stagedWrites.Add(new KeyValuePair<string, string>(csvPath, stats.PendingContent));
                }
            }

            // 3. Process events.csv in memory
            int eventsBeforeCount, eventsAfterCount, lagsRemovedOverlap, lagsMergedCount, outagesMergedCount, downsMergedCount, sleepDownsConverted;
            bool eventsModified;
            string pendingEventsText;
            List<EventItem> cleanedEvents = ProcessEventsCsv(
                eventsCsvPath,
                out eventsBeforeCount,
                out eventsAfterCount,
                out lagsRemovedOverlap,
                out lagsMergedCount,
                out outagesMergedCount,
                out downsMergedCount,
                out sleepDownsConverted,
                convertLongDownsToResume,
                out eventsModified,
                out pendingEventsText);

            if (eventsModified)
            {
                modifiedFiles.Add("events.csv");
                stagedWrites.Add(new KeyValuePair<string, string>(eventsCsvPath, pendingEventsText));
            }

            // 4. Process days.json in memory
            int daysCount, daysPeaksUpdated, daysTrafficAdjusted, daysEventsAdjusted;
            string pendingDaysText;
            bool daysModified = ProcessDaysJson(
                daysJsonPath,
                csvStatsByDay,
                cleanedEvents,
                out daysCount,
                out daysPeaksUpdated,
                out daysTrafficAdjusted,
                out daysEventsAdjusted,
                out pendingDaysText);

            if (daysModified)
            {
                modifiedFiles.Add("days.json");
                stagedWrites.Add(new KeyValuePair<string, string>(daysJsonPath, pendingDaysText));
            }

            // 5. Commit all staged outputs atomically with migration marker & rollback on error
            string markerPath = Path.Combine(backupDir, MigrationMarkerFileName);
            if (stagedWrites.Count > 0)
            {
                CommitStagedWrites(logDir, backupDir, stagedWrites);
            }
            else if (File.Exists(markerPath))
            {
                File.Delete(markerPath);
            }

            // Capture post-run hashes
            var afterHashes = ComputeDirectoryHashes(logDir);

            var summary = new Dictionary<string, object>();
            summary["logDir"] = logDir;
            summary["backupDir"] = backupDir;
            summary["backupCreatedNow"] = backupCreatedNow;
            summary["restoredFromIncompleteMigration"] = restoredFromIncompleteMigration;
            summary["daysProcessed"] = daysCount;
            summary["csvFilesProcessed"] = csvStatsByDay.Count;
            summary["counterResetRowsCleared"] = totalCounterResetsCleared;
            summary["jitterRowsClamped"] = totalJitterRowsClamped;
            summary["eventsBeforeCount"] = eventsBeforeCount;
            summary["eventsAfterCount"] = eventsAfterCount;
            summary["lagsRemovedOverlappingOutage"] = lagsRemovedOverlap;
            summary["lagsCoalescedReduction"] = lagsMergedCount;
            summary["outagesCoalescedReduction"] = outagesMergedCount;
            summary["downsCoalescedReduction"] = downsMergedCount;
            summary["sleepDownsConvertedToResume"] = sleepDownsConverted;
            summary["daysPeaksUpdated"] = daysPeaksUpdated;
            summary["daysTrafficAdjusted"] = daysTrafficAdjusted;
            summary["daysEventsAdjusted"] = daysEventsAdjusted;
            summary["modifiedFilesCount"] = modifiedFiles.Count;
            summary["modifiedFiles"] = modifiedFiles;
            summary["beforeFileCount"] = beforeHashes.Count;
            summary["afterFileCount"] = afterHashes.Count;

            return SimpleJson.Serialize(summary, true);
        }

        static List<object> VerifyBackupManifest(string backupDir)
        {
            string manifestPath = Path.Combine(backupDir, "manifest-sha256.json");
            if (!Directory.Exists(backupDir) || !File.Exists(manifestPath))
                return null;

            string existingJson = File.ReadAllText(manifestPath, Utf8NoBom);
            var parsed = SimpleJson.Parse(existingJson) as Dictionary<string, object>;
            if (parsed == null || !parsed.ContainsKey("files") || !(parsed["files"] is List<object>))
                return null;

            var filesList = (List<object>)parsed["files"];
            foreach (object item in filesList)
            {
                var fobj = item as Dictionary<string, object>;
                if (fobj == null) continue;
                string name = Convert.ToString(fobj["name"], Inv);
                string expectedHash = Convert.ToString(fobj["sha256"], Inv);
                string bPath = Path.Combine(backupDir, name);
                if (!File.Exists(bPath))
                    throw new InvalidOperationException("Backup file missing from existing BackupDir: " + bPath);
                string actualHash = ComputeSha256(bPath);
                if (!string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Backup SHA-256 mismatch in existing BackupDir for " + name);
            }
            return filesList;
        }

        static void RestoreFromVerifiedBackup(string logDir, string backupDir, List<object> filesList)
        {
            foreach (object item in filesList)
            {
                var fobj = item as Dictionary<string, object>;
                if (fobj == null) continue;
                string name = Convert.ToString(fobj["name"], Inv);
                string expectedHash = Convert.ToString(fobj["sha256"], Inv);
                string bPath = Path.Combine(backupDir, name);
                string targetPath = Path.Combine(logDir, name);

                bool needsRestore = !File.Exists(targetPath);
                if (!needsRestore)
                {
                    string currentHash = ComputeSha256(targetPath);
                    needsRestore = !string.Equals(expectedHash, currentHash, StringComparison.OrdinalIgnoreCase);
                }

                if (needsRestore)
                {
                    string tmp = targetPath + ".restore.tmp";
                    File.Copy(bPath, tmp, true);
                    if (File.Exists(targetPath))
                        File.Replace(tmp, targetPath, null);
                    else
                        File.Move(tmp, targetPath);

                    string restoredHash = ComputeSha256(targetPath);
                    if (!string.Equals(expectedHash, restoredHash, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Failed to verify SHA-256 after restoring " + name + " from backup.");
                }
            }
        }

        static void CommitStagedWrites(string logDir, string backupDir, List<KeyValuePair<string, string>> stagedWrites)
        {
            string markerPath = Path.Combine(backupDir, MigrationMarkerFileName);
            File.WriteAllText(markerPath, DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", Inv), Utf8NoBom);

            var tmpPaths = new List<string>(stagedWrites.Count);
            try
            {
                // Stage all .tmp files before replacing any destination file
                for (int i = 0; i < stagedWrites.Count; i++)
                {
                    string targetPath = stagedWrites[i].Key;
                    string content = stagedWrites[i].Value;
                    string tmpPath = targetPath + ".tmp";
                    File.WriteAllText(tmpPath, content, Utf8NoBom);
                    tmpPaths.Add(tmpPath);
                }

                // Replace all destination files (days.json is last in stagedWrites)
                for (int i = 0; i < stagedWrites.Count; i++)
                {
                    string targetPath = stagedWrites[i].Key;
                    string tmpPath = tmpPaths[i];
                    if (File.Exists(targetPath))
                        File.Replace(tmpPath, targetPath, null);
                    else
                        File.Move(tmpPath, targetPath);
                }

                // Remove marker only after all files including days.json have been replaced
                if (File.Exists(markerPath))
                    File.Delete(markerPath);
            }
            catch
            {
                // Clean up any leftover .tmp files
                for (int i = 0; i < tmpPaths.Count; i++)
                {
                    try
                    {
                        if (File.Exists(tmpPaths[i]))
                            File.Delete(tmpPaths[i]);
                    }
                    catch { }
                }

                // Best-effort rollback of already-replaced files from verified backup;
                // keep migration-in-progress.marker in backupDir so a subsequent retry also restores before reading.
                try
                {
                    List<object> manifestFiles = VerifyBackupManifest(backupDir);
                    if (manifestFiles != null)
                        RestoreFromVerifiedBackup(logDir, backupDir, manifestFiles);
                }
                catch { }

                throw;
            }
        }

        static bool EnsureBackup(string logDir, string backupDir, out bool restoredFromIncompleteMigration)
        {
            restoredFromIncompleteMigration = false;
            string manifestPath = Path.Combine(backupDir, "manifest-sha256.json");
            string markerPath = Path.Combine(backupDir, MigrationMarkerFileName);
            List<object> filesList = VerifyBackupManifest(backupDir);
            if (filesList != null)
            {
                if (File.Exists(markerPath))
                {
                    RestoreFromVerifiedBackup(logDir, backupDir, filesList);
                    restoredFromIncompleteMigration = true;
                }
                return false;
            }

            Directory.CreateDirectory(backupDir);
            string[] sourceFiles = Directory.GetFiles(logDir);
            Array.Sort(sourceFiles, StringComparer.OrdinalIgnoreCase);

            var manifestFiles = new List<object>();
            foreach (string src in sourceFiles)
            {
                string fileName = Path.GetFileName(src);
                if (fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    continue;

                string dst = Path.Combine(backupDir, fileName);
                string srcHash = ComputeSha256(src);
                long size = new FileInfo(src).Length;

                File.Copy(src, dst, true);
                string dstHash = ComputeSha256(dst);
                if (!string.Equals(srcHash, dstHash, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("SHA-256 verification failed while backing up " + fileName);

                var entry = new Dictionary<string, object>();
                entry["name"] = fileName;
                entry["sizeBytes"] = size;
                entry["sha256"] = dstHash;
                manifestFiles.Add(entry);
            }

            var manifest = new Dictionary<string, object>();
            manifest["createdAtUtc"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", Inv);
            manifest["sourceLogDir"] = logDir;
            manifest["backupDir"] = backupDir;
            manifest["fileCount"] = manifestFiles.Count;
            manifest["files"] = manifestFiles;

            WriteTextAtomically(manifestPath, SimpleJson.Serialize(manifest, true));
            return true;
        }

        static List<FileHashEntry> ComputeDirectoryHashes(string dir)
        {
            string[] files = Directory.GetFiles(dir);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            var list = new List<FileHashEntry>();
            foreach (string f in files)
            {
                string name = Path.GetFileName(f);
                if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    continue;
                list.Add(new FileHashEntry
                {
                    Name = name,
                    SizeBytes = new FileInfo(f).Length,
                    Sha256 = ComputeSha256(f)
                });
            }
            return list;
        }

        public static string ComputeSha256(string filePath)
        {
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(filePath))
            {
                byte[] hash = sha.ComputeHash(fs);
                var sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                    sb.Append(hash[i].ToString("x2", Inv));
                return sb.ToString();
            }
        }

        static CsvDayStats ProcessDayCsv(string csvPath, string dayName)
        {
            var stats = new CsvDayStats { Day = dayName };
            string originalText = File.ReadAllText(csvPath, Utf8NoBom);
            string[] lines = originalText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);

            var sb = new StringBuilder(originalText.Length + 64);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (i == lines.Length - 1 && line.Length == 0)
                    break;

                if (i == 0 || string.IsNullOrWhiteSpace(line))
                {
                    sb.Append(line).Append("\r\n");
                    continue;
                }

                string[] p = line.Split(';');
                if (p.Length < 6)
                {
                    sb.Append(line).Append("\r\n");
                    continue;
                }

                stats.TotalRows++;
                string minute = p[0];
                long linkBps = ParseLong(p[5]);
                if (linkBps > 0)
                {
                    stats.LinkByMinute[minute] = linkBps;
                    if (linkBps == UsbRndisLinkBps)
                    {
                        if (stats.UsbLinkMinBps == 0 || linkBps < stats.UsbLinkMinBps) stats.UsbLinkMinBps = linkBps;
                        if (linkBps > stats.UsbLinkMaxBps) stats.UsbLinkMaxBps = linkBps;
                    }
                    else
                    {
                        if (stats.WiredLinkMinBps == 0 || linkBps < stats.WiredLinkMinBps) stats.WiredLinkMinBps = linkBps;
                        if (linkBps > stats.WiredLinkMaxBps) stats.WiredLinkMaxBps = linkBps;
                    }
                }

                if (string.IsNullOrEmpty(p[1]) && string.IsNullOrEmpty(p[2]) && string.IsNullOrEmpty(p[3]) && string.IsNullOrEmpty(p[4]))
                {
                    // Previously cleared counter-reset row
                    stats.CorruptedMinutes.Add(minute);
                    sb.Append(line).Append("\r\n");
                    continue;
                }

                long avgD = ParseLong(p[1]);
                long avgU = ParseLong(p[2]);
                long pkD = ParseLong(p[3]);
                long pkU = ParseLong(p[4]);

                // Rule 2a: Counter-reset spike (exceeds linkBps in bits/sec or > 1 Gbps)
                bool isCounterReset = (linkBps > 0 && (pkD > linkBps || pkU > linkBps || avgD > linkBps || avgU > linkBps))
                                      || pkD > MaxPhysicalLinkBps || pkU > MaxPhysicalLinkBps;
                if (isCounterReset)
                {
                    stats.CounterResetRowsCleared++;
                    stats.FalseBytesDownRemoved += pkD;
                    stats.FalseBytesUpRemoved += pkU;
                    stats.CorruptedMinutes.Add(minute);
                    p[1] = "";
                    p[2] = "";
                    p[3] = "";
                    p[4] = "";
                    sb.Append(string.Join(";", p)).Append("\r\n");
                    continue;
                }

                // Rule 2b: Timer-jitter 1-second spike (exceeds physical byte ceiling linkBps / 8)
                if (linkBps > 0)
                {
                    long ceiling = linkBps / 8L;
                    bool clamped = false;
                    if (pkD > ceiling) { pkD = ceiling; p[3] = pkD.ToString(Inv); clamped = true; }
                    if (pkU > ceiling) { pkU = ceiling; p[4] = pkU.ToString(Inv); clamped = true; }
                    if (avgD > ceiling) { avgD = ceiling; p[1] = avgD.ToString(Inv); clamped = true; }
                    if (avgU > ceiling) { avgU = ceiling; p[2] = avgU.ToString(Inv); clamped = true; }
                    if (clamped) stats.JitterRowsClamped++;
                }

                if (pkD > stats.MaxDownBps) { stats.MaxDownBps = pkD; stats.MaxDownAt = minute + ":00"; }
                if (pkU > stats.MaxUpBps) { stats.MaxUpBps = pkU; stats.MaxUpAt = minute + ":00"; }
                if (avgD > stats.MinDownBps) { stats.MinDownBps = avgD; stats.MinDownAt = minute + ":00"; }
                if (avgU > stats.MinUpBps) { stats.MinUpBps = avgU; stats.MinUpAt = minute + ":00"; }

                sb.Append(string.Join(";", p)).Append("\r\n");
            }

            string newText = sb.ToString();
            stats.CsvPath = csvPath;
            if (!string.Equals(originalText, newText, StringComparison.Ordinal))
            {
                stats.PendingContent = newText;
                stats.FileModified = true;
            }

            return stats;
        }

        static List<EventItem> ProcessEventsCsv(
            string eventsCsvPath,
            out int beforeCount,
            out int afterCount,
            out int lagsRemovedOverlap,
            out int lagsMergedCount,
            out int outagesMergedCount,
            out int downsMergedCount,
            out int sleepDownsConverted,
            bool convertLongDownsToResume,
            out bool fileModified,
            out string pendingEventsText)
        {
            string originalText = File.ReadAllText(eventsCsvPath, Utf8NoBom);
            string[] lines = originalText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            string header = lines.Length > 0 && !string.IsNullOrWhiteSpace(lines[0])
                ? lines[0]
                : "start;end;kind;bad;text";

            var rawEvents = new List<EventItem>();
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (string.IsNullOrWhiteSpace(line)) continue;
                string[] p = line.Split(';');
                if (p.Length < 5) continue;

                DateTime st, en;
                if (!DateTime.TryParseExact(p[0], "yyyy-MM-dd HH:mm:ss", Inv, DateTimeStyles.None, out st)) continue;
                if (!DateTime.TryParseExact(p[1], "yyyy-MM-dd HH:mm:ss", Inv, DateTimeStyles.None, out en)) continue;

                string kind = p[2];
                bool bad = p[3] == "1";
                string text = p.Length == 5 ? p[4] : string.Join(";", p, 4, p.Length - 4);

                var ev = new EventItem
                {
                    OriginalIndex = rawEvents.Count,
                    Start = st,
                    End = en,
                    Kind = kind,
                    Bad = bad,
                    Text = text,
                    Adapter = ExtractAdapter(text),
                    MaxPing = ExtractLagPing(text),
                    WarnMs = ExtractLagWarn(text),
                    HasRouterOk = text.IndexOf("роутер отвечал", StringComparison.Ordinal) >= 0,
                    GwIp = ExtractGwIp(text)
                };
                rawEvents.Add(ev);
            }

            beforeCount = rawEvents.Count;
            sleepDownsConverted = 0;

            // Step 4c (только по явному параметру): down >= 3600 с → resume (bad=0). Сон от отключения по длительности не отличить.
            foreach (var e in rawEvents)
            {
                if (convertLongDownsToResume && e.Kind == "down" && (e.End - e.Start).TotalSeconds >= 3600.0)
                {
                    e.Kind = "resume";
                    e.Bad = false;
                    e.Text = "После выхода из сна сеть поднялась за " + FmtDuration(e.End - e.Start) + " (" + e.Adapter + ")";
                    sleepDownsConverted++;
                }
            }

            // Step 4b-1: Sort and coalesce consecutive same-kind non-lag episodes (internet, gateway, down) with gap <= 30s
            var nonLags = new List<EventItem>();
            foreach (var e in rawEvents)
            {
                if (e.Kind != "lag") nonLags.Add(e.Clone());
            }
            nonLags.Sort(CompareEvents);

            outagesMergedCount = 0;
            downsMergedCount = 0;
            var mergedNonLags = new List<EventItem>();
            foreach (var e in nonLags)
            {
                if (mergedNonLags.Count > 0)
                {
                    var prev = mergedNonLags[mergedNonLags.Count - 1];
                    double gap = (e.Start - prev.End).TotalSeconds;
                    bool sameKind = string.Equals(prev.Kind, e.Kind, StringComparison.Ordinal);
                    bool mergeableKind = prev.Kind == "internet" || prev.Kind == "gateway" || prev.Kind == "down";
                    bool sameAdapter = prev.Kind != "down" || string.Equals(prev.Adapter, e.Adapter, StringComparison.Ordinal);

                    if (sameKind && mergeableKind && sameAdapter && prev.Start.Date == e.Start.Date && gap <= 30.0)
                    {
                        if (e.End > prev.End) prev.End = e.End;
                        prev.MergedCount++;
                        prev.HasRouterOk = prev.HasRouterOk || e.HasRouterOk;
                        if (string.IsNullOrEmpty(prev.GwIp) && !string.IsNullOrEmpty(e.GwIp))
                            prev.GwIp = e.GwIp;

                        prev.Text = FormatNonLagText(prev);
                        if (prev.Kind == "down") downsMergedCount++;
                        else outagesMergedCount++;
                        continue;
                    }
                }
                mergedNonLags.Add(e);
            }

            // Collect all outage/down/resume intervals for overlap checks against lag
            var blockingIntervals = new List<EventItem>();
            foreach (var e in mergedNonLags)
            {
                if (e.Kind == "internet" || e.Kind == "gateway" || e.Kind == "down" || e.Kind == "resume")
                    blockingIntervals.Add(e);
            }

            // Step 4a: Remove phantom lag records overlapping with any internet/gateway/down/resume
            lagsRemovedOverlap = 0;
            var validLags = new List<EventItem>();
            foreach (var e in rawEvents)
            {
                if (e.Kind != "lag") continue;
                bool overlaps = false;
                for (int i = 0; i < blockingIntervals.Count; i++)
                {
                    var b = blockingIntervals[i];
                    if (e.Start <= b.End && e.End >= b.Start)
                    {
                        overlaps = true;
                        break;
                    }
                }
                if (overlaps)
                {
                    lagsRemovedOverlap++;
                }
                else
                {
                    validLags.Add(e.Clone());
                }
            }

            validLags.Sort(CompareEvents);

            // Step 4b-2: Coalesce consecutive lag episodes with gap <= 30s (unless separated by an outage/down)
            lagsMergedCount = 0;
            var mergedLags = new List<EventItem>();
            foreach (var l in validLags)
            {
                if (mergedLags.Count > 0)
                {
                    var prev = mergedLags[mergedLags.Count - 1];
                    double gap = (l.Start - prev.End).TotalSeconds;
                    if (prev.Start.Date == l.Start.Date && gap <= 30.0)
                    {
                        DateTime candidateEnd = l.End > prev.End ? l.End : prev.End;
                        bool crossesOutage = false;
                        for (int i = 0; i < blockingIntervals.Count; i++)
                        {
                            var b = blockingIntervals[i];
                            if (prev.Start <= b.End && candidateEnd >= b.Start)
                            {
                                crossesOutage = true;
                                break;
                            }
                        }

                        if (!crossesOutage)
                        {
                            prev.End = candidateEnd;
                            if (l.MaxPing > prev.MaxPing) prev.MaxPing = l.MaxPing;
                            prev.MergedCount++;
                            if (prev.WarnMs <= 0) prev.WarnMs = l.WarnMs;
                            prev.Text = "Высокий пинг до " + prev.MaxPing.ToString(Inv) + Nbsp + "мс " + FmtDuration(prev.End - prev.Start)
                                + (prev.WarnMs > 0 ? " (порог " + prev.WarnMs.ToString(Inv) + Nbsp + "мс)" : "");
                            lagsMergedCount++;
                            continue;
                        }
                    }
                }
                mergedLags.Add(l);
            }

            var allCleaned = new List<EventItem>(mergedNonLags.Count + mergedLags.Count);
            allCleaned.AddRange(mergedNonLags);
            allCleaned.AddRange(mergedLags);
            allCleaned.Sort(CompareEvents);

            afterCount = allCleaned.Count;

            var sb = new StringBuilder(originalText.Length);
            sb.Append(header).Append("\r\n");
            foreach (var e in allCleaned)
            {
                sb.Append(e.Start.ToString("yyyy-MM-dd HH:mm:ss", Inv)).Append(';')
                  .Append(e.End.ToString("yyyy-MM-dd HH:mm:ss", Inv)).Append(';')
                  .Append(e.Kind).Append(';')
                  .Append(e.Bad ? "1" : "0").Append(';')
                  .Append(e.Text).Append("\r\n");
            }

            string newText = sb.ToString();
            fileModified = !string.Equals(originalText, newText, StringComparison.Ordinal);
            pendingEventsText = fileModified ? newText : null;

            return allCleaned;
        }

        static bool ProcessDaysJson(
            string daysJsonPath,
            Dictionary<string, CsvDayStats> csvStatsByDay,
            List<EventItem> cleanedEvents,
            out int daysCount,
            out int daysPeaksUpdated,
            out int daysTrafficAdjusted,
            out int daysEventsAdjusted,
            out string pendingDaysText)
        {
            string originalText = File.ReadAllText(daysJsonPath, Utf8NoBom);
            var rootObj = SimpleJson.Parse(originalText) as Dictionary<string, object>;
            if (rootObj == null || !rootObj.ContainsKey("days") || !(rootObj["days"] is List<object>))
                throw new InvalidDataException("Invalid days.json structure.");

            var daysList = (List<object>)rootObj["days"];
            daysCount = daysList.Count;
            daysPeaksUpdated = 0;
            daysTrafficAdjusted = 0;
            daysEventsAdjusted = 0;

            var orderedDays = new List<object>(daysList.Count);

            foreach (object item in daysList)
            {
                var d = item as Dictionary<string, object>;
                if (d == null) continue;

                string dayStr = GetString(d, "day");
                CsvDayStats csvStats;
                csvStatsByDay.TryGetValue(dayStr, out csvStats);

                long downBps = GetLong(d, "downBps");
                string downAt = GetString(d, "downAt");
                long upBps = GetLong(d, "upBps");
                string upAt = GetString(d, "upAt");
                long minDownBps = GetLong(d, "minuteDownBps");
                string minDownAt = GetString(d, "minuteDownAt");
                long minUpBps = GetLong(d, "minuteUpBps");
                string minUpAt = GetString(d, "minuteUpAt");
                long bytesDown = GetLong(d, "bytesDown");
                long bytesUp = GetLong(d, "bytesUp");
                long seconds = GetLong(d, "seconds");
                string adapter = GetString(d, "adapter");
                if (string.IsNullOrEmpty(adapter)) adapter = "Ethernet";

                long origDownBps = downBps, origUpBps = upBps, origMinDownBps = minDownBps, origMinUpBps = minUpBps;
                long origBytesDown = bytesDown, origBytesUp = bytesUp;

                // 1. Reconstruct adapter & link speed fields from CSV
                long wiredMin = csvStats != null ? csvStats.WiredLinkMinBps : 0L;
                long wiredMax = csvStats != null ? csvStats.WiredLinkMaxBps : 0L;
                long usbMin = csvStats != null ? csvStats.UsbLinkMinBps : 0L;
                long usbMax = csvStats != null ? csvStats.UsbLinkMaxBps : 0L;

                bool isUsb = string.Equals(adapter, "Ethernet 2", StringComparison.OrdinalIgnoreCase)
                             || adapter.IndexOf("USB", StringComparison.OrdinalIgnoreCase) >= 0
                             || adapter.IndexOf("RNDIS", StringComparison.OrdinalIgnoreCase) >= 0;

                if (wiredMin <= 0) wiredMin = GetLong(d, "wiredLinkMinBps");
                if (wiredMax <= 0) wiredMax = GetLong(d, "wiredLinkMaxBps");
                if (!isUsb)
                {
                    long existingLinkMin = GetLong(d, "linkMinBps");
                    long existingLinkMax = GetLong(d, "linkMaxBps");
                    if (wiredMin <= 0 && existingLinkMin > 0 && existingLinkMin != UsbRndisLinkBps) wiredMin = existingLinkMin;
                    if (wiredMax <= 0 && existingLinkMax > 0 && existingLinkMax != UsbRndisLinkBps) wiredMax = existingLinkMax;
                }

                string existingTransport = GetString(d, "transportKind");
                string transportKind = !string.IsNullOrEmpty(existingTransport) ? existingTransport : (isUsb ? "usb" : "wired");
                long linkMinBps = isUsb ? (usbMin > 0 ? usbMin : UsbRndisLinkBps) : wiredMin;
                long linkMaxBps = isUsb ? (usbMax > 0 ? usbMax : UsbRndisLinkBps) : wiredMax;

                // 2. Adjust false traffic from counter-reset spikes removed in CSV
                if (csvStats != null && (csvStats.FalseBytesDownRemoved > 0 || csvStats.FalseBytesUpRemoved > 0))
                {
                    if (bytesDown > csvStats.FalseBytesDownRemoved)
                        bytesDown -= csvStats.FalseBytesDownRemoved;
                    if (bytesUp > csvStats.FalseBytesUpRemoved)
                        bytesUp -= csvStats.FalseBytesUpRemoved;
                }

                // 3. Recompute or clamp daily speed peaks
                if (csvStats != null)
                {
                    string downMinKey = MinutePrefix(downAt);
                    string upMinKey = MinutePrefix(upAt);
                    string minDownMinKey = MinutePrefix(minDownAt);
                    string minUpMinKey = MinutePrefix(minUpAt);
                    bool peakFromCorruptedMinute = csvStats.CorruptedMinutes.Contains(downMinKey)
                                                   || csvStats.CorruptedMinutes.Contains(upMinKey)
                                                   || csvStats.CorruptedMinutes.Contains(minDownMinKey)
                                                   || csvStats.CorruptedMinutes.Contains(minUpMinKey)
                                                   || downBps > MaxPhysicalLinkBps
                                                   || upBps > MaxPhysicalLinkBps;

                    if (peakFromCorruptedMinute)
                    {
                        downBps = csvStats.MaxDownBps;
                        downAt = csvStats.MaxDownAt;
                        upBps = csvStats.MaxUpBps;
                        upAt = csvStats.MaxUpAt;
                        minDownBps = csvStats.MinDownBps;
                        minDownAt = csvStats.MinDownAt;
                        minUpBps = csvStats.MinUpBps;
                        minUpAt = csvStats.MinUpAt;
                    }
                    else
                    {
                        downBps = ClampToMinuteCeiling(downBps, downAt, csvStats, linkMaxBps);
                        upBps = ClampToMinuteCeiling(upBps, upAt, csvStats, linkMaxBps);
                        minDownBps = ClampToMinuteCeiling(minDownBps, minDownAt, csvStats, linkMaxBps);
                        minUpBps = ClampToMinuteCeiling(minUpBps, minUpAt, csvStats, linkMaxBps);
                    }
                }

                if (downBps != origDownBps || upBps != origUpBps || minDownBps != origMinDownBps || minUpBps != origMinUpBps)
                    daysPeaksUpdated++;
                if (bytesDown != origBytesDown || bytesUp != origBytesUp)
                    daysTrafficAdjusted++;

                // 4. Compute peakChannelBps at the minute of the daily peak
                string dominantAt = downBps >= upBps ? downAt : upAt;
                string dominantMin = MinutePrefix(dominantAt);
                long peakChannelBps = 0L;
                if (csvStats != null && !string.IsNullOrEmpty(dominantMin))
                {
                    long ch;
                    if (csvStats.LinkByMinute.TryGetValue(dominantMin, out ch) && ch > 0)
                        peakChannelBps = ch;
                }
                if (peakChannelBps <= 0)
                    peakChannelBps = linkMaxBps > 0 ? linkMaxBps : wiredMax;

                // 5. Recompute event counters strictly from cleaned events.csv
                int outages = 0;
                int outageSeconds = 0;
                int lags = 0;
                int disconnects = 0;
                int linkChanges = 0;

                for (int i = 0; i < cleanedEvents.Count; i++)
                {
                    var e = cleanedEvents[i];
                    if (e.Start.ToString("yyyy-MM-dd", Inv) != dayStr)
                        continue;

                    if (e.Kind == "internet" || e.Kind == "gateway")
                    {
                        outages++;
                        outageSeconds += Math.Max(1, (int)Math.Round((e.End - e.Start).TotalSeconds));
                    }
                    else if (e.Kind == "lag")
                    {
                        lags++;
                    }
                    else if (e.Kind == "down" && e.Bad)
                    {
                        disconnects++;
                    }
                    else if (e.Kind == "link")
                    {
                        linkChanges++;
                    }
                }

                int origOutages = (int)GetLong(d, "outages");
                int origOutageSec = (int)GetLong(d, "outageSeconds");
                int origLags = (int)GetLong(d, "lags");
                int origDisconnects = (int)GetLong(d, "disconnects");
                int origLinkChanges = (int)GetLong(d, "linkChanges");

                if (outages != origOutages || outageSeconds != origOutageSec || lags != origLags || disconnects != origDisconnects || linkChanges != origLinkChanges)
                    daysEventsAdjusted++;

                // Build ordered dictionary matching NetJournal.SaveDays fields
                var nd = new Dictionary<string, object>();
                nd["day"] = dayStr;
                nd["downBps"] = downBps;
                nd["downAt"] = downAt;
                nd["upBps"] = upBps;
                nd["upAt"] = upAt;
                nd["minuteDownBps"] = minDownBps;
                nd["minuteDownAt"] = minDownAt;
                nd["minuteUpBps"] = minUpBps;
                nd["minuteUpAt"] = minUpAt;
                nd["bytesDown"] = bytesDown;
                nd["bytesUp"] = bytesUp;
                nd["seconds"] = seconds;
                nd["linkMinBps"] = linkMinBps;
                nd["linkMaxBps"] = linkMaxBps;
                nd["peakChannelBps"] = peakChannelBps;
                nd["wiredLinkMinBps"] = wiredMin;
                nd["wiredLinkMaxBps"] = wiredMax;
                nd["adapter"] = adapter;
                nd["transportKind"] = transportKind;
                nd["pingSent"] = GetLong(d, "pingSent");
                nd["pingLost"] = GetLong(d, "pingLost");
                nd["pingSumMs"] = GetLong(d, "pingSumMs");
                nd["pingMaxMs"] = GetLong(d, "pingMaxMs");
                nd["gwSent"] = GetLong(d, "gwSent");
                nd["gwLost"] = GetLong(d, "gwLost");
                nd["outages"] = outages;
                nd["outageSeconds"] = outageSeconds;
                nd["lags"] = lags;
                nd["disconnects"] = disconnects;
                nd["linkChanges"] = linkChanges;

                // Preserve any additional future fields
                foreach (var kv in d)
                {
                    if (!nd.ContainsKey(kv.Key))
                        nd[kv.Key] = kv.Value;
                }

                orderedDays.Add(nd);
            }

            var newRoot = new Dictionary<string, object>();
            if (rootObj.ContainsKey("_help"))
                newRoot["_help"] = rootObj["_help"];
            else
                newRoot["_help"] = "Итоги сети по дням (виджет «Системные ресурсы»): пики за секунду и за минуту (байт/с), трафик (байт), скорость соединения (бит/с), пинг (мс) и перебои.";
            newRoot["days"] = orderedDays;

            foreach (var kv in rootObj)
            {
                if (!newRoot.ContainsKey(kv.Key))
                    newRoot[kv.Key] = kv.Value;
            }

            string newText = SimpleJson.Serialize(newRoot, true);
            bool modified = !string.Equals(originalText, newText, StringComparison.Ordinal);
            pendingDaysText = modified ? newText : null;

            return modified;
        }

        static long ClampToMinuteCeiling(long bps, string atTime, CsvDayStats csvStats, long fallbackLinkMaxBps)
        {
            if (bps <= 0) return 0;
            string minKey = MinutePrefix(atTime);
            long link = 0;
            if (!string.IsNullOrEmpty(minKey))
                csvStats.LinkByMinute.TryGetValue(minKey, out link);
            if (link <= 0)
                link = fallbackLinkMaxBps;
            if (link > 0)
            {
                long ceiling = link / 8L;
                if (bps > ceiling) return ceiling;
            }
            return bps;
        }

        static string MinutePrefix(string timeStr)
        {
            if (string.IsNullOrEmpty(timeStr)) return "";
            return timeStr.Length >= 5 ? timeStr.Substring(0, 5) : timeStr;
        }

        static int CompareEvents(EventItem a, EventItem b)
        {
            int c = DateTime.Compare(a.Start, b.Start);
            if (c != 0) return c;
            c = DateTime.Compare(a.End, b.End);
            if (c != 0) return c;
            return a.OriginalIndex.CompareTo(b.OriginalIndex);
        }

        static string FormatNonLagText(EventItem e)
        {
            TimeSpan dur = e.End - e.Start;
            if (e.Kind == "internet")
            {
                return "Нет интернета " + FmtDuration(dur)
                    + " (1.1.1.1 не отвечал" + (e.HasRouterOk ? ", роутер отвечал" : "")
                    + ") — сбой у провайдера или роутера";
            }
            if (e.Kind == "gateway")
            {
                return "Нет связи с роутером " + FmtDuration(dur)
                    + (!string.IsNullOrEmpty(e.GwIp) ? " (" + e.GwIp + " не отвечал)" : "")
                    + " — сбой в домашней сети";
            }
            if (e.Kind == "down")
            {
                return "Сеть отключалась на " + FmtDuration(dur) + " (" + e.Adapter + ")";
            }
            return e.Text;
        }

        // Matches Fmt.Duration and Fmt.Span in src/Fmt.cs
        public static string FmtDuration(TimeSpan s)
        {
            if (s.TotalSeconds < 60) return Math.Max(1, (int)Math.Round(s.TotalSeconds)).ToString(Inv) + Nbsp + "с";
            if (s.TotalMinutes < 10) return ((int)s.TotalMinutes).ToString(Inv) + Nbsp + "мин " + s.Seconds.ToString("00", Inv) + Nbsp + "с";
            return FmtSpan(s);
        }

        public static string FmtSpan(TimeSpan s)
        {
            if (s.TotalMinutes < 1) return "<" + Nbsp + "1" + Nbsp + "мин";
            if (s.TotalHours < 1) return ((int)s.TotalMinutes).ToString(Inv) + Nbsp + "мин";
            if (s.TotalDays < 1)
            {
                int h = (int)s.TotalHours, m = s.Minutes;
                return m > 0 ? h.ToString(Inv) + Nbsp + "ч " + m.ToString(Inv) + Nbsp + "мин" : h.ToString(Inv) + Nbsp + "ч";
            }
            int d = (int)s.TotalDays, hh = s.Hours;
            return hh > 0 ? d.ToString(Inv) + Nbsp + "д " + hh.ToString(Inv) + Nbsp + "ч" : d.ToString(Inv) + Nbsp + "д";
        }

        static string ExtractAdapter(string text)
        {
            if (string.IsNullOrEmpty(text)) return "Ethernet";
            Match m = RxTrailingAdapter.Match(text);
            return m.Success ? m.Groups[1].Value : "Ethernet";
        }

        static int ExtractLagPing(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            Match m = RxLagPing.Match(text);
            int v;
            if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, Inv, out v))
                return v;
            return 0;
        }

        static int ExtractLagWarn(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            Match m = RxLagWarn.Match(text);
            int v;
            if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, Inv, out v))
                return v;
            return 0;
        }

        static string ExtractGwIp(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            Match m = RxGwIp.Match(text);
            return m.Success ? m.Groups[1].Value : "";
        }

        static long ParseLong(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return 0L;
            long v;
            if (long.TryParse(s.Trim(), NumberStyles.Integer, Inv, out v)) return v;
            double d;
            if (double.TryParse(s.Trim(), NumberStyles.Float, Inv, out d)) return (long)Math.Round(d);
            return 0L;
        }

        static long GetLong(Dictionary<string, object> d, string key)
        {
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return 0L;
            if (v is long) return (long)v;
            if (v is int) return (int)v;
            if (v is double) return (long)Math.Round((double)v);
            return ParseLong(Convert.ToString(v, Inv));
        }

        static string GetString(Dictionary<string, object> d, string key)
        {
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return "";
            return Convert.ToString(v, Inv) ?? "";
        }

        static void WriteTextAtomically(string path, string content)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, content, Utf8NoBom);
            if (File.Exists(path))
                File.Replace(tmp, path, null);
            else
                File.Move(tmp, path);
        }
    }

    // Matches src/Json.cs formatting byte-for-byte
    public static class SimpleJson
    {
        public static object Parse(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            int i = 0;
            return ReadValue(text, ref i);
        }

        public static string Serialize(object value, bool indent)
        {
            var sb = new StringBuilder();
            WriteValue(sb, value, indent, 0);
            return sb.ToString();
        }

        static void SkipWs(string s, ref int i)
        {
            while (i < s.Length)
            {
                char c = s[i];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n') i++;
                else if (c == '/' && i + 1 < s.Length && s[i + 1] == '/')
                {
                    while (i < s.Length && s[i] != '\n') i++;
                }
                else break;
            }
        }

        static object ReadValue(string s, ref int i)
        {
            SkipWs(s, ref i);
            if (i >= s.Length) return null;
            char c = s[i];
            if (c == '{') return ReadObject(s, ref i);
            if (c == '[') return ReadArray(s, ref i);
            if (c == '"') return ReadString(s, ref i);
            if (c == 't' || c == 'f') return ReadBool(s, ref i);
            if (c == 'n') { i += 4; return null; }
            return ReadNumber(s, ref i);
        }

        static Dictionary<string, object> ReadObject(string s, ref int i)
        {
            var d = new Dictionary<string, object>();
            i++;
            while (true)
            {
                SkipWs(s, ref i);
                if (i >= s.Length) break;
                if (s[i] == '}') { i++; break; }
                if (s[i] == ',') { i++; continue; }
                string key = ReadString(s, ref i);
                SkipWs(s, ref i);
                if (i < s.Length && s[i] == ':') i++;
                d[key] = ReadValue(s, ref i);
            }
            return d;
        }

        static List<object> ReadArray(string s, ref int i)
        {
            var list = new List<object>();
            i++;
            while (true)
            {
                SkipWs(s, ref i);
                if (i >= s.Length) break;
                if (s[i] == ']') { i++; break; }
                if (s[i] == ',') { i++; continue; }
                list.Add(ReadValue(s, ref i));
            }
            return list;
        }

        static string ReadString(string s, ref int i)
        {
            if (s[i] != '"') return "";
            i++;
            var sb = new StringBuilder();
            while (i < s.Length)
            {
                char c = s[i++];
                if (c == '"') break;
                if (c == '\\' && i < s.Length)
                {
                    char e = s[i++];
                    switch (e)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (i + 4 <= s.Length)
                            {
                                int code;
                                if (int.TryParse(s.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code))
                                    sb.Append((char)code);
                                i += 4;
                            }
                            break;
                        default: sb.Append(e); break;
                    }
                }
                else sb.Append(c);
            }
            return sb.ToString();
        }

        static object ReadBool(string s, ref int i)
        {
            if (s.Substring(i).StartsWith("true", StringComparison.Ordinal)) { i += 4; return true; }
            if (s.Substring(i).StartsWith("false", StringComparison.Ordinal)) { i += 5; return false; }
            i++;
            return false;
        }

        static object ReadNumber(string s, ref int i)
        {
            int start = i;
            bool isFloat = false;
            while (i < s.Length)
            {
                char c = s[i];
                if ((c >= '0' && c <= '9') || c == '-' || c == '+') i++;
                else if (c == '.' || c == 'e' || c == 'E') { isFloat = true; i++; }
                else break;
            }
            string numStr = s.Substring(start, i - start);
            if (!isFloat)
            {
                long l;
                if (long.TryParse(numStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out l))
                    return l;
            }
            double d;
            double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out d);
            return d;
        }

        static void WriteValue(StringBuilder sb, object v, bool indent, int depth)
        {
            if (v == null) { sb.Append("null"); return; }
            if (v is bool) { sb.Append((bool)v ? "true" : "false"); return; }
            if (v is string) { WriteString(sb, (string)v); return; }
            if (v is int || v is long || v is short || v is byte)
            {
                sb.Append(Convert.ToInt64(v, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
                return;
            }
            if (v is double || v is float || v is decimal)
            {
                double d = Convert.ToDouble(v, CultureInfo.InvariantCulture);
                if (double.IsNaN(d) || double.IsInfinity(d)) d = 0;
                sb.Append(d.ToString("G", CultureInfo.InvariantCulture));
                return;
            }
            var dict = v as IDictionary;
            if (dict != null) { WriteObject(sb, dict, indent, depth); return; }
            var list = v as IList;
            if (list != null) { WriteArray(sb, list, indent, depth); return; }
            WriteString(sb, v.ToString());
        }

        static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.AppendFormat("\\u{0:x4}", (int)c);
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        static void WriteObject(StringBuilder sb, IDictionary dict, bool indent, int depth)
        {
            sb.Append('{');
            bool first = true;
            foreach (DictionaryEntry e in dict)
            {
                if (!first) sb.Append(',');
                if (indent) { sb.Append('\n'); Indent(sb, depth + 1); }
                WriteString(sb, e.Key.ToString());
                sb.Append(indent ? ": " : ":");
                WriteValue(sb, e.Value, indent, depth + 1);
                first = false;
            }
            if (!first && indent) { sb.Append('\n'); Indent(sb, depth); }
            sb.Append('}');
        }

        static void WriteArray(StringBuilder sb, IList list, bool indent, int depth)
        {
            sb.Append('[');
            for (int i = 0; i < list.Count; i++)
            {
                if (i > 0) sb.Append(',');
                if (indent) { sb.Append('\n'); Indent(sb, depth + 1); }
                WriteValue(sb, list[i], indent, depth + 1);
            }
            if (list.Count > 0 && indent) { sb.Append('\n'); Indent(sb, depth); }
            sb.Append(']');
        }

        static void Indent(StringBuilder sb, int depth)
        {
            sb.Append(' ', depth * 2);
        }
    }
}
