using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using DesktopWidgets.Limits.Providers;

namespace LimitsWidget
{
    // codex app-server (JSON-RPC по stdio): initialize -> initialized -> account/rateLimits/read, затем в том же процессе
    // необязательный account/usage/read (статистика токенов по всему аккаунту, без threadId) — не дольше 5 секунд оставшегося
    // бюджета. Квоты публикуются до статистики; её сбой квоты не ломает. Лимиты приходят с сервера OpenAI через сам Codex CLI,
    // авторизацию делает он.
    sealed class CodexProvider : IProvider
    {
        const string NpmVendorExe = @"node_modules\@openai\codex\node_modules\@openai\codex-win32-x64\vendor\x86_64-pc-windows-msvc\bin\codex.exe";
        const int ActivityBudgetMs = 5000;

        public string Id { get { return "codex"; } }

        public ServiceSnapshot Collect(ProviderContext ctx)
        {
            var snap = ProviderUtil.NewSnap(ctx, Id);
            snap.Source = "codex app-server → account/rateLimits/read";
            string text = ProviderUtil.Fixture(ctx, "codex-ratelimits.json");
            bool fixture = text != null;
            object result;
            AppServer session = null;
            try
            {
                DateTime deadline = DateTime.UtcNow.AddMilliseconds(ctx.Svc.TimeoutSeconds * 1000);
                if (fixture)
                {
                    result = Json.Get(Json.TryParse(text), "result");
                }
                else
                {
                    if (ctx.FixtureOnly || !string.IsNullOrEmpty(ctx.FixturesDir)) throw new InvalidOperationException("fixture_missing");
                    string exe = ResolveCodex(ctx.Svc);
                    if (exe == null)
                        return ProviderUtil.Fail(snap, SvcStatus.NoData, "нет CLI", "Codex не найден — установите его или укажите путь в config.json.", Placeholder());
                    string error;
                    session = AppServer.Start(exe, ctx.Svc.MaxProcesses, out error);
                    result = session == null ? null : session.Initialize(deadline, out error) ? session.Request(CodexUsage.Method, null, deadline, out error) : null;
                    if (result == null)
                        return ProviderUtil.FailTech(snap, SvcStatus.Error, "ошибка", "codex app-server: " + (session != null ? session.Explain(error) : error), Placeholder());
                }
                var limits = CodexUsage.Parse(result, ctx.UtcNow());
                if (!FillLimits(snap, result, limits, ctx, fixture))
                    return ProviderUtil.FailTech(snap, SvcStatus.Error, "ошибка", "codex не вернул окон лимитов", Placeholder());

                // квоты готовы — в UI и телеметрию сразу; статистика догружается в том же процессе
                ProviderUtil.MarkFresh(snap, ctx, fixture, limits.MeasuredAt);
                // Прошлая статистика берётся из последнего удачного снимка ДО ранней публикации: публикация перезаписывает
                // этот снимок, и без этого сбой статистики стёр бы её и в карточке, и в кэше. Ранний снимок несёт её как есть
                // (со своим временем), итоговый — свежую либо её же с пометкой «запрос не удался».
                var previous = fixture ? null : PreviousActivity(ctx);
                snap.Activity = previous;
                ctx.PublishCore(snap);
                snap.Activity = ReadActivity(ctx, session, fixture, deadline, previous);
                return snap;
            }
            finally
            {
                if (session != null) session.Dispose();
            }
        }

        // Статистика использования: независимое время, null/отсутствие не превращаются в ноль. Сбой — прошлая статистика с пометкой.
        static TokenActivity PreviousActivity(ProviderContext ctx)
        {
            var cached = ctx.State != null ? ctx.State.GetCache("codex") : null;
            return cached != null ? cached.Activity : null;
        }

