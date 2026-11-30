using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using DesktopWidgets.Limits.Core;
using DesktopWidgets.Limits.Core.Antigravity;
using DesktopWidgets.Limits.Core.Claude;
using DesktopWidgets.Limits.Core.Codex;
using DesktopWidgets.Limits.Core.Kimi;
using DesktopWidgets.Limits.Platform;
using DesktopWidgets.Limits.Providers;

namespace DesktopWidgets.Limits.App
{
    // Каждый сборщик независимо отдаёт один результат интерфейсу и публикатору.
    public sealed class Controller : IDisposable
    {
        sealed class Provider(ServiceConfig config, Func<ServiceConfig, long, ServiceSnapshot> collect,
            Func<ServiceConfig, long, Action<ServiceSnapshot>, ServiceSnapshot, ServiceSnapshot> collectWithQuota)
        {
            public readonly ServiceConfig Defaults = config;
            public ServiceConfig Config = config;
            public readonly Func<ServiceConfig, long, ServiceSnapshot> Collect = collect;
            public readonly Func<ServiceConfig, long, Action<ServiceSnapshot>, ServiceSnapshot, ServiceSnapshot> CollectWithQuota = collectWithQuota;
            public ServiceSnapshot LastIdentifiedCodex;
            public long EnableVersion;
            public bool Polling, NetworkFailed, RetryAfterPoll;
        }

        readonly Provider[] providers;
        readonly bool fixture;
        readonly KimiCollector kimi;
        readonly LastGoodQuotaCache cache;
        readonly NetworkRecovery recovery;
        readonly Timer refresh;
        readonly int defaultRefreshSeconds;
        readonly object gate = new object();
        readonly Dictionary<string, ServiceSnapshot> observations = new Dictionary<string, ServiceSnapshot>();
        long generation;
        int collections, refreshCalls, refreshSeconds;
        bool started;
        volatile bool disposed;

        public readonly AppPaths Paths;
        public readonly ILog Log;
        public readonly QuotasPublisher Publisher;
        public readonly WakeDetector Wake;
        public readonly IProcessRunner Runner;
        public IReadOnlyList<ServiceConfig> DefaultServices { get; }
        public IReadOnlyList<ServiceConfig> Services
        {
            get { lock (gate) return providers.Select(provider => provider.Config).Where(config => config.Enabled).ToArray(); }
        }
        public ServiceSnapshot Last(string provider)
        {
            lock (gate) return observations.TryGetValue(provider, out var snapshot) ? snapshot : null;
        }
        public int Collections => Volatile.Read(ref collections);
        public bool IsRefreshing => Volatile.Read(ref refreshCalls) > 0;
        public event Action<ServiceSnapshot> Updated;
        public event Action RefreshStateChanged;
        public event Action<TimeSpan> WokeUp;

        public Controller(Options o, AppPaths paths, StateStore state, IProcessRunner runner = null)
        {
            Paths = paths;
            Log = new FileLog(Paths.ConfigDirectory);
            fixture = o.FixtureUsage != null;
            if (!fixture) cache = new LastGoodQuotaCache(Paths.ConfigDirectory, Log);
            Runner = runner ?? (fixture ? new FixtureRunner(o.FixtureUsage) : new ProcessRunner(Log));
            var configured = new List<Provider>();
            void Add(ServiceConfig service, string command, Func<ServiceConfig, long, ServiceSnapshot> collect,
                Func<ServiceConfig, long, Action<ServiceSnapshot>, ServiceSnapshot, ServiceSnapshot> collectWithQuota = null)
            {
                service.Enabled = true;
                service.Command = command;
                configured.Add(new Provider(service, collect, collectWithQuota));
            }

            var claude = new ClaudeCollector(Runner, Paths, Log);
            Add(ServiceConfig.ClaudeDefaults(), o.ClaudeCommand, claude.Collect, (svc, gen, publish, _) => claude.Collect(svc, gen, publish));
            if (!fixture)
            {
                var codex = new CodexCollector(Runner, Log, readCreditHistory: cache.ReadCodexCreditHistory);
                Add(ServiceConfig.CodexDefaults(), o.CodexCommand, codex.Collect, codex.Collect);
                if (OperatingSystem.IsMacOS() || OperatingSystem.IsWindows())
                {
                    kimi = new KimiCollector(Runner, Log, workspaceRoot: Paths.ConfigDirectory);
                    Add(ServiceConfig.KimiDefaults(), o.KimiCommand, kimi.Collect, (svc, gen, publish, _) => kimi.Collect(svc, gen, publish));
                    var antigravity = new AntigravityCollector(Runner, Log, executableModifiedAt: File.GetLastWriteTimeUtc);
                    Add(ServiceConfig.AntigravityDefaults(), o.AntigravityCommand, antigravity.Collect, (svc, gen, publish, _) => antigravity.Collect(svc, gen, publish));
                }
            }
            providers = configured.ToArray();
            DefaultServices = Array.AsReadOnly(providers.Select(p => p.Defaults).ToArray());
            defaultRefreshSeconds = o.RefreshSeconds;
            Publisher = new QuotasPublisher(TelemetrySinks.ForApp(Paths.TelemetryDirectory, fixture, Log), fixture, o.RefreshSeconds);
            refresh = new Timer(_ => _ = RefreshAsync());
            if (!fixture) recovery = new NetworkRecovery(() => _ = RetryNetworkAsync(), Log.Write);
            ApplySettings(state);
            Wake = new WakeDetector(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20));
            Wake.Woke += slept =>
            {
                Log.Write("пробуждение после ~" + (int)slept.TotalSeconds + " с — повторный опрос");
                WokeUp?.Invoke(slept);
                _ = RefreshAsync();
            };
        }

