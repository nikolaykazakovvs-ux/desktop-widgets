using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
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

        public ClaudeCollector(IProcessRunner runner, IAppPaths paths, ILog log, Func<DateTime> utcNow = null)
        {
            this.runner = runner;
            this.paths = paths;
            this.log = log;
            this.utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        public int AuthQueries { get; private set; }

        public ServiceSnapshot Collect(ServiceConfig svc, long generation) => Collect(svc, generation, null);

        public ServiceSnapshot Collect(ServiceConfig svc, long generation, Action<ServiceSnapshot> publishQuota)
        {
            var snap = NewSnap(svc, generation);
            try { return CollectCore(snap, svc, publishQuota); }
            finally { snap.LastAttemptAt ??= utcNow(); }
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
                    return snap;
                return Fail(snap, SvcStatus.NoData, "нет CLI", "Claude Code CLI не найден.");
            }

            object data = ReadUsage(exe, timeoutMs, svc.MaxProcesses, out string guError);
            if (data != null && ClaudeParser.FillFromUsage(snap, data, utcNow().ToLocalTime()))
            {
                FinishCliUsage(snap);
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
                    return snap;
                return Fail(snap, SvcStatus.NoData, "нужен вход", "Войдите в Claude Code, чтобы увидеть лимиты подписки.");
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
            snap.StatusText = snap.Bars.Any(bar => bar.Used.HasValue) ? "время наблюдения неизвестно" : "нет значений";
        }

        bool TryDesktopHistory(ServiceSnapshot snap, string message)
        {
            string history = ReadDesktopHistory();
            if (history == null || !ClaudeParser.FillFromDesktopHistory(snap, history, utcNow().ToLocalTime()))
                return false;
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

        string ReadDesktopHistory()
        {
            try
            {
                string path = paths.ClaudeDesktopHistoryCandidates().Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
                if (path == null) return null;
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                return sr.ReadToEnd();
            }
            catch (Exception ex)
            {
                log.Write("claude desktop history: " + ex.GetType().Name);
                return null;
            }
        }
    }
}
