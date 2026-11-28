using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using DesktopWidgets.Limits.Providers;

namespace DesktopWidgets.Limits.Core.Kimi
{
    public sealed class KimiCollector : IDisposable
    {
        static readonly HttpClient Loopback = new HttpClient(new HttpClientHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false
        }) { MaxResponseContentBufferSize = 65536 };

        readonly IProcessRunner runner;
        readonly ILog log;
        readonly Func<DateTime> utcNow;
        readonly HttpClient http;
        readonly object gate = new object();
        (ICliSession Session, CancellationTokenSource Budget)? active;
        bool disposed;

        public KimiCollector(IProcessRunner runner, ILog log, Func<DateTime> utcNow = null)
            : this(runner, log, Loopback, utcNow) { }

        internal KimiCollector(IProcessRunner runner, ILog log, HttpClient http, Func<DateTime> utcNow)
        {
            this.runner = runner;
            this.log = log;
            this.http = http;
            this.utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        public ServiceSnapshot Collect(ServiceConfig service, long generation) => Collect(service, generation, null);

        public ServiceSnapshot Collect(ServiceConfig service, long generation, Action<ServiceSnapshot> publishQuota)
        {
            var snapshot = new ServiceSnapshot
            {
                Id = "kimi", Title = service.Title, Generation = generation, ObservationTimeUnknown = true,
                Status = SvcStatus.NoData,
                Source = "Kimi Code Web → " + KimiUsage.UsagePath
            };
            PlanResolver.Apply(snapshot, service);
            try { CollectLimits(service, snapshot, publishQuota); }
            catch (OperationCanceledException)
            {
                SetStatus(snapshot, SvcStatus.Error, "тайм-аут", "Kimi Code не вернул лимиты вовремя.");
            }
            catch (Exception ex)
            {
                log.Write("kimi: " + ex.GetType().Name);
                SetStatus(snapshot, SvcStatus.Error, "ошибка опроса", "Не удалось опросить Kimi Code.");
            }
            CompleteAttempt(snapshot);
            return snapshot;
        }

        void CompleteAttempt(ServiceSnapshot snapshot)
        {
            snapshot.LastAttemptAt ??= utcNow();
            if (snapshot.DataTime > snapshot.LastAttemptAt)
            {
                snapshot.DataTime = null;
                snapshot.ObservationTimeUnknown = true;
                snapshot.StatusText = "время неизвестно";
                foreach (var bar in snapshot.Bars) bar.Quota.MeasuredAt = null;
            }
        }

        void CollectLimits(ServiceConfig service, ServiceSnapshot snapshot, Action<ServiceSnapshot> publishQuota)
        {
            if (!service.StartServer)
            {
                SetStatus(snapshot, SvcStatus.NoData, "сервер отключён", "Запуск локального сервера Kimi Code отключён в настройках.");
                return;
            }
            string exe = runner.Resolve(service.Command, "kimi");
            if (exe == null)
            {
                snapshot.ForgetLastGood = true;
                SetStatus(snapshot, SvcStatus.NoData, "нет CLI", "Kimi Code CLI не найден.");
                return;
            }

            int timeoutMs = (int)Math.Clamp((long)service.TimeoutSeconds * 1000, 1000, int.MaxValue);
            using var budget = new CancellationTokenSource(timeoutMs);
            var elapsed = Stopwatch.StartNew();
            var directory = Directory.CreateTempSubdirectory("limits-kimi-");
            ICliSession session = null;
            try
            {
                lock (gate)
                {
                    if (disposed || active.HasValue) return;
                    session = runner.Start(new CliRequest
                    {
                        Exe = exe, Args = new[] { "web", "--json", "--host", "127.0.0.1", "--port", "0" },
                        WorkingDirectory = directory.FullName, TerminateOnDispose = true, TimeoutMs = timeoutMs
                    });
                    active = (session, budget);
                }

                int left = (int)Math.Max(0, timeoutMs - elapsed.ElapsedMilliseconds);
                string line = session.ReadLine(left, out bool timedOut);
                if (timedOut) throw new OperationCanceledException();
                var ready = Json.TryParse(line);
                if (!TryReadEndpoint(ready, out Uri origin, out string token))
                {
                    SetStatus(snapshot, SvcStatus.Error, "сервер недоступен", "Kimi Code не запустил локальный сервер в режиме web --json.");
                    return;
                }
                ReadUsage(origin, token, budget.Token, snapshot, service, publishQuota);
            }
            finally
            {
                lock (gate)
                {
                    if (active.HasValue && active.Value.Session == session) StopActive();
                }
                try { directory.Delete(recursive: true); }
                catch (IOException) { log.Write("kimi: временный каталог занят"); }
                catch (UnauthorizedAccessException) { log.Write("kimi: не удалось удалить временный каталог"); }
            }
        }

        static bool TryReadEndpoint(object ready, out Uri origin, out string token)
        {
            token = Json.Get(ready, "token") as string;
            return Uri.TryCreate(Json.Get(ready, "origin") as string, UriKind.Absolute, out origin)
                && origin.Scheme == Uri.UriSchemeHttp && origin.Host == "127.0.0.1" && origin.Port > 0
                && origin.PathAndQuery == "/" && origin.UserInfo == "" && origin.Fragment == ""
                && !string.IsNullOrWhiteSpace(token) && token.Length <= 512;
        }

        void ReadUsage(Uri origin, string token, CancellationToken budget, ServiceSnapshot snapshot, ServiceConfig service,
            Action<ServiceSnapshot> publishQuota)
        {
            object usage;
            try { usage = Get(origin, KimiUsage.UsagePath, token, budget); }
            catch (HttpRequestException)
            {
                SetStatus(snapshot, SvcStatus.Error, "лимиты недоступны", "Kimi Code не вернул данные о лимитах.");
                ReadUserInfo(origin, token, budget, snapshot, service);
                return;
            }
            DateTime observed = utcNow();
            bool needsLogin = KimiUsage.UsageRequiresLogin(usage);
            if (!needsLogin && Json.Get(usage, "data.kind") as string == "error" && Json.Get(usage, "data.status") == null)
                needsLogin = KimiUsage.NeedsLogin(KimiUsage.ManagedStatusOf(Get(origin, KimiUsage.AuthPath, token, budget)));
            if (needsLogin)
            {
                snapshot.ForgetLastGood = true;
                snapshot.ActionId = "kimi-login";
                snapshot.ActionLabel = "Войти в Kimi Code";
                snapshot.Attention = true;
                SetStatus(snapshot, SvcStatus.NoData, "нет входа в CLI",
                    "Для чтения квот нужен вход в Kimi Code CLI. Вход в приложение Kimi проверяется отдельно.");
                return;
            }
            var quota = KimiUsage.ParseServer(usage, out _);
            if (quota == null)
            {
                snapshot.NetworkFailure = Json.Num(Json.Get(usage, "data.status")) is 502 or 503 or 504
                    || ProviderConnection.Failed(Json.Get(usage, "data.message") as string);
                SetStatus(snapshot, SvcStatus.Error, "лимиты недоступны", "Kimi Code не вернул данные о лимитах.");
                ReadUserInfo(origin, token, budget, snapshot, service);
                return;
            }

            AddWindow(snapshot, quota.Limit5h, KimiUsage.CodePool, "five_hour", 18000, "5" + Fmt.Nbsp + "ч", "Окно 5 часов · Kimi Code", observed);
            AddWindow(snapshot, quota.Limit7d, KimiUsage.CodePool, "seven_day", 604800, "7" + Fmt.Nbsp + "д", "Неделя · Kimi Code", observed);
            var month = AddWindow(snapshot, quota.MonthTotal, KimiUsage.SharedPool, "month", null, "мес", "Месяц · общий лимит подписки", observed);
            if (month != null) month.Parts = KimiCardDetails.MonthParts(quota);
            AddBooster(snapshot, quota.Booster);
            if (snapshot.Bars.Count == 0)
            {
                SetStatus(snapshot, SvcStatus.NoData, "нет окон", "Kimi Code не вернул окон для этой подписки.");
                return;
            }
            snapshot.DataTime = observed;
            snapshot.ObservationTimeUnknown = false;
            SetStatus(snapshot, SvcStatus.Ok, Fmt.Clock(observed), null);
            CompleteAttempt(snapshot);
            publishQuota?.Invoke(snapshot.Clone());
            ReadUserInfo(origin, token, budget, snapshot, service);
        }

        void ReadUserInfo(Uri origin, string token, CancellationToken budget, ServiceSnapshot snapshot, ServiceConfig service)
        {
            using var levelBudget = CancellationTokenSource.CreateLinkedTokenSource(budget);
            levelBudget.CancelAfter(3000);
            try
            {
                var info = Get(origin, KimiUsage.LevelPath, token, levelBudget.Token);
                snapshot.AccountScope = ProviderAccount.Kimi(info);
                string level = KimiUsage.ParseLevel(info);
                if (level != null)
                {
                    snapshot.AutoPlan = level;
                    snapshot.AutoPlanIsLevel = true;
                    snapshot.AutoPlanSource = "Kimi Code · уровень аккаунта";
                    PlanResolver.Apply(snapshot, service);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
            {
                log.Write("kimi userinfo: " + ex.GetType().Name);
            }
        }

        object Get(Uri origin, string path, string token, CancellationToken budget)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = http.Send(request, budget);
            if (path == KimiUsage.UsagePath && !response.IsSuccessStatusCode)
                return new Dictionary<string, object> { ["data"] = new Dictionary<string, object>
                    { ["kind"] = "error", ["status"] = (int)response.StatusCode } };
            if (!response.IsSuccessStatusCode) return null;
            return Json.TryParse(response.Content.ReadAsStringAsync(budget).GetAwaiter().GetResult());
        }

        static LimitBar AddWindow(ServiceSnapshot snapshot, KimiEntry entry, string pool, string window, long? duration,
            string chip, string label, DateTime observed)
        {
            if (entry == null) return null;
            double used = entry.UsedRatio * 100;
            var quota = QuotaObservation.Create("kimi", pool, window, duration, used, entry.ResetAt);
            quota.MeasuredAt = observed;
            var bar = new LimitBar { Chip = chip, Label = label, Used = used, ResetsAt = entry.ResetAt, Quota = quota };
            snapshot.Bars.Add(bar);
            return bar;
        }

        static void AddBooster(ServiceSnapshot snapshot, KimiBooster booster)
        {
            if (booster == null || !double.IsFinite(booster.LeftCents) || !double.IsFinite(booster.TotalCents)
                || booster.LeftCents < 0 || booster.TotalCents < 0 || booster.Currency.Length != 3
                || !booster.Currency.All(c => c is >= 'A' and <= 'Z')) return;
            snapshot.Extras.Add(KimiCardDetails.BoosterItem(booster));
        }

        static void SetStatus(ServiceSnapshot snapshot, SvcStatus status, string text, string message)
        {
            snapshot.Status = status;
            snapshot.StatusText = text;
            snapshot.Message = message;
        }

        void StopActive()
        {
            var owned = active.Value;
            active = null;
            owned.Budget.Cancel();
            owned.Session.Dispose();
        }

        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
                if (active.HasValue) StopActive();
            }
        }
    }
}
