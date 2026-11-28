using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using DesktopWidgets.Limits.Providers;

namespace LimitsWidget
{
    // claude -p "/usage": команда поддерживает неинтерактивный режим и печатает лимиты тарифа, например
    //   Current session: 2% used · resets Sep 24, 4:19pm (Europe/Kyiv)
    //   Current week (all models): 29% used · resets Sep 28, 7:59pm (Europe/Kyiv)
    //   Current week (Fable): 42% used · resets Sep 28, 7:59pm (Europe/Kyiv)
    sealed class ClaudeProvider : IProvider
    {
        public string Id { get { return "claude"; } }

        public ServiceSnapshot Collect(ProviderContext ctx)
        {
            var snap = ProviderUtil.NewSnap(ctx, Id);
            // get_usage and /usage can return a cached snapshot without exposing its age/source.
            // Only the desktop-history fallback below proves an original sample timestamp.
            snap.ObservationTimeUnknown = true;
            snap.Source = "claude -p \"/usage\" — лимиты тарифа Claude (общие для Claude Code и claude.ai)";

            // Основной путь — служебный запрос get_usage (лимиты, кредиты, расход по продуктам); фикстура — объект response.response.
            string guFix = ProviderUtil.Fixture(ctx, "claude-get-usage.json");
            if (guFix != null)
            {
                if (FillFromUsage(snap, Json.TryParse(guFix), ctx))
                {
                    ProviderUtil.MarkFresh(snap, ctx, true);
                    EnrichPlan(snap, ctx, null);
                    return snap;
                }
                Log.Write("claude get_usage (фикстура): нет rate_limits");
            }

            string text = ProviderUtil.Fixture(ctx, "claude-usage.txt");
            bool fixture = text != null;
            string cliExe = null;
            if (!fixture)
            {
                if (ctx.FixtureOnly || !string.IsNullOrEmpty(ctx.FixturesDir)) throw new InvalidOperationException("fixture_missing");
                string exe = cliExe = Cli.Resolve(ctx.Svc.Command, "claude");
                if (exe == null)
                    return ProviderUtil.Fail(snap, SvcStatus.NoData, "нет CLI", "Claude Code не найден — установите его или укажите путь в config.json.", Placeholders());
                if (guFix == null)
                {
                    string guError;
                    object data = ReadUsage(exe, ctx.Svc.TimeoutSeconds * 1000, ctx.Svc.MaxProcesses, out guError);
                    if (data != null && FillFromUsage(snap, data, ctx))
                    {
                        ProviderUtil.MarkFresh(snap, ctx, false);
                        EnrichPlan(snap, ctx, exe);
                        return snap;
                    }
                    Log.Write("claude get_usage: " + (guError ?? "rate_limits недоступны"));
                    snap.Bars.Clear();
                    snap.Extras.Clear();
                    snap.Attention = false;
                    snap.Message = null;
                }
                var r = Cli.Run(exe, "-p \"/usage\" --no-session-persistence --strict-mcp-config", ctx.Svc.TimeoutSeconds * 1000, ctx.Svc.MaxProcesses);
                if (!r.Ok)
                    return ProviderUtil.FailTech(snap, SvcStatus.Error, "ошибка", "claude /usage: " + r.Describe(), Placeholders());
                text = r.StdOut;
            }

            foreach (var window in ClaudeUsage.ParseText(text, ctx.Now)) snap.Bars.Add(ToBar(window));

            if (snap.Bars.Count == 0)
            {
                // Без входа /usage печатает только «Total cost…». Тогда проценты берутся из данных приложения Claude,
                // а в карточке появляется кнопка входа — пользователю не нужен терминал.
                if (!fixture && cliExe != null && !LoggedIn(cliExe, ctx.Svc.TimeoutSeconds * 1000))
                {
                    snap.ActionId = LoginAction;
                    snap.ActionLabel = "Войти в Claude Code";
                    if (FillFromDesktopApp(snap, ctx.UtcNow()))
                    {
                        snap.Status = SvcStatus.Ok;
                        snap.StatusText = Fmt.Clock(snap.DataTime.Value);
                        snap.Attention = true;
                        snap.Message = "Вход Claude Code истёк. Пока показаны данные приложения Claude — без лимитов по моделям и времени сброса.";
                        return snap;
                    }
                    var failed = ProviderUtil.Fail(snap, SvcStatus.Error, "нужен вход", "Вход Claude Code истёк — нажмите «Войти».", Placeholders());
                    failed.Attention = true;
                    return failed;
                }
                string hint = Cli.FirstLine(text);
                return ProviderUtil.FailTech(snap, SvcStatus.Error, "ошибка",
                    "claude /usage не вернул лимитов" + (hint != null ? ": " + hint : ""), Placeholders());
            }
            ProviderUtil.MarkFresh(snap, ctx, fixture);
            EnrichPlan(snap, ctx, cliExe);
            return snap;
        }

