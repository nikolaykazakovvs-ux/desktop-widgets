using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using DesktopWidgets.Limits.Providers;

namespace DesktopWidgets.Limits.Core.Claude
{
    // Процессы запускает IProcessRunner, пути даёт IAppPaths.
    public sealed class ClaudeCollector
    {
        static readonly string[] DropEnv = { "CLAUDE", "ANTHROPIC" };   // внутри сессии Claude CLI ведёт себя иначе
        public const string LoginAction = "claude-login";

        readonly IProcessRunner runner;
        readonly IAppPaths paths;
        readonly ILog log;
        readonly Func<DateTime> utcNow;
        readonly IClaudeDuetReader duetReader;
        readonly IClaudeDuetCache duetCache;

        public ClaudeCollector(IProcessRunner runner, IAppPaths paths, ILog log, Func<DateTime> utcNow = null,
            IClaudeDuetReader duetReader = null, IClaudeDuetCache duetCache = null)
        {
            this.runner = runner;
            this.paths = paths;
            this.log = log;
            this.utcNow = utcNow ?? (() => DateTime.UtcNow);
            this.duetReader = duetReader;
            this.duetCache = duetCache;
        }

        public int AuthQueries { get; private set; }

        public ServiceSnapshot Collect(ServiceConfig svc, long generation) => Collect(svc, generation, null);

        public ServiceSnapshot Collect(ServiceConfig svc, long generation, Action<ServiceSnapshot> publishQuota)
        {
            var snap = NewSnap(svc, generation);
            try { return CollectCore(snap, svc, publishQuota); }
            finally { snap.LastAttemptAt ??= utcNow(); }
        }

        void AttachDuet(ServiceSnapshot snap, ServiceConfig svc, bool hasCliDuetRecord, ClaudeDuetCredit cliDuet)
        {
            if (snap.Status is not (SvcStatus.Ok or SvcStatus.Fixture)) return;
            if (hasCliDuetRecord)
            {
                ClaudeParser.AddDuet(snap, cliDuet, utcNow());
                return;
            }
            if (!svc.AllowDesktopSession || duetReader == null) return;
            try
            {
                DateTime now = utcNow();
                var result = duetReader.ReadWithStatus(now);
                var credit = result.Credit;
                DateTime? savedAt = null;
                if (result.CacheLocked && credit == null)
                    credit = duetCache?.Restore(now, out savedAt);
                else if (result.CacheRead)
                    duetCache?.Update(credit, now);
                ClaudeParser.AddDuet(snap, credit, now, savedAt);
            }
            catch (Exception ex) { log.Write("claude duet: " + ex.GetType().Name); }
        }

        static ServiceSnapshot NewSnap(ServiceConfig svc, long generation)
        {
            var s = new ServiceSnapshot { Id = "claude", Title = svc.Title, Generation = generation, ObservationTimeUnknown = true };
            PlanResolver.Apply(s, svc);
            return s;
        }

