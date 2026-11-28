using System;
using DesktopWidgets.Limits.Providers;

namespace LimitsWidget
{
    // agy -p "/usage" --output-format json: read-only команда Antigravity CLI, отвечает без запроса к модели.
    // command.data.groups[] -> buckets[] { window: "5h" | "weekly", remaining_fraction, reset_time }
    sealed class AntigravityProvider : IProvider
    {
        public string Id { get { return "antigravity"; } }

        public ServiceSnapshot Collect(ProviderContext ctx)
        {
            var snap = ProviderUtil.NewSnap(ctx, Id);
            snap.Source = "agy -p \"/usage\" — квоты групп моделей Antigravity";
            string text = ProviderUtil.Fixture(ctx, "antigravity-usage.json");
            bool fixture = text != null;
            if (!fixture)
            {
                if (ctx.FixtureOnly || !string.IsNullOrEmpty(ctx.FixturesDir)) throw new InvalidOperationException("fixture_missing");
                string exe = Cli.Resolve(ctx.Svc.Command, "agy");
                if (exe == null)
                    return ProviderUtil.Fail(snap, SvcStatus.NoData, "нет CLI", "Antigravity CLI не найден — установите его или укажите путь в config.json.", Placeholders());
                // Лимит в 1 процесс: agy отвечает на /usage сам, а фоновый апдейтер (вспышка окна терминала
                // от `agy --version`) и MCP-серверы через npx запуститься не могут.
                var r = Cli.Run(exe, "-p \"" + AntigravityUsage.UsageCommand + "\" --output-format json", ctx.Svc.TimeoutSeconds * 1000, ctx.Svc.MaxProcesses);
                if (!r.Ok)
                    return ProviderUtil.FailTech(snap, SvcStatus.Error, "ошибка", "agy /usage: " + r.Describe(), Placeholders());
                text = r.StdOut;
            }

            var receivedAt = ctx.UtcNow();
            var usage = AntigravityUsage.Parse(text);
            foreach (var window in usage.Windows)
            {
                var bar = MakeBar(window);
                ProviderUtil.MarkIdle(bar, ctx.Now, window.Quota.DurationMinutes);
                if (window.Disabled) bar.Note = "отключено";
                snap.Bars.Add(bar);
            }

            if (snap.Bars.Count == 0)
            {
                if (AntigravityUsage.LoginRequired(text, null))
                    return ProviderUtil.Fail(snap, SvcStatus.NoData, "нужен вход", "Войдите в Antigravity CLI с аккаунтом Google.", Placeholders());
                return ProviderUtil.FailTech(snap, SvcStatus.Error, "ошибка", "agy /usage не вернул квот", Placeholders());
            }
            // Таблица старых версий содержит проценты, но не подтверждает новое измерение.
            snap.ObservationTimeUnknown = !usage.ConfirmedRefresh || !snap.Bars.Exists(b => b.Used.HasValue);
            ProviderUtil.MarkFresh(snap, ctx, fixture, receivedAt);
            ctx.PublishCore(snap);
            AddCredits(snap, ctx, fixture);
            return snap;
        }

        // Кредиты — отдельный кэш на 15 минут (и удача, и сбой) и свой срок 10 секунд: квоты их не ждут.
        internal sealed class CreditsCache
        {
            public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(15);
            public const int TimeoutMs = 10000;
            readonly object gate = new object();
            DateTime at;
            bool has;
            double? remaining;
            int queries;

            public int Queries { get { lock (gate) return queries; } }

            // query: null — запрос не удался.
            public double? Get(DateTime utcNow, Func<double?> query, out bool fromCache)
            {
                lock (gate)
                {
                    fromCache = has && utcNow - at < Ttl && utcNow >= at;
                    if (fromCache) return remaining;
                    queries++;
                    remaining = query();
                    at = utcNow;
                    has = true;
                    return remaining;
                }
            }
        }

        internal static readonly CreditsCache Credits = new CreditsCache();

        // agy -p "/credits": локальная команда без модели; command.data.remaining_credits — платные кредиты Google One.
        // Ошибка не показывается пользователю: полосы квот важнее, только запись в журнал.
        static void AddCredits(ServiceSnapshot snap, ProviderContext ctx, bool fixture)
        {
            double? remaining;
            string text = ProviderUtil.Fixture(ctx, "antigravity-credits.json");
            if (text != null) remaining = AntigravityUsage.ParseCredits(text);
            else
            {
                if (fixture) return;
                string exe = Cli.Resolve(ctx.Svc.Command, "agy");
                if (exe == null) return;
                bool cached;
                remaining = Credits.Get(ctx.UtcNow(), () =>
                {
                    var r = Cli.Run(exe, "-p \"" + AntigravityUsage.CreditsCommand + "\" --output-format json", Math.Min(CreditsCache.TimeoutMs, ctx.Svc.TimeoutSeconds * 1000), ctx.Svc.MaxProcesses);
                    if (!r.Ok)
                    {
                        Log.Write("agy /credits: " + (r.StartError != null ? "не запустился" : r.TimedOut ? "не ответил вовремя" : "код " + r.ExitCode));
                        return null;
                    }
                    return AntigravityUsage.ParseCredits(r.StdOut);
                }, out cached);
            }
            if (!remaining.HasValue || remaining.Value <= 0) return;
            var e = new ExtraItem();
            e.Icon = "\uE8C7";
            e.Label = "AI-кредиты Google";
            e.Value = CreditStats.Number(remaining.Value);
            e.Accent = "info";
            e.Tip = "Платные AI-кредиты Google One: расходуются в Antigravity, когда исчерпаны квоты групп моделей.";
            snap.Extras.Add(e);
        }

        static LimitBar MakeBar(AntigravityWindow window)
        {
            var quota = window.Quota;
            var bar = new LimitBar();
            string group = quota.PoolId == "subscription.gemini" ? "Gemini" : quota.PoolId == "subscription.claude_gpt" ? "Claude и GPT" : quota.Name;
            switch (quota.WindowId)
            {
                case "five_hour": bar.Chip = "5" + Fmt.Nbsp + "ч"; bar.Label = group + " · окно 5 часов"; break;
                case "daily": bar.Chip = "24" + Fmt.Nbsp + "ч"; bar.Label = group + " · сутки"; break;
                case "seven_day": bar.Chip = "7" + Fmt.Nbsp + "д"; bar.Label = group + " · неделя"; break;
                default: bar.Chip = window.WindowName ?? "?"; bar.Label = group; break;
            }
            bar.Quota = QuotaObservation.Create("antigravity", quota.PoolId, quota.WindowId, quota.DurationSeconds, quota.UsedPercent, quota.ResetsAt);
            bar.Used = quota.UsedPercent;
            bar.ResetsAt = quota.ResetsAt;
            bar.Tip = window.Description;
            return bar;
        }

        static LimitBar[] Placeholders()
        {
            return new[]
            {
                ProviderUtil.Placeholder("5" + Fmt.Nbsp + "ч", "Gemini · окно 5 часов"),
                ProviderUtil.Placeholder("7" + Fmt.Nbsp + "д", "Gemini · неделя"),
                ProviderUtil.Placeholder("5" + Fmt.Nbsp + "ч", "Claude и GPT · окно 5 часов"),
                ProviderUtil.Placeholder("7" + Fmt.Nbsp + "д", "Claude и GPT · неделя")
            };
        }
    }
}