        static TokenActivity ReadActivity(ProviderContext ctx, AppServer session, bool fixture, DateTime deadline, TokenActivity previous)
        {
            TokenActivity fresh = null;
            if (fixture)
            {
                string text = ProviderUtil.Fixture(ctx, "codex-account-usage.json");
                if (text != null) fresh = TokenActivity.Parse(Json.Get(Json.TryParse(text), "result"), ctx.UtcNow());
                return fresh;   // фикстура статистики необязательна; живой запрос в режиме фикстур не делается
            }
            if (session != null)
            {
                int left = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                int budget = Math.Min(ActivityBudgetMs, left);
                if (budget <= 200) Log.Write("codex account/usage/read: бюджет времени исчерпан квотами");
                else
                {
                    string error;
                    // без threadId — статистика всего аккаунта
                    var r = session.Request(CodexTokenActivity.Method, "{}", DateTime.UtcNow.AddMilliseconds(budget), out error);
                    if (r != null) fresh = TokenActivity.Parse(r, ctx.UtcNow());
                    if (fresh == null) Log.Write("codex account/usage/read: ответ недоступен");
                }
            }
            if (fresh != null) return fresh;
            if (previous == null) return null;
            // прошлая статистика с исходным временем measuredAt; пометка — только что последний запрос не удался
            var kept = TokenActivity.FromDict(previous.ToDict());
            kept.MeasuredAt = previous.MeasuredAt;
            kept.Stale = true;
            return kept;
        }

        static bool FillLimits(ServiceSnapshot snap, object result, CodexLimits limits, ProviderContext ctx, bool fixture)
        {
            foreach (var window in limits.Windows) AddWindow(snap, window, ctx.Now);

            // Ручное имя из config.json главнее (PlanResolver).
            if (!string.IsNullOrEmpty(limits.Plan))
            {
                snap.AutoPlan = limits.Plan;
                snap.AutoPlanSource = CodexUsage.PlanSource;
                PlanResolver.Apply(snap, ctx.Svc);
            }
            CodexCardDetails.Apply(snap, result, limits, ctx.Now, balance =>
            {
                if (!fixture && ctx.State != null && balance.HasValue)
                    ctx.State.AddCreditSample("codex", ctx.Now, balance.Value);
                return ctx.State != null ? ctx.State.CreditSamples("codex") : null;
            }, true, false);
            return snap.Bars.Count > 0;
        }

        static void AddWindow(ServiceSnapshot snap, ProviderWindow window, DateTime now)
        {
            double? mins = window.DurationMinutes;
            string name = window.Name;
            string model = window.Model;
            var bar = new LimitBar();
            bar.Chip = ProviderUtil.WindowChip(mins);
            if (name == null)
            {
                bar.Label = mins.HasValue && Math.Abs(mins.Value - 10080) < 1 ? "Неделя · Codex и «Работа»"
                    : mins.HasValue && Math.Abs(mins.Value - 300) < 1 ? "Окно 5 часов" : "Лимит · " + ProviderUtil.WindowWord(mins);
                // так этот лимит описывает кабинет OpenAI (Настройки → Использование и оплата)
                bar.Tip = "Общий лимит тарифа для Codex, режима «Работа», агентов рабочей области и ChatGPT для Excel. Диалоги в режиме «Чат» не учитываются.";
            }
            else
                bar.Label = name + " · " + ProviderUtil.WindowWord(mins);
            bar.Used = window.UsedPercent;
            bar.Quota = QuotaObservation.Create("codex", window.PoolId, window.WindowId, window.DurationSeconds, bar.Used, window.ResetsAt);
            bar.ResetsAt = window.ResetsAt;
            if (!string.IsNullOrEmpty(model)) bar.Tip = (bar.Tip != null ? bar.Tip + "\n" : "") + "Модель: " + model;
            ProviderUtil.MarkIdle(bar, now, mins);
            snap.Bars.Add(bar);
        }

        static LimitBar Placeholder()
        {
            return ProviderUtil.Placeholder("7" + Fmt.Nbsp + "д", "Неделя · Codex и «Работа»");
        }

        // npm-шим codex.cmd запускает node; берём нативный codex.exe рядом, иначе — из приложения Codex.
        // Обход каталога приложения Codex кэшируется на 5 минут (как и поиск в PATH в Cli.Resolve).
        static readonly object AppBinGate = new object();
        static string appBinHit;
        static DateTime appBinAt;