        ServiceSnapshot CollectCore(ServiceSnapshot snap, ServiceConfig svc, Action<ServiceSnapshot> publishQuota)
        {
            int timeoutMs = (int)Math.Clamp((long)svc.TimeoutSeconds * 1000, 1000L, int.MaxValue);
            string exe = runner.Resolve(svc.Command, "claude");
            if (exe == null)
            {
                if (TryDesktopHistory(snap, "Claude Code CLI не найден. Показано последнее наблюдение приложения Claude."))
                {
                    AttachDuet(snap, svc, false, null);
                    return snap;
                }
                return Fail(snap, SvcStatus.NoData, "нет CLI", "Claude Code CLI не найден.");
            }

            object data = ReadUsage(exe, timeoutMs, svc.MaxProcesses, out string guError);
            bool hasCliDuetRecord = ClaudeDuetCredit.TryRead(data, out var cliDuet);
            // An explicit CLI record also supersedes the saved credit when subscription windows are missing.
            if (hasCliDuetRecord) duetCache?.Update(cliDuet, utcNow());
            if (data != null && ClaudeParser.FillSubscriptionFromUsage(snap, data, utcNow().ToLocalTime()))
            {
                ApplyVerifiedCliTimestamp(snap, data, exe);
                FinishCliUsage(snap);
                AttachDuet(snap, svc, hasCliDuetRecord, cliDuet);
                EnrichAfterQuota(snap, svc, exe, timeoutMs, publishQuota);
                return snap;
            }
            log.Write("claude get_usage: " + (guError ?? "rate_limits недоступны"));

            var auth = runner.Run(new CliRequest { Exe = exe, Args = new[] { "auth", "status" },
                TimeoutMs = Math.Min(10000, timeoutMs), DropEnvPrefixes = DropEnv });
            // При отсутствии входа CLI может завершиться с ненулевым кодом и корректным JSON.
            var loggedIn = auth.StartError == null && !auth.TimedOut ? ClaudeParser.LoggedIn(auth.StdOut) : null;
            if (loggedIn == false)
            {
                snap.ActionId = LoginAction;
                snap.ActionLabel = "Войти в Claude Code";
                snap.Attention = true;
                if (TryDesktopHistory(snap, "Claude Code не подключён. Показано последнее наблюдение приложения Claude."))
                {
                    AttachDuet(snap, svc, hasCliDuetRecord, cliDuet);
                    return snap;
                }
                return Fail(snap, SvcStatus.Error, "нужен вход", "Войдите в Claude Code, чтобы увидеть лимиты подписки.");
            }

            var r = runner.Run(new CliRequest { Exe = exe,
                Args = new[] { "-p", "/usage", "--no-session-persistence", "--strict-mcp-config", "--safe-mode" },
                TimeoutMs = timeoutMs, MaxProcesses = svc.MaxProcesses, DropEnvPrefixes = DropEnv });
            if (!r.Ok)
            {
                snap.NetworkFailure = ProviderConnection.Failed(r.StdErr) || ProviderConnection.Failed(r.StdOut);
                return Fail(snap, SvcStatus.Error, "ошибка", snap.NetworkFailure
                    ? "Нет связи с сервером Claude." : "claude /usage: " + ProcessFailure(r));
            }
            snap.Bars.AddRange(ClaudeParser.ParseUsageText(r.StdOut, utcNow().ToLocalTime()));
            if (snap.Bars.Count == 0)
            {
                string message = loggedIn == true ? "Claude Code не вернул лимиты подписки."
                    : "Claude Code не вернул лимиты подписки. Не удалось проверить вход.";
                return Fail(snap, SvcStatus.NoData, "нет данных", message);
            }

            snap.Source = "claude /usage — лимиты тарифа Claude";
            FinishCliUsage(snap);
            AttachDuet(snap, svc, hasCliDuetRecord, cliDuet);
            EnrichAfterQuota(snap, svc, exe, timeoutMs, publishQuota);
            return snap;
        }

        static ServiceSnapshot Fail(ServiceSnapshot snap, SvcStatus status, string statusText, string message)
        {
            snap.Status = status; snap.StatusText = statusText; snap.Message = message;
            snap.Bars.Clear();
            snap.Extras.Clear();
            snap.Bars.AddRange(ClaudeParser.Placeholders());
            return snap;
        }

        static void FinishCliUsage(ServiceSnapshot snap)
        {
            // Ни get_usage, ни /usage не различают исходное измерение и чтение кэша.
            snap.Status = SvcStatus.Ok;
            snap.StatusText = snap.DataTime.HasValue
                ? Fmt.Clock(snap.DataTime.Value.ToLocalTime())
                : snap.Bars.Any(bar => bar.Used.HasValue) ? "время наблюдения неизвестно" : "нет значений";
        }

        const long MaxCliStateBytes = 16 * 1024 * 1024;
        const long MinValidEpochMs = 1577836800000L; // 2020-01-01T00:00:00Z
        static readonly (string Key, string PoolId, string WindowId)[] KnownLimits =
        {
            ("five_hour", "subscription.general", "five_hour"),
            ("seven_day", "subscription.general", "seven_day"),
            ("seven_day_opus", "subscription.opus", "seven_day"),
            ("seven_day_sonnet", "subscription.sonnet", "seven_day"),
            ("seven_day_cowork", "subscription.cowork", "seven_day"),
            ("seven_day_oauth_apps", "subscription.oauth_apps", "seven_day")
        };