        // Тариф из штатного `claude auth status --json` (поле subscriptionType) — необязательная догрузка после публикации квот:
        // их время и статус не меняет. Ответ CLI не сохраняется и не пишется в журнал; берётся только subscriptionType.
        // Ручной тариф главнее — тогда CLI не запускается вовсе. Нет поля/старый CLI/ошибка — тариф остаётся ручным или неизвестным.
        static void EnrichPlan(ServiceSnapshot snap, ProviderContext ctx, string exe)
        {
            var cached = ctx.State != null ? ctx.State.GetCache("claude") : null;
            if (cached != null && cached.AutoPlanSource == ClaudeAuth.Source && !string.IsNullOrEmpty(cached.AutoPlan))
                SetAutoPlan(snap, ctx, cached.AutoPlan);   // прошлый ответ — до публикации, чтобы бейдж не мигал
            ctx.PublishCore(snap);
            if (!string.IsNullOrWhiteSpace(ctx.Svc.Plan)) return;
            ClaudeAuth.Result r = null;
            if (!string.IsNullOrEmpty(ctx.FixturesDir))
            {
                string fx = ProviderUtil.Fixture(ctx, "claude-auth-status.json");
                if (fx != null) r = ClaudeAuth.Parse(fx);
            }
            else if (exe != null)
            {
                int timeout = Math.Min(ClaudeAuth.TimeoutMs, Math.Max(1, ctx.Svc.TimeoutSeconds) * 1000);
                r = ClaudeAuth.Shared.Get(exe, ctx.UtcNow(), () => ClaudeAuth.Query(exe, timeout));
            }
            if (r == null || !r.Answered) return;   // нет ответа — оставить прежнее
            SetAutoPlan(snap, ctx, r.Plan);          // ответ без тарифа или выход из аккаунта — автоматического тарифа нет
        }

        static void SetAutoPlan(ServiceSnapshot snap, ProviderContext ctx, string plan)
        {
            snap.AutoPlan = plan;
            snap.AutoPlanSource = plan != null ? ClaudeAuth.Source : null;
            snap.AutoPlanIsLevel = false;
            PlanResolver.Apply(snap, ctx.Svc);
        }

        public const string LoginAction = "claude-login";

        // Служебный запрос CLI get_usage через stream-json: только чтение, в модель не уходит (так его делает Claude Agent SDK).
        // Возвращает response.response или null (error — причина).
        static object ReadUsage(string exe, int timeoutMs, int maxProcesses, out string error)
        {
            error = null;
            Process p;
            IntPtr job = Cli.Job.Create(maxProcesses);
            try
            {
                var psi = Cli.StartInfo(exe, "-p --input-format stream-json --output-format stream-json --verbose --no-session-persistence --strict-mcp-config");
                // Внутри сессии Claude CLI ведёт себя иначе — окружение CLAUDE*/ANTHROPIC* не передаём.
                var drop = new List<string>();
                foreach (string k in psi.EnvironmentVariables.Keys)
                    if (k.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase) || k.StartsWith("ANTHROPIC", StringComparison.OrdinalIgnoreCase))
                        drop.Add(k);
                foreach (string k in drop) psi.EnvironmentVariables.Remove(k);
                p = Process.Start(psi);
                Cli.Job.Assign(job, p);
            }
            catch (Exception ex)
            {
                Cli.Job.Close(job);
                error = "не запустился: " + ex.Message;
                return null;
            }
            var lines = new BlockingCollection<string>();
            var reader = new Thread(() =>
            {
                try
                {
                    string l;
                    while ((l = p.StandardOutput.ReadLine()) != null) lines.Add(l);
                }
                catch
                {
                }
                finally
                {
                    lines.CompleteAdding();
                }
            });
            reader.IsBackground = true;
            reader.Start();
            var stderr = p.StandardError.ReadToEndAsync();
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            try
            {
                p.StandardInput.WriteLine(ClaudeUsage.ControlRequest);
                p.StandardInput.Flush();
                while (true)
                {
                    int left = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                    if (left <= 0) { error = "нет ответа на get_usage"; return null; }
                    string line;
                    if (!lines.TryTake(out line, left))
                    {
                        error = lines.IsCompleted ? "CLI завершился без ответа" : "нет ответа на get_usage";
                        return null;
                    }
                    object data;
                    if (ClaudeUsage.TryReadUsageResponse(line, out data, out error)) return data;
                }
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                return null;
            }
            finally
            {
                try { p.StandardInput.Close(); }
                catch { }
                try { if (!p.WaitForExit(3000)) Cli.KillTree(p); }
                catch { }
                if (error != null)
                {
                    string hint = null;
                    try { if (stderr.Wait(500)) hint = Cli.FirstLine(stderr.Result); }
                    catch { }
                    if (hint != null) error += " (" + hint + ")";
                }
                p.Dispose();
                Cli.Job.Close(job);
            }
        }

