using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using DesktopWidgets.Limits.Providers;

namespace DesktopWidgets.Limits.Core.Codex
{
    public sealed class CodexCollector
    {
        const int ActivityBudgetMs = 5000;
        readonly IProcessRunner runner;
        readonly ILog log;
        readonly Func<DateTime> utcNow;
        readonly Func<string, List<double[]>> readCreditHistory;

        public CodexCollector(IProcessRunner runner, ILog log, Func<DateTime> utcNow = null, Func<string, List<double[]>> readCreditHistory = null)
        {
            this.runner = runner;
            this.readCreditHistory = readCreditHistory;
            this.log = log;
            this.utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        public ServiceSnapshot Collect(ServiceConfig service, long generation) => Collect(service, generation, null, null);

        public ServiceSnapshot Collect(ServiceConfig service, long generation, Action<ServiceSnapshot> publishQuota, ServiceSnapshot previous)
        {
            var snapshot = new ServiceSnapshot
            {
                Id = "codex", Title = service.Title, Generation = generation, ObservationTimeUnknown = true,
                Source = "Codex app-server → " + CodexUsage.Method
            };
            PlanResolver.Apply(snapshot, service);
            try
            {
                CollectLimits(snapshot, service, publishQuota, previous);
            }
            catch (Exception ex)
            {
                log.Write("codex app-server: " + ex.GetType().Name);
                SetStatus(snapshot, SvcStatus.Error, "ошибка опроса", "Не удалось запустить или опросить Codex CLI.");
            }

            if (snapshot.Status == SvcStatus.Error && !snapshot.ForgetLastGood && snapshot.AccountScope != null &&
                snapshot.AccountScope == previous?.AccountScope) snapshot.Activity ??= previous.Activity?.AsStale();
            if (!snapshot.LastAttemptAt.HasValue) CompleteQuotaAttempt(snapshot);
            return snapshot;
        }

        void CompleteQuotaAttempt(ServiceSnapshot snapshot)
        {
            snapshot.LastAttemptAt = utcNow();
            if (snapshot.DataTime > snapshot.LastAttemptAt)
            {
                snapshot.DataTime = null;
                snapshot.ObservationTimeUnknown = true;
                snapshot.StatusText = "время неизвестно";
                foreach (var bar in snapshot.Bars)
                    if (bar.Quota != null) bar.Quota.MeasuredAt = null;
            }
        }

        void CollectLimits(ServiceSnapshot snapshot, ServiceConfig service, Action<ServiceSnapshot> publishQuota, ServiceSnapshot previous)
        {
            string exe = runner.Resolve(service.Command, "codex");
            if (exe == null)
            {
                SetStatus(snapshot, SvcStatus.NoData, "нет CLI", "Codex CLI не найден.");
                return;
            }

            int timeoutMs = (int)Math.Clamp((long)service.TimeoutSeconds * 1000, 1000, int.MaxValue);
            var elapsed = Stopwatch.StartNew();
            using var session = runner.Start(new CliRequest
            {
                Exe = exe, Args = new[] { "app-server" }, TimeoutMs = timeoutMs, MaxProcesses = service.MaxProcesses
            });
            var (initialized, initError) = Request(session, elapsed, timeoutMs, 1, "initialize",
                """{"clientInfo":{"name":"desktop_widgets_limits","title":"Desktop Widgets Limits","version":"0.1.0"}}""");
            if (initialized == null)
            {
                SetStatus(snapshot, SvcStatus.Error, "ошибка CLI", initError);
                return;
            }

            session.WriteLine("""{"method":"initialized"}""");
            var (account, accountError) = Request(session, elapsed, timeoutMs, 2, "account/read",
                """{"refreshToken":false}""", snapshot);
            if (account == null || !account.TryGetValue("account", out var login))
            {
                SetStatus(snapshot, SvcStatus.Error, "вход не проверен", accountError ?? "Codex CLI не вернул состояние входа.");
                return;
            }

            string accountType = Json.Get(login, "type") as string;
            bool? requiresAuth = Json.Bool(Json.Get(account, "requiresOpenaiAuth"));
            if (login == null && requiresAuth != false)
            {
                if (requiresAuth == true)
                {
                    snapshot.ForgetLastGood = true;
                    snapshot.ActionId = "codex-login";
                    snapshot.ActionLabel = "Войти в Codex";
                    snapshot.Attention = true;
                    SetStatus(snapshot, SvcStatus.Error, "нужен вход", "Для подписочных лимитов войдите в Codex через ChatGPT.");
                }
                else
                    SetStatus(snapshot, SvcStatus.Error, "вход не проверен", "Codex CLI не подтвердил состояние входа.");
                return;
            }
            if (login == null || accountType is "apiKey" or "amazonBedrock")
            {
                snapshot.ForgetLastGood = true;
                SetStatus(snapshot, SvcStatus.NoData, "подписка недоступна", "Текущее подключение Codex не предоставляет лимиты подписки ChatGPT.");
                return;
            }

            snapshot.AccountScope = ProviderAccount.Codex(login);
            bool sameAccount = snapshot.AccountScope != null && previous?.AccountScope == snapshot.AccountScope;
            var previousActivity = sameAccount ? previous.Activity : null;
            snapshot.CreditHistory = sameAccount ? previous.CreditHistory : null;
            var (usage, usageError) = Request(session, elapsed, timeoutMs, 3, CodexUsage.Method, snapshot: snapshot);
            if (usage == null)
            {
                SetStatus(snapshot, SvcStatus.Error, "лимиты недоступны", usageError);
                return;
            }

            var limits = CodexUsage.Parse(usage, utcNow());
            if (limits.Windows.Count == 0)
            {
                SetStatus(snapshot, SvcStatus.Error, "нет окон", "Codex не вернул окон лимитов для текущей подписки.");
            }
            else
            {
                snapshot.Bars.AddRange(limits.Windows.Select(window => ToBar(window, limits.MeasuredAt)));
                if (snapshot.Bars.Any(bar => bar.Used.HasValue))
                {
                    snapshot.DataTime = limits.MeasuredAt;
                    snapshot.ObservationTimeUnknown = false;
                    SetStatus(snapshot, SvcStatus.Ok, Fmt.Clock(limits.MeasuredAt), null);
                }
                else
                {
                    SetStatus(snapshot, SvcStatus.Ok, "нет значений", "Codex вернул окна без данных об использовании.");
                }
            }

            CodexCardDetails.Apply(snapshot, usage, limits, limits.MeasuredAt, balance =>
            {
                if (snapshot.AccountScope == null) return null;
                double now = CreditStats.Unix(limits.MeasuredAt);
                var samples = (snapshot.CreditHistory ?? readCreditHistory?.Invoke(snapshot.AccountScope) ?? new List<double[]>())
                    .Where(item => item[0] <= now && now - item[0] <= 8 * 86400).ToList();
                if (balance.HasValue && double.IsFinite(balance.Value) && balance >= 0 && (samples.Count == 0 || now - samples[^1][0] >= 600 || Math.Abs(samples[^1][1] - balance.Value) >= 0.5))
                    samples.Add(new[] { now, balance.Value });
                if (samples.Count > 3000) samples.RemoveRange(0, samples.Count - 3000);
                snapshot.CreditHistory = samples;
                return samples;
            }, true, false);
            snapshot.AutoPlan = limits.Plan;
            if (limits.Plan != null) snapshot.AutoPlanSource = CodexUsage.PlanSource;
            PlanResolver.Apply(snapshot, service);
            CompleteQuotaAttempt(snapshot);

            snapshot.Activity = previousActivity;
            publishQuota?.Invoke(snapshot.Clone());
            snapshot.Activity = ReadActivity(session, elapsed, timeoutMs, snapshot.LastAttemptAt.Value) ?? previousActivity?.AsStale();
        }

        CodexTokenActivity ReadActivity(ICliSession session, Stopwatch elapsed, int timeoutMs, DateTime quotaAttempt)
        {
            long start = elapsed.ElapsedMilliseconds;
            int activityDeadline = (int)Math.Min(timeoutMs, start + ActivityBudgetMs);
            if (activityDeadline <= start + 200) return null;
            try
            {
                var (activity, _) = Request(session, elapsed, activityDeadline, 4, CodexTokenActivity.Method, "{}");
                if (activity == null) return null;
                DateTime observed = utcNow();
                return CodexTokenActivity.Parse(activity, observed >= quotaAttempt ? observed : null);
            }
            catch (Exception ex)
            {
                log.Write("codex activity: " + ex.GetType().Name);
                return null;
            }
        }

        static (IDictionary<string, object> Result, string Error) Request(ICliSession session, Stopwatch elapsed,
            int timeoutMs, int id, string method, string parameters = null, ServiceSnapshot snapshot = null)
        {
            string payload = parameters == null ? "" : ",\"params\":" + parameters;
            session.WriteLine($$"""{"method":"{{method}}","id":{{id}}{{payload}}}""");
            while (elapsed.ElapsedMilliseconds < timeoutMs)
            {
                int remaining = (int)Math.Max(0, timeoutMs - elapsed.ElapsedMilliseconds);
                string line = session.ReadLine(remaining, out bool timedOut);
                if (line == null)
                    return (null, timedOut ? "Codex CLI не ответил вовремя." : "Codex CLI завершился без ответа.");

                object response = Json.TryParse(line);
                if (Json.Get(response, "method") != null || Json.Get(response, "id") is not int responseId || responseId != id) continue;
                if (Json.Get(response, "error") != null)
                {
                    if (snapshot != null) snapshot.NetworkFailure = ProviderConnection.Failed(Json.Get(response, "error.message") as string);
                    return (null, snapshot?.NetworkFailure == true ? "Нет связи с сервером Codex." : "Codex CLI отклонил запрос.");
                }
                var result = Json.Obj(Json.Get(response, "result"));
                return result == null ? (null, "Codex CLI вернул нераспознанный ответ.") : (result, null);
            }
            return (null, "Codex CLI не ответил вовремя.");
        }

        static LimitBar ToBar(ProviderWindow window, DateTime measuredAt)
        {
            var quota = QuotaObservation.Create("codex", window.PoolId, window.WindowId,
                window.DurationSeconds, window.UsedPercent, window.ResetsAt);
            if (quota != null && window.UsedPercent.HasValue) quota.MeasuredAt = measuredAt;
            string chip = window.WindowId switch
            {
                "five_hour" => "5" + Fmt.Nbsp + "ч",
                "seven_day" => "7" + Fmt.Nbsp + "д",
                "daily" => "1" + Fmt.Nbsp + "д",
                _ => window.DurationSeconds.HasValue ? Fmt.Duration(window.DurationSeconds.Value) : "—"
            };
            string word = window.WindowId == "seven_day" ? "неделя" : window.WindowId == "five_hour" ? "окно 5 часов" : "окно " + chip;
            string title = window.Name != null ? window.Name + " · " + word
                : window.WindowId == "seven_day" ? "Неделя · Codex и «Работа»" : window.WindowId == "five_hour" ? "Окно 5 часов" : "Лимит · " + word;
            string tip = window.Name == null ? "Общий лимит тарифа для Codex, режима «Работа», агентов рабочей области и ChatGPT для Excel. Диалоги в режиме «Чат» не учитываются." : null;
            if (!string.IsNullOrWhiteSpace(window.Model))
                tip = (tip == null ? "" : tip + "\n") + "Модель: " + window.Model;
            bool idle = ProviderWindow.IsIdle(window.UsedPercent, window.ResetsAt, window.DurationMinutes, measuredAt);
            return new LimitBar { Chip = chip, Label = title, Used = window.UsedPercent, ResetsAt = idle ? null : window.ResetsAt,
                Note = idle ? "окно не начато" : null, Quota = quota, Tip = tip };
        }

        static void SetStatus(ServiceSnapshot snapshot, SvcStatus status, string text, string message)
        {
            snapshot.Status = status;
            snapshot.StatusText = text;
            snapshot.Message = message;
        }
    }
}
