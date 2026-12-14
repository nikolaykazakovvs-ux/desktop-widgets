using System;
using System.Collections.Generic;
using System.Linq;
using DesktopWidgets.Limits.Providers;

namespace DesktopWidgets.Limits.Core
{
    // Подмножество windows/limits-widget/src/Model.cs, нужное прототипу. Поля и смысл совпадают с WPF-версией.
    public enum SvcStatus { Ok, Stale, NoData, NeedsPermission, Error, Fixture }

    public sealed class LimitBar
    {
        public QuotaObservation Quota; // типизированные факты подписки; не зависят от подписей UI
        public string Chip;            // тип окна: "5 ч", "7 д"
        public string Label;           // подпись: "Неделя · все модели"
        public double? Used;           // израсходовано, 0..100; null — нет данных (никогда не превращается в 0)
        public DateTime? ResetsAt;     // время сброса
        public string Note;
        public string Tip;
        public List<ExtraPart> Parts;
        public string DetailsKey;     // stable key for a disclosure within the provider card
        public string Value;          // optional display value, e.g. dollars used and total
        public DateTime? ExpiresAt;
        public bool Informational;    // UI-only row, outside the subscription quota contract
        public bool Placeholder;
    }

    public sealed class ExtraPart
    {
        public string Key, Name;
        public double Percent;
    }

    public sealed class ExtraItem
    {
        public string Icon, Label, Value, Detail, Tip;
        public string Accent;          // "info" | "warn" | "ok" | "danger" | "neutral"
        public double? Fill;
        public List<ExtraPart> Parts;
        public DateTime? ExpiresAt;
        public bool CompactRow;
    }

    public sealed class ServiceSnapshot
    {
        public DateTime? LastAttemptAt;   // UTC: завершение последней попытки опроса
        public bool ObservationTimeUnknown;
        public string Id, Title, Plan, PlanSource, AutoPlan, AutoPlanSource, Url, ProfileUrl, Source;
        public SvcStatus Status;
        public string StatusText, Message, ActionId, ActionLabel;
        public DateTime? DataTime;
        public bool Attention;
        public bool AutoPlanIsLevel;
        public List<string> Notes = new List<string>();
        public long Generation;
        public CodexTokenActivity Activity;
        // Local cache identity only. The telemetry projection does not include this value.
        public string AccountScope { get; internal set; }
        public bool ForgetLastGood { get; internal set; }
        public bool NetworkFailure { get; internal set; }
        internal List<double[]> CreditHistory;
        public List<ExtraItem> Extras = new List<ExtraItem>();
        public List<LimitBar> Bars = new List<LimitBar>();

        public ServiceSnapshot Clone()
        {
            var c = (ServiceSnapshot)MemberwiseClone();
            c.Extras = Extras.ToList();
            c.Bars = Bars.ToList();
            c.Notes = Notes.ToList();
            return c;
        }
    }

    public sealed class ServiceConfig
    {
        public string Id;
        public bool Enabled = false;   // как в публичной WPF-поставке: источники включаются явно
        public string Title;
        public string Plan;            // ручное имя тарифа
        public string Url, ProfileUrl;
        public string Command;         // путь к CLI, если его нет в PATH
        public bool StartServer = true;
        public bool AllowDesktopSession;
        public int TimeoutSeconds = 45;
        public int MaxProcesses;       // Windows: лимит процессов в Job; на macOS/Linux пока не поддерживается
        public ServiceConfig Clone() => (ServiceConfig)MemberwiseClone();

        public static ServiceConfig ClaudeDefaults() => new ServiceConfig
        {
            Id = "claude", Title = "Claude Code",
            Url = "https://claude.ai/settings/usage", ProfileUrl = "https://claude.ai/settings/billing"
        };

        public static ServiceConfig CodexDefaults() => new ServiceConfig
        {
            Id = "codex", Title = "Codex",
            Url = "https://chatgpt.com/codex/settings/usage", ProfileUrl = "https://chatgpt.com/#settings/Account"
        };

        public static ServiceConfig KimiDefaults() => new ServiceConfig
        {
            Id = "kimi", Title = "Kimi", TimeoutSeconds = 15,
            ProfileUrl = "https://www.kimi.com/membership/subscription"
        };

        public static ServiceConfig AntigravityDefaults() => new ServiceConfig
        {
            Id = "antigravity", Title = "Antigravity", TimeoutSeconds = 15, MaxProcesses = 1,
            ProfileUrl = "https://myaccount.google.com/payments-and-subscriptions"
        };
    }

    public static class PlanResolver
    {
        public static void Apply(ServiceSnapshot snap, ServiceConfig svc)
        {
            string manual = svc != null && !string.IsNullOrWhiteSpace(svc.Plan) ? svc.Plan.Trim() : null;
            if (manual != null) { snap.Plan = manual; snap.PlanSource = "manual"; }
            else if (!string.IsNullOrWhiteSpace(snap.AutoPlan)) { snap.Plan = snap.AutoPlan; snap.PlanSource = "provider"; }
            else { snap.Plan = null; snap.PlanSource = null; }
            if (svc != null)
            {
                snap.Url = SafeUrl(svc.Url);
                snap.ProfileUrl = SafeUrl(svc.ProfileUrl);
            }
        }

        // Ссылки открываются только по https.
        public static string SafeUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri u) || u.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(u.Host)) return null;
            return u.AbsoluteUri;
        }
    }
}