        static LimitBar ToBar(ProviderWindow window)
        {
            bool fiveHour = window.WindowId == "five_hour";
            var bar = new LimitBar
            {
                Chip = (fiveHour ? "5" : "7") + Fmt.Nbsp + (fiveHour ? "ч" : "д"),
                Label = fiveHour ? "Сессия · окно 5 часов" : "Неделя · " + (window.Name == "" ? "все модели" : window.Name),
                Used = window.UsedPercent,
                ResetsAt = window.ResetsAt,
                Tip = window.TextLine,
                Quota = QuotaObservation.Create("claude", window.PoolId, window.WindowId, window.DurationSeconds, window.UsedPercent, window.ResetsAt)
            };
            if (window.Model != null)
                bar.Tip = "Недельный лимит модели " + window.Model + (window.PoolId == null ? ". Ответ не указывает подтверждённый идентификатор пула — окно показано только здесь." : ".");
            if (!bar.Used.HasValue) bar.Note = bar.ResetsAt.HasValue || window.Model != null ? "нет данных о расходе" : "окно не открыто";
            if (window.TextLine != null && fiveHour && bar.Used <= 0 && !bar.ResetsAt.HasValue) bar.Note = "окно не открыто";
            return bar;
        }

        static bool FillFromUsage(ServiceSnapshot snap, object data, ProviderContext ctx)
        {
            var parsed = ClaudeUsage.Parse(data);
            if (parsed == null) return false;
            snap.ObservationTimeUnknown = !parsed.MeasuredAt.HasValue;
            foreach (var window in parsed.Windows) snap.Bars.Add(ToBar(window));

            ClaudeCardDetails.Apply(snap, parsed.RateLimits, ctx.Now);
            snap.Source = "claude get_usage (stream-json) — лимиты тарифа, кредиты, расход по продуктам";
            return true;
        }

        // Запасной источник без входа в CLI: приложение Claude раз в ~15 минут пишет plan-usage-history.json
        // ({"samples":[{"t":<мс>,"org":…,"u":{"fh":<окно 5 ч, %>,"sd":<неделя, %>}}]}). Токенов там нет.
        static bool FillFromDesktopApp(ServiceSnapshot snap, DateTime now)
        {
            try
            {
                string path = FindDesktopHistory();
                if (path == null) return false;
                string text;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8))
                    text = sr.ReadToEnd();
                var parsed = ClaudeUsage.ParseDesktopHistory(text, now);
                if (parsed == null) return false;
                snap.DataTime = parsed.MeasuredAt;
                snap.ObservationTimeUnknown = false;
                foreach (var window in parsed.Windows)
                {
                    var bar = ToBar(window);
                    bar.Quota.MeasuredAt = parsed.MeasuredAt;
                    snap.Bars.Add(bar);
                }
                snap.Source = "приложение Claude (plan-usage-history.json) — запасной источник, пока у CLI нет входа";
                return true;
            }
            catch (Exception ex)
            {
                Log.Write("claude desktop history: " + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }

        static string FindDesktopHistory()
        {
            var candidates = new List<string>();
            string packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
            if (Directory.Exists(packages))
                foreach (var d in Directory.GetDirectories(packages, "Claude_*"))
                    candidates.Add(Path.Combine(d, @"LocalCache\Roaming\Claude\plan-usage-history.json"));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Claude\plan-usage-history.json"));
            return candidates.Where(File.Exists).OrderByDescending(f => File.GetLastWriteTimeUtc(f)).FirstOrDefault();
        }

        // `claude auth status` печатает JSON с полем loggedIn (без токенов). Неясный ответ считаем «вошёл».
        static bool LoggedIn(string exe, int timeoutMs)
        {
            var r = Cli.Run(exe, "auth status", timeoutMs, 0);
            return ClaudeUsage.LoggedIn(r.StdOut) != false;
        }

        static LimitBar[] Placeholders()
        {
            return new[]
            {
                ProviderUtil.Placeholder("5" + Fmt.Nbsp + "ч", "Сессия · окно 5 часов"),
                ProviderUtil.Placeholder("7" + Fmt.Nbsp + "д", "Неделя · все модели")
            };
        }
    }
}