        static string ResolveCodex(ServiceConfig svc)
        {
            if (!string.IsNullOrEmpty(svc.Command)) return Cli.Resolve(svc.Command, "codex");
            string found = Cli.Resolve(null, "codex");
            if (found != null && !found.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                string vendor = Path.Combine(Path.GetDirectoryName(found), NpmVendorExe);
                if (File.Exists(vendor)) return vendor;
            }
            if (found != null) return found;
            lock (AppBinGate)
            {
                if (appBinHit != null && File.Exists(appBinHit)) return appBinHit;
                if (DateTime.UtcNow - appBinAt < TimeSpan.FromMinutes(5)) return appBinHit;
                appBinAt = DateTime.UtcNow;
                appBinHit = null;
                try
                {
                    string bin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenAI", "Codex", "bin");
                    if (Directory.Exists(bin))
                        appBinHit = new DirectoryInfo(bin).GetFiles("codex.exe", SearchOption.AllDirectories)
                            .OrderByDescending(f => f.LastWriteTimeUtc).Select(f => f.FullName).FirstOrDefault();
                }
                catch
                {
                }
                return appBinHit;
            }
        }
    }

    // Один процесс codex app-server на опрос: JSON-RPC построчно по stdio, процесс и его потомки — в Job.
    sealed class AppServer : IDisposable
    {
        readonly Process p;
        readonly IntPtr job;
        readonly BlockingCollection<string> lines = new BlockingCollection<string>();
        readonly System.Threading.Tasks.Task<string> stderr;
        int nextId = 1;

        AppServer(Process p, IntPtr job)
        {
            this.p = p;
            this.job = job;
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
            stderr = p.StandardError.ReadToEndAsync();
        }

        public static AppServer Start(string exe, int maxProcesses, out string error)
        {
            error = null;
            IntPtr job = Cli.Job.Create(maxProcesses);
            try
            {
                var p = Process.Start(Cli.StartInfo(exe, "app-server"));
                Cli.Job.Assign(job, p);
                return new AppServer(p, job);
            }
            catch (Exception ex)
            {
                Cli.Job.Close(job);
                error = "не запустился: " + ex.Message;
                return null;
            }
        }

        public bool Initialize(DateTime deadline, out string error)
        {
            var init = Call("initialize", "{\"clientInfo\":{\"name\":\"limits_widget\",\"title\":\"Limits widget\",\"version\":\"" + Program.Version + "\"}}", deadline, out error);
            if (init == null) return false;
            Send("{\"method\":\"initialized\"}");
            return true;
        }

        // result ответа или null (error — причина без сырых данных аккаунта).
        public object Request(string method, string paramsJson, DateTime deadline, out string error)
        {
            return Call(method, paramsJson, deadline, out error);
        }

        object Call(string method, string paramsJson, DateTime deadline, out string error)
        {
            error = null;
            try
            {
                int id = nextId++;
                Send("{\"method\":\"" + method + "\",\"id\":" + id + (paramsJson != null ? ",\"params\":" + paramsJson : "") + "}");
                var resp = WaitFor(id, deadline);
                if (resp == null) { error = lines.IsCompleted ? "процесс завершился без ответа на " + method : "нет ответа на " + method; return null; }
                if (Json.Get(resp, "error") != null) { error = Json.Str(Json.Get(resp, "error.message")) ?? "ошибка " + method; return null; }
                var result = Json.Get(resp, "result");
                if (result == null) error = "пустой ответ на " + method;
                return result;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                return null;
            }
        }

        void Send(string json)
        {
            p.StandardInput.WriteLine(json);
            p.StandardInput.Flush();
        }

        object WaitFor(int id, DateTime deadline)
        {
            while (true)
            {
                int left = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                if (left <= 0) return null;
                string line;
                if (!lines.TryTake(out line, left)) return null;
                var o = Json.TryParse(line);
                var got = Json.Num(Json.Get(o, "id"));
                if (got.HasValue && (int)got.Value == id && (Json.Get(o, "result") != null || Json.Get(o, "error") != null)) return o;
            }
        }

        // К причине сбоя добавляется первая строка stderr CLI (без токенов: CLI их туда не пишет).
        public string Explain(string error)
        {
            string hint = null;
            try
            {
                try { p.StandardInput.Close(); }
                catch { }
                if (p.WaitForExit(1000) && stderr.Wait(500)) hint = Cli.FirstLine(stderr.Result);
            }
            catch
            {
            }
            return hint != null ? error + " (" + hint + ")" : error;
        }

        public void Dispose()
        {
            try { p.StandardInput.Close(); }
            catch { }
            try { if (!p.WaitForExit(3000)) Cli.KillTree(p); }
            catch { }
            p.Dispose();
            Cli.Job.Close(job);
        }
    }
}