        void ApplyVerifiedCliTimestamp(ServiceSnapshot snap, object data, string exe)
        {
            if (string.IsNullOrEmpty(exe) || exe.StartsWith("fixture:", StringComparison.Ordinal)) return;
            string statePath = paths.ClaudeCliStatePath();
            if (string.IsNullOrEmpty(statePath)) return;
            DateTime nowUtc = utcNow().ToUniversalTime();
            if (!TryReadVerifiedCliTimestamp(statePath, data, nowUtc, out DateTime measuredUtc, out var verifiedPairs)) return;
            snap.ObservationTimeUnknown = false;
            snap.DataTime = measuredUtc;
            foreach (var bar in snap.Bars)
                if (bar.Quota != null && verifiedPairs.Contains((bar.Quota.PoolId, bar.Quota.WindowId)))
                    bar.Quota.MeasuredAt = measuredUtc;
        }

        internal static bool TryReadVerifiedCliTimestamp(string statePath, object data, DateTime nowUtc,
            out DateTime measuredUtc, out HashSet<(string PoolId, string WindowId)> verifiedPairs)
        {
            measuredUtc = default;
            verifiedPairs = null;
            var rateLimits = Json.Obj(Json.Get(data, "rate_limits"));
            if (rateLimits == null) return false;
            try
            {
                var fi = new FileInfo(statePath);
                if (!fi.Exists || fi.Length <= 0 || fi.Length > MaxCliStateBytes) return false;
                using var fs = new FileStream(statePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(fs);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
                if (!doc.RootElement.TryGetProperty("cachedUsageUtilization", out var cached) || cached.ValueKind != JsonValueKind.Object) return false;
                if (!cached.TryGetProperty("fetchedAtMs", out var fetchedProp) || fetchedProp.ValueKind != JsonValueKind.Number
                    || !fetchedProp.TryGetDouble(out double fetchedMs) || !double.IsFinite(fetchedMs)
                    || fetchedMs < MinValidEpochMs || fetchedMs > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
                    return false;
                DateTime candidate = DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Floor(fetchedMs)).UtcDateTime;
                if (candidate > nowUtc.ToUniversalTime()) return false;
                if (!cached.TryGetProperty("utilization", out var cachedUtil) || cachedUtil.ValueKind != JsonValueKind.Object) return false;

                var matched = new HashSet<(string PoolId, string WindowId)>();
                foreach (var entry in KnownLimits)
                {
                    var fromUsage = ReadUsageWindow(rateLimits, entry.Key);
                    var fromState = ReadCachedWindow(cachedUtil, entry.Key);
                    if (fromUsage.Has != fromState.Has) return false;
                    if (!fromUsage.Has) continue;
                    if (Math.Abs(fromUsage.Util - fromState.Util) > 1e-6) return false;
                    if (fromUsage.ResetsAt.HasValue != fromState.ResetsAt.HasValue) return false;
                    if (fromUsage.ResetsAt.HasValue && Math.Abs((fromUsage.ResetsAt.Value.ToUniversalTime() - fromState.ResetsAt.Value.ToUniversalTime()).TotalSeconds) > 1.0)
                        return false;
                    matched.Add((entry.PoolId, entry.WindowId));
                }
                if (matched.Count == 0) return false;
                measuredUtc = candidate;
                verifiedPairs = matched;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return false;
            }
        }

        static (bool Has, double Util, DateTime? ResetsAt) ReadUsageWindow(IDictionary<string, object> rateLimits, string key)
        {
            if (Json.Obj(Json.Get(rateLimits, key)) == null) return (false, 0, null);
            double? util = Json.Num(Json.Get(rateLimits, key + ".utilization"));
            if (!util.HasValue || !double.IsFinite(util.Value) || util.Value < 0) return (false, 0, null);
            return (true, util.Value, Json.Time(Json.Get(rateLimits, key + ".resets_at")));
        }

        static (bool Has, double Util, DateTime? ResetsAt) ReadCachedWindow(JsonElement cachedUtil, string key)
        {
            if (!cachedUtil.TryGetProperty(key, out var w) || w.ValueKind != JsonValueKind.Object) return (false, 0, null);
            if (!w.TryGetProperty("utilization", out var u) || u.ValueKind != JsonValueKind.Number
                || !u.TryGetDouble(out double uv) || !double.IsFinite(uv) || uv < 0)
                return (false, 0, null);
            DateTime? resetsAt = null;
            if (w.TryGetProperty("resets_at", out var rp))
            {
                if (rp.ValueKind == JsonValueKind.String) resetsAt = Json.Time(rp.GetString());
                else if (rp.ValueKind == JsonValueKind.Number && rp.TryGetDouble(out double rn)) resetsAt = Json.Time(rn);
            }
            return (true, uv, resetsAt);
        }

        bool TryDesktopHistory(ServiceSnapshot snap, string message)
        {
            if (!ReadDesktopHistory(snap)) return false;
            snap.Source = "приложение Claude — история расхода";
            snap.Status = SvcStatus.Ok;
            snap.StatusText = Fmt.Clock(snap.DataTime.Value.ToLocalTime());
            snap.Attention = true;
            snap.Message = message;
            return true;
        }

        static string ProcessFailure(CliResult result)
        {
            if (result.StartError != null) return "не запустился";
            if (result.TimedOut) return "не ответил вовремя";
            return "код " + result.ExitCode;
        }

        // Служебный запрос get_usage: только чтение, в модель не уходит.
        object ReadUsage(string exe, int timeoutMs, int maxProcesses, out string error)
        {
            error = null;
            ICliSession s;
            try
            {
                s = runner.Start(new CliRequest { Exe = exe, TimeoutMs = timeoutMs, MaxProcesses = maxProcesses, DropEnvPrefixes = DropEnv,
                    Args = new[] { "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
                        "--no-session-persistence", "--strict-mcp-config", "--safe-mode" } });
            }
            catch (Exception) { error = "не запустился"; return null; }
            using (s)
            {
                try
                {
                    s.WriteLine(ClaudeUsage.ControlRequest);
                    var sw = Stopwatch.StartNew();
                    while (true)
                    {
                        long left = timeoutMs - sw.ElapsedMilliseconds;
                        if (left <= 0) { error = "нет ответа на get_usage"; break; }
                        string line = s.ReadLine((int)left, out bool timedOut);
                        if (line == null) { error = timedOut ? "нет ответа на get_usage" : "CLI завершился без ответа"; break; }
                        if (!ClaudeUsage.TryReadUsageResponse(line, out object data, out _)) continue;
                        if (data == null) error = "get_usage не вернул данные";
                        return data;
                    }
                }
                catch (Exception ex) { error = ex.GetType().Name; }
                return null;
            }
        }

        void EnrichAfterQuota(ServiceSnapshot snap, ServiceConfig svc, string exe, int timeoutMs, Action<ServiceSnapshot> publishQuota)
        {
            snap.LastAttemptAt = utcNow();
            if (snap.DataTime > snap.LastAttemptAt)
            {
                snap.DataTime = null;
                snap.ObservationTimeUnknown = true;
                snap.StatusText = "время неизвестно";
                foreach (var bar in snap.Bars)
                    if (bar.Quota != null) bar.Quota.MeasuredAt = null;
            }
            publishQuota?.Invoke(snap.Clone());
            try { EnrichPlan(snap, svc, exe, timeoutMs); }
            catch (Exception ex) { log.Write("claude auth status: " + ex.GetType().Name); }
        }

        void EnrichPlan(ServiceSnapshot snap, ServiceConfig svc, string exe, int timeoutMs)
        {
            if (!string.IsNullOrWhiteSpace(svc.Plan)) return;   // ручной тариф главнее — CLI не запускается
            // get_usage contains no stable account identity. Read the current plan after publishing quotas.
            AuthQueries++;
            var res = runner.Run(new CliRequest { Exe = exe, Args = new[] { "auth", "status", "--json" },
                TimeoutMs = Math.Min(10000, timeoutMs), DropEnvPrefixes = DropEnv });
            if (!res.Ok) { log.Write("claude auth status: " + ProcessFailure(res)); return; }
            var r = ClaudeParser.ParseAuth(res.StdOut);
            if (!r.Answered) return;
            snap.AutoPlan = r.Plan;
            snap.AutoPlanSource = r.Plan != null ? ClaudeParser.AuthSource : null;
            PlanResolver.Apply(snap, svc);
        }

        bool ReadDesktopHistory(ServiceSnapshot snap)
        {
            try
            {
                foreach (string path in paths.ClaudeDesktopHistoryCandidates().Where(File.Exists))
                {
                    try
                    {
                        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var sr = new StreamReader(fs, Encoding.UTF8);
                        if (ClaudeParser.FillFromDesktopHistory(snap, sr.ReadToEnd(), utcNow().ToLocalTime())) return true;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        log.Write("claude desktop history: " + ex.GetType().Name);
                    }
                }
            }
            catch (Exception ex)
            {
                log.Write("claude desktop history: " + ex.GetType().Name);
            }
            return false;
        }
    }
}