        public bool ApplySettings(StateStore state)
        {
            lock (gate)
            {
                if (disposed) return false;
                bool enabledChanged = false, startNewProvider = false;
                foreach (var provider in providers)
                {
                    var config = provider.Defaults.Clone();
                    state.ApplyServiceSettings(config, fixture);
                    bool serverChanged = config.Id == "kimi" && (config.StartServer != provider.Config.StartServer ||
                        config.Command != provider.Config.Command);
                    if (config.Id == "kimi" && (!config.Enabled || serverChanged)) kimi?.RetireServer();
                    if (serverChanged || config.Enabled != provider.Config.Enabled) provider.EnableVersion++;
                    if (config.Enabled != provider.Config.Enabled)
                    {
                        if (!config.Enabled)
                        {
                            provider.LastIdentifiedCodex = null;
                            cache?.Forget(config.Id);
                            provider.NetworkFailed = provider.RetryAfterPoll = false;
                        }
                        enabledChanged = true;
                    }
                    startNewProvider |= config.Enabled && !provider.Config.Enabled;
                    provider.Config = config;
                    if (!config.Enabled) observations.Remove(config.Id);
                    else if (observations.TryGetValue(config.Id, out var existing))
                    {
                        var updated = existing.Clone();
                        PlanResolver.Apply(updated, config);
                        observations[config.Id] = updated;
                    }
                }

                UpdateNetworkFailures();
                int seconds = state.RefreshSeconds ?? defaultRefreshSeconds;
                if (enabledChanged || refreshSeconds != seconds)
                    Publisher.Configure(providers.Select(provider => provider.Config).Where(config => config.Enabled).Select(config => config.Id), seconds);
                if (started && refreshSeconds != seconds)
                {
                    var interval = TimeSpan.FromSeconds(seconds);
                    refresh.Change(interval, interval);
                }
                refreshSeconds = seconds;
                return startNewProvider;
            }
        }

        public void Start()
        {
            lock (gate)
            {
                started = true;
                refresh.Change(TimeSpan.Zero, TimeSpan.FromSeconds(refreshSeconds));
            }
        }

        void NotifyRefreshState() => Dispatcher.UIThread.Post(() => { if (!disposed) RefreshStateChanged?.Invoke(); });

        void UpdateNetworkFailures() => recovery?.SetFailures(providers.Any(p => p.Config.Enabled && p.NetworkFailed));

        public Task RefreshAsync() => RefreshAsync(networkOnly: false);
        Task RetryNetworkAsync() => RefreshAsync(networkOnly: true);

        async Task RefreshAsync(bool networkOnly)
        {
            if (disposed) return;
            if (Interlocked.Increment(ref refreshCalls) == 1) NotifyRefreshState();
            try
            {
                await Task.WhenAll(providers.Select(p => RefreshProviderAsync(p, networkOnly)));
            }
            finally { if (Interlocked.Decrement(ref refreshCalls) == 0) NotifyRefreshState(); }
        }

        async Task RefreshProviderAsync(Provider provider, bool networkOnly = false)
        {
            long version;
            ServiceConfig config;
            ServiceSnapshot previous;
            lock (gate)
            {
                if (disposed || !provider.Config.Enabled || (networkOnly && !provider.NetworkFailed)) return;
                if (provider.Polling)
                {
                    if (networkOnly) provider.RetryAfterPoll = true;
                    return;
                }
                provider.Polling = true;
                version = provider.EnableVersion;
                config = provider.Config;
                previous = provider.LastIdentifiedCodex ?? observations.GetValueOrDefault(config.Id);
            }
            bool retry;
            try
            {
                await CollectProviderAsync(provider, version, config, previous);
            }
            finally
            {
                lock (gate)
                {
                    provider.Polling = false;
                    if (config.Id == "kimi" && (!provider.Config.Enabled || provider.EnableVersion != version)) kimi?.RetireServer();
                    retry = !disposed && provider.Config.Enabled && (provider.EnableVersion != version || (provider.RetryAfterPoll && provider.NetworkFailed));
                    provider.RetryAfterPoll = false;
                }
            }
            // Re-enabling while the old CLI was running owes one fresh observation.
            if (retry) await RefreshProviderAsync(provider);
        }

