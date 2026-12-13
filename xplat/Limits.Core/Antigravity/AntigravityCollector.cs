using System;
using System.Linq;
using System.Text.RegularExpressions;
using DesktopWidgets.Limits.Providers;

namespace DesktopWidgets.Limits.Core.Antigravity
{
    public sealed class AntigravityCollector
    {
        static readonly Version MinReadOnlyVersion = new Version(1, 1, 11);
        static readonly Regex VersionLine = new Regex(@"^(?:(?:agy|Antigravity CLI)\s+)?v?(\d+\.\d+\.\d+)(?:\+[a-z0-9.-]+)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly TimeSpan CreditsTtl = TimeSpan.FromMinutes(15);

        readonly IProcessRunner runner;
        readonly ILog log;
        readonly Func<DateTime> utcNow;
        readonly Func<string, DateTime> executableModifiedAt;
        string verifiedExecutable, creditsExecutable;
        DateTime verifiedModifiedAt, creditsFailedAt;

        public AntigravityCollector(IProcessRunner runner, ILog log, Func<DateTime> utcNow = null, Func<string, DateTime> executableModifiedAt = null)
        {
            this.runner = runner;
            this.log = log;
            this.utcNow = utcNow ?? (() => DateTime.UtcNow);
            this.executableModifiedAt = executableModifiedAt;
        }

        public ServiceSnapshot Collect(ServiceConfig service, long generation) => Collect(service, generation, null);

        public ServiceSnapshot Collect(ServiceConfig service, long generation, Action<ServiceSnapshot> publishQuota)
        {
            var snapshot = new ServiceSnapshot
            {
                Id = "antigravity", Title = service.Title, Generation = generation, ObservationTimeUnknown = true,
                Source = "Antigravity CLI → /usage"
            };
            PlanResolver.Apply(snapshot, service);
            try
            {
                CollectUsage(snapshot, service, publishQuota);
            }
            catch (Exception ex)
            {
                log.Write("agy /usage: " + ex.GetType().Name);
                SetStatus(snapshot, SvcStatus.Error, "ошибка опроса", "Не удалось опросить Antigravity CLI.");
            }
            finally
            {
                snapshot.LastAttemptAt ??= utcNow();
            }
            return snapshot;
        }

        void CollectUsage(ServiceSnapshot snapshot, ServiceConfig service, Action<ServiceSnapshot> publishQuota)
        {
            string exe = runner.Resolve(service.Command, "agy");
            if (exe == null)
            {
                SetStatus(snapshot, SvcStatus.NoData, "нет CLI", "Antigravity CLI (agy) не найден.");
                return;
            }
            int timeoutMs = (int)Math.Clamp((long)service.TimeoutSeconds * 1000, 1000, int.MaxValue);
            if (!HasReadOnlyPrintMode(exe, service.MaxProcesses, timeoutMs))
            {
                SetStatus(snapshot, SvcStatus.NoData, "версия CLI не подходит", "Для чтения лимитов нужен Antigravity CLI 1.1.11 или новее.");
                return;
            }

            var reply = RunCommand(exe, AntigravityUsage.UsageCommand, timeoutMs, service.MaxProcesses);
            // Receipt is the source observation only for a confirmed fresh /usage result.
            DateTime completedAt = utcNow();
            snapshot.LastAttemptAt = completedAt;
            var parsed = AntigravityUsage.Parse(reply.StdOut);
            if ((!reply.Ok || !parsed.Recognized) && AntigravityUsage.LoginRequired(reply.StdOut, reply.StdErr))
            {
                creditsExecutable = null;
                SetStatus(snapshot, SvcStatus.NoData, "нужен вход", "Войдите в Antigravity CLI с аккаунтом Google.");
                return;
            }
            if (!reply.Ok)
            {
                snapshot.NetworkFailure = ProviderConnection.Failed(reply.StdErr) || ProviderConnection.Failed(reply.StdOut);
                SetStatus(snapshot, SvcStatus.Error, "лимиты недоступны", reply.TimedOut
                    ? "Antigravity CLI не ответил вовремя." : "Antigravity CLI не смог прочитать лимиты.");
                return;
            }

            if (!parsed.Recognized)
            {
                SetStatus(snapshot, SvcStatus.Error, "неизвестный ответ", "Antigravity CLI вернул нераспознанный ответ.");
                return;
            }

            DateTime? measured = parsed.ConfirmedRefresh && parsed.Windows.Any(w => w.Quota.UsedPercent.HasValue) ? completedAt : null;
            var exhaustedWeeklyPools = parsed.Windows.Where(window => window.Quota.WindowId == "seven_day"
                && window.Quota.PoolId != null && window.Quota.UsedPercent >= 100)
                .Select(window => window.Quota.PoolId).ToHashSet(StringComparer.Ordinal);
            snapshot.Bars.AddRange(parsed.Windows.Select(window => ToBar(window, measured, completedAt,
                window.Disabled && window.Quota.WindowId == "five_hour" && exhaustedWeeklyPools.Contains(window.Quota.PoolId))));
            snapshot.DataTime = measured;
            snapshot.ObservationTimeUnknown = !measured.HasValue;
            if (snapshot.Bars.Count == 0)
                SetStatus(snapshot, SvcStatus.NoData, "нет окон", "Antigravity не вернул окон лимитов для текущего аккаунта.");
            else if (!snapshot.Bars.Any(bar => bar.Used.HasValue))
                SetStatus(snapshot, SvcStatus.Ok, "нет значений", "Antigravity вернул окна без данных об использовании.");
            else
                SetStatus(snapshot, SvcStatus.Ok, measured.HasValue ? Fmt.Clock(measured.Value) : "время неизвестно", null);

            publishQuota?.Invoke(snapshot.Clone());
            AddCredits(snapshot, exe, service.MaxProcesses, Math.Min(10000, timeoutMs), completedAt);
        }

        bool HasReadOnlyPrintMode(string exe, int maxProcesses, int timeoutMs)
        {
            // Older implementations can send the slash text to a model. Check once per installed binary.
            DateTime modifiedAt = executableModifiedAt?.Invoke(exe) ?? DateTime.MinValue;
            if (verifiedExecutable == exe && verifiedModifiedAt == modifiedAt) return true;

            var reply = runner.Run(new CliRequest
            {
                Exe = exe, Args = new[] { "--version" }, TimeoutMs = Math.Min(5000, timeoutMs), MaxProcesses = maxProcesses
            });
            var match = VersionLine.Match(reply.StdOut.Trim());
            if (!reply.Ok || !match.Success || !Version.TryParse(match.Groups[1].Value, out var version) || version < MinReadOnlyVersion)
                return false;
            verifiedExecutable = exe;
            verifiedModifiedAt = modifiedAt;
            return true;
        }

        CliResult RunCommand(string exe, string command, int timeoutMs, int maxProcesses) =>
            runner.Run(new CliRequest
            {
                Exe = exe, Args = new[] { "-p", command, "--output-format", "json" }, TimeoutMs = timeoutMs, MaxProcesses = maxProcesses
            });

        void AddCredits(ServiceSnapshot snapshot, string exe, int maxProcesses, int timeoutMs, DateTime completedAt)
        {
            // The usage response does not identify the account. Only failures can be throttled across polls.
            if (creditsExecutable == exe && completedAt >= creditsFailedAt && completedAt - creditsFailedAt < CreditsTtl) return;
            double? credits = null;
            try
            {
                var reply = RunCommand(exe, AntigravityUsage.CreditsCommand, timeoutMs, maxProcesses);
                if (reply.Ok) credits = AntigravityUsage.ParseCredits(reply.StdOut);
            }
            catch (Exception ex) { log.Write("agy /credits: " + ex.GetType().Name); }
            if (!credits.HasValue)
            {
                creditsExecutable = exe;
                creditsFailedAt = completedAt;
                return;
            }
            creditsExecutable = null;
            if (credits.Value <= 0) return;
            snapshot.Extras.Add(new ExtraItem
            {
                Label = "AI-кредиты Google",
                Value = CreditStats.Number(credits.Value),
                Accent = "info",
                Tip = "Остаток AI-кредитов Google. Данные обновляются отдельно от лимитов моделей."
            });
        }

        static LimitBar ToBar(AntigravityWindow window, DateTime? measured, DateTime completedAt, bool informational)
        {
            var source = window.Quota;
            string group = source.PoolId switch
            {
                "subscription.gemini" => "Gemini",
                "subscription.claude_gpt" => "Claude и GPT",
                _ => source.Name
            };
            var (chip, label) = source.WindowId switch
            {
                "five_hour" => ("5" + Fmt.Nbsp + "ч", group + " · окно 5 часов"),
                "daily" => ("24" + Fmt.Nbsp + "ч", group + " · сутки"),
                "seven_day" => ("7" + Fmt.Nbsp + "д", group + " · неделя"),
                _ => (window.WindowName, group)
            };
            var quota = QuotaObservation.Create("antigravity", source.PoolId, source.WindowId,
                source.DurationSeconds, source.UsedPercent, source.ResetsAt);
            if (quota != null && quota.UsedPercent.HasValue) quota.MeasuredAt = measured;
            bool idle = ProviderWindow.IsIdle(source.UsedPercent, source.ResetsAt, source.DurationMinutes, completedAt);
            return new LimitBar
            {
                Chip = chip, Label = label, Used = source.UsedPercent, ResetsAt = idle ? null : source.ResetsAt, Quota = quota,
                Informational = informational,
                Note = window.Disabled ? "отключено" : idle ? "окно не начато" : source.UsedPercent.HasValue && !source.ResetsAt.HasValue ? "время сброса неизвестно" : null,
                Tip = window.Description
            };
        }

        static void SetStatus(ServiceSnapshot snapshot, SvcStatus status, string text, string message)
        {
            snapshot.Status = status;
            snapshot.StatusText = text;
            snapshot.Message = message;
        }
    }
}
