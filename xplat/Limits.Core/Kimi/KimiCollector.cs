using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.Threading.Tasks;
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
        sealed class Server(string executable, DirectoryInfo directory, ICliSession session)
        {
            public readonly string Executable = executable;
            public readonly DirectoryInfo Directory = directory;
            public readonly ICliSession Session = session;
            public readonly CancellationTokenSource Lifetime = new();
            public Uri Origin;
            public string Token;
        }
        Server active;
        readonly object poll = new();
        bool disposed;
        Task cleanup = Task.CompletedTask;
        readonly string workspaceRoot;

        DirectoryInfo CreateWorkspace()
        {
            if (workspaceRoot == null) return Directory.CreateTempSubdirectory("limits-kimi-");
            using var owner = Process.GetCurrentProcess();
            string name = $"limits-kimi-{owner.Id}-{owner.StartTime.ToUniversalTime().Ticks}-{Guid.NewGuid():N}";
            string path = Path.Combine(workspaceRoot, name);
            return OperatingSystem.IsWindows() ? Directory.CreateDirectory(path) :
                Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        void RecoverWorkspaces()
        {
            // Only scan this configuration's namespace. Old unmarked system temp directories
            // cannot be safely attributed to this widget.
            foreach (var dir in new DirectoryInfo(workspaceRoot).EnumerateDirectories("limits-kimi-*"))
            {
                var parts = dir.Name.Split('-');
                if (parts.Length != 5 || !int.TryParse(parts[2], out int pid) || pid <= 0 ||
                    !long.TryParse(parts[3], out long birth) || birth <= 0 || !Guid.TryParseExact(parts[4], "N", out _)) continue;
                try
                {
                    if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    try
                    {
                        using var owner = Process.GetProcessById(pid);
                        if (owner.StartTime.ToUniversalTime().Ticks - birth < TimeSpan.TicksPerMinute) continue;
                    }
                    catch (ArgumentException) { } // owner exited
                    DeleteDirectory(dir);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
                { log.Write("kimi: " + ex.GetType().Name); }
            }
        }

        public KimiCollector(IProcessRunner runner, ILog log, Func<DateTime> utcNow = null, string workspaceRoot = null)
            : this(runner, log, Loopback, utcNow, workspaceRoot) { }

        internal KimiCollector(IProcessRunner runner, ILog log, HttpClient http, Func<DateTime> utcNow, string workspaceRoot = null)
        {
            this.runner = runner;
            this.log = log;
            this.http = http;
            this.workspaceRoot = workspaceRoot;
            if (workspaceRoot != null)
            {
                try { RecoverWorkspaces(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { log.Write("kimi: " + ex.GetType().Name); }
            }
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
            try { lock (poll) CollectLimits(service, snapshot, publishQuota); }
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
                ResetServer();
                SetStatus(snapshot, SvcStatus.NoData, "сервер отключён", "Запуск локального сервера Kimi Code отключён в настройках.");
                return;
            }
            string exe = runner.Resolve(service.Command, "kimi");
            if (exe == null)
            {
                ResetServer();
                snapshot.ForgetLastGood = true;
                SetStatus(snapshot, SvcStatus.NoData, "нет CLI", "Kimi Code CLI не найден.");
                return;
            }

            int timeoutMs = (int)Math.Clamp((long)service.TimeoutSeconds * 1000, 1000, int.MaxValue);
            int startupMs = Math.Max(45000, timeoutMs);
            Server server;
            CancellationToken lifetime;
            Server stale = null;
            lock (gate)
            {
                if (active != null && (active.Executable != exe || !active.Session.IsAlive))
                { stale = active; active = null; }
            }
            if (stale != null) Release(stale);
            lock (gate)
            {
                if (disposed) throw new OperationCanceledException();
                if (active == null)
                {
                    var directory = CreateWorkspace();
                    try
                    {
                        active = new Server(exe, directory, runner.Start(new CliRequest
                        {
                            Exe = exe, Args = new[] { "web", "--json", "--host", "127.0.0.1", "--port", "0" },
                            WorkingDirectory = directory.FullName, TerminateOnDispose = true, TimeoutMs = startupMs,
                            ReadOnlyStartupLine = true, StopOnParentExit = true
                        }));
                    }
                    catch { DeleteDirectory(directory); throw; }
                }
                server = active;
                lifetime = server.Lifetime.Token;
            }
            try
            {
                if (server.Origin == null)
                {
                    string line = server.Session.ReadLine(startupMs, out bool timedOut);
                    if (timedOut) throw new OperationCanceledException();
                    if (!TryReadEndpoint(Json.TryParse(line), out server.Origin, out server.Token))
                    {
                        Stop(server);
                        SetStatus(snapshot, SvcStatus.Error, "сервер недоступен", "Kimi Code не запустил локальный сервер в режиме web --json.");
                        return;
                    }
                }
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                budget.CancelAfter(timeoutMs);
                ReadUsage(server.Origin, server.Token, budget.Token, snapshot, service, publishQuota);
            }
            catch
            {
                Stop(server);
                throw;
            }
        }

        void Stop(Server server)
        {
            lock (gate) { if (active != server) return; active = null; }
            Release(server);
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
                ResetServer();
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
                SetStatus(snapshot, SvcStatus.Error, "нет входа в CLI",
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
            {
                ResetServer();
                return new Dictionary<string, object> { ["data"] = new Dictionary<string, object>
                    { ["kind"] = "error", ["status"] = (int)response.StatusCode } };
            }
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
                || booster.LeftCents < 1 || booster.TotalCents <= 0) return;
            snapshot.Extras.Add(KimiCardDetails.BoosterItem(booster));
        }

        static void SetStatus(ServiceSnapshot snapshot, SvcStatus status, string text, string message)
        {
            snapshot.Status = status;
            snapshot.StatusText = text;
            snapshot.Message = message;
        }

        void Release(Server owned)
        {
            owned.Lifetime.Cancel();
            try { owned.Session.Dispose(); }
            finally { owned.Lifetime.Dispose(); DeleteDirectory(owned.Directory); }
        }

        void DeleteDirectory(DirectoryInfo directory)
        {
            for (int attempt = 0; ; attempt++)
            {
                try { directory.Delete(true); return; }
                catch (DirectoryNotFoundException) { return; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt == 5) { log.Write("kimi: не удалось удалить временный каталог"); return; }
                    Thread.Sleep(50 << attempt);
                }
            }
        }

        void ResetServer()
        {
            Server owned;
            lock (gate) { owned = active; active = null; }
            if (owned != null) Release(owned);
        }

        // Settings are applied on the UI thread. Detach the exact instance now so a delayed
        // cleanup cannot accidentally stop a new server after re-enabling the provider.
        public void RetireServer()
        {
            lock (gate)
            {
                var owned = active;
                if (owned == null) return;
                active = null;
                var release = Task.Run(() => Release(owned));
                cleanup = cleanup.IsCompleted ? release : Task.WhenAll(cleanup, release);
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
                RetireServer();
            }
            cleanup.GetAwaiter().GetResult();
        }
    }
}