        async Task CollectProviderAsync(Provider provider, long version, ServiceConfig config, ServiceSnapshot previous)
        {
            var sw = Stopwatch.StartNew();
            long attempt = Interlocked.Increment(ref generation);
            bool publishedQuota = false;
            ServiceSnapshot snap;
            try
            {
                snap = await Task.Run(() => provider.CollectWithQuota == null
                    ? provider.Collect(config, attempt)
                    : provider.CollectWithQuota(config, attempt, quota =>
                        publishedQuota = Accept(provider, version, config, quota, publishQuota: true, completed: false), previous));
            }
            catch (Exception ex)
            {
                Log.Write($"{config.Id}: {ex.GetType().Name}");
                if (publishedQuota) return;
                snap = new ServiceSnapshot { Id = config.Id, Title = config.Title, Status = SvcStatus.Error,
                    StatusText = "Ошибка опроса", LastAttemptAt = DateTime.UtcNow };
            }
            if (!Accept(provider, version, config, snap, publishQuota: !publishedQuota)) return;
            Interlocked.Increment(ref collections);
            Log.Write($"{snap.Id}: {snap.Status}, окон {snap.Bars.Count}, {sw.ElapsedMilliseconds} мс");
        }

        bool Accept(Provider provider, long version, ServiceConfig config, ServiceSnapshot snapshot, bool publishQuota, bool completed = true)
        {
            lock (gate)
            {
                if (disposed || !provider.Config.Enabled || provider.EnableVersion != version) return false;
                if (!completed && snapshot.AutoPlan == null && observations.TryGetValue(config.Id, out var previous)
                    && previous.AutoPlan != null && (snapshot.AccountScope == null || previous.AccountScope == snapshot.AccountScope))
                {
                    snapshot.AutoPlan = previous.AutoPlan;
                    snapshot.AutoPlanIsLevel = previous.AutoPlanIsLevel;
                    snapshot.AutoPlanSource = previous.AutoPlanSource;
                    PlanResolver.Apply(snapshot, provider.Config);
                }
                if (completed)
                {
                    provider.NetworkFailed = snapshot.Status == SvcStatus.Error && (snapshot.NetworkFailure || NetworkRecovery.IsOffline());
                    UpdateNetworkFailures();
                    cache?.Apply(snapshot);
                    if (snapshot.Id == "codex")
                    {
                        if (snapshot.ForgetLastGood) provider.LastIdentifiedCodex = null;
                        else if (snapshot.AccountScope != null) provider.LastIdentifiedCodex = snapshot;
                    }
                }
                if (!ReferenceEquals(config, provider.Config)) PlanResolver.Apply(snapshot, provider.Config);
                if (publishQuota || observations.GetValueOrDefault(config.Id)?.Generation != snapshot.Generation)
                    Publisher.Accept(snapshot);
                observations[config.Id] = snapshot;
            }
            Dispatcher.UIThread.Post(() =>
            {
                if (!disposed && Last(config.Id) is { } current) Updated?.Invoke(current);
            });
            return true;
        }

        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
                refresh.Dispose();
            }
            recovery?.Dispose();
            Wake.Dispose();
            (Runner as ProcessRunner)?.Dispose();
            kimi?.Dispose();
            Publisher.Dispose();
        }
    }

    // Тестовый источник: ответ get_usage из файла вместо настоящего CLI (для снимков экрана без личного аккаунта).
    sealed class FixtureRunner : IProcessRunner
    {
        readonly string file;
        public FixtureRunner(string file) { this.file = file; }
        public string Resolve(string configured, string name) => "fixture:" + name;
        public CliResult Run(CliRequest r) => new CliResult { ExitCode = 0, StdOut = "{\"loggedIn\":true,\"subscriptionType\":\"max\"}" };
        public ICliSession Start(CliRequest r) => new Session(File.ReadAllText(file, Encoding.UTF8));

        sealed class Session : ICliSession
        {
            string response;
            public Session(string usage) =>
                response = "{\"type\":\"control_response\",\"response\":{\"request_id\":\"lw-usage\",\"subtype\":\"success\",\"response\":" + usage.Trim() + "}}";
            public void WriteLine(string line) { }
            public string ReadLine(int timeoutMs, out bool timedOut) { timedOut = false; var r = response; response = null; return r; }
            public string StdErrHint() => null;
            public void Dispose() { }
        }
    }
}
