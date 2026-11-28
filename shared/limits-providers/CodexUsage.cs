using System;
using System.Collections.Generic;
using System.Linq;
#if NET10_0_OR_GREATER
using Json = DesktopWidgets.Limits.Core.Json;
#else
using Json = LimitsWidget.Json;
#endif

namespace DesktopWidgets.Limits.Providers
{
    sealed class CodexLimits
    {
        public readonly List<ProviderWindow> Windows = new List<ProviderWindow>();
        public IDictionary<string, object> Head;
        public string Plan;
        public DateTime MeasuredAt;
        public CodexResetAllowance ResetAllowance;
    }

    sealed class CodexResetAllowance
    {
        public long? AvailableCount;
        public int AvailableDetailCount;
        public DateTime? DetailExpiresAt;
        public string Title;
    }

    static class CodexUsage
    {
        public const string Method = "account/rateLimits/read";
        public const string PlanSource = "Codex app-server: account/rateLimits/read → planType";

        public static CodexLimits Parse(object result, DateTime responseReceivedUtc)
        {
            // This request fetches current account quotas. The response has reset times but no separate sample timestamp.
            var parsed = new CodexLimits { MeasuredAt = responseReceivedUtc, ResetAllowance = ParseResets(result, responseReceivedUtc) };
            var limits = new List<KeyValuePair<string, object>>();
            var byId = Json.Obj(Json.Get(result, "rateLimitsByLimitId"));
            if (byId != null)
            {
                object main;
                if (byId.TryGetValue("codex", out main) && Json.Obj(main) != null)
                    limits.Add(new KeyValuePair<string, object>("codex", main));
                foreach (var limit in byId.OrderBy(l => l.Key, StringComparer.Ordinal))
                    if (limit.Key != "codex" && Json.Obj(limit.Value) != null) limits.Add(limit);
            }
            if (limits.Count == 0)
            {
                var legacy = Json.Obj(Json.Get(result, "rateLimits"));
                if (legacy != null) limits.Add(new KeyValuePair<string, object>("codex", legacy));
            }

            parsed.Head = limits.Count == 0 ? null : Json.Obj(limits[0].Value);
            parsed.Plan = PlanName(Json.Get(parsed.Head, "planType") as string);
            foreach (var entry in limits)
            {
                object limit = entry.Value;
                string id = Json.Str(Json.Get(limit, "limitId")) ?? entry.Key;
                string name = id == "codex" ? null : (Json.Str(Json.Get(limit, "limitName")) ?? id);
                string model = Json.Str(Json.Get(limit, "normalModelSlug"));
                var primary = ParseWindow(Json.Get(limit, "primary"), id, name, model);
                var secondary = ParseWindow(Json.Get(limit, "secondary"), id, name, model);
                if (name != null && !InUse(limit, primary, secondary)) continue;
                if (primary != null) parsed.Windows.Add(primary);
                if (secondary != null) parsed.Windows.Add(secondary);
            }
            return parsed;
        }

        static CodexResetAllowance ParseResets(object result, DateTime observed)
        {
            var snapshot = Json.Obj(Json.Get(result, "rateLimitResetCredits"));
            if (snapshot == null) return null;
            var allowance = new CodexResetAllowance { AvailableCount = CodexTokenActivity.ReadCount(Json.Get(snapshot, "availableCount")) };
            var details = Json.Arr(Json.Get(snapshot, "credits"));
            if (details == null) return allowance;
            foreach (var credit in details)
            {
                if (Json.Obj(credit) == null) continue;
                string status = Json.Get(credit, "status") as string;
                if (status != "available" && status != null) continue;
                allowance.AvailableDetailCount++;
                var end = status == "available" ? Json.Time(Json.Get(credit, "expiresAt")) : null;
                if (end.HasValue)
                {
                    DateTime expiryUtc = end.Value.ToUniversalTime();
                    if (expiryUtc > observed.ToUniversalTime()
                        && (!allowance.DetailExpiresAt.HasValue || expiryUtc < allowance.DetailExpiresAt.Value))
                        allowance.DetailExpiresAt = expiryUtc;
                }
                string title = Json.Get(credit, "title") as string;
                if (allowance.Title == null && !string.IsNullOrEmpty(title)) allowance.Title = title;
            }
            return allowance;
        }

        static bool InUse(object limit, ProviderWindow primary, ProviderWindow secondary)
        {
            return !string.IsNullOrEmpty(Json.Str(Json.Get(limit, "rateLimitReachedType")))
                || (primary != null && primary.UsedPercent > 0) || (secondary != null && secondary.UsedPercent > 0);
        }

        static ProviderWindow ParseWindow(object value, string id, string name, string model)
        {
            if (Json.Obj(value) == null) return null;
            double? minutes = Json.Num(Json.Get(value, "windowDurationMins"));
            if (minutes.HasValue && (double.IsNaN(minutes.Value) || minutes <= 0 || minutes > TimeSpan.MaxValue.TotalMinutes)) minutes = null;
            double? used = Json.Num(Json.Get(value, "usedPercent"));
            if (used.HasValue && (double.IsNaN(used.Value) || used < 0 || used > 100)) used = null;
            return new ProviderWindow
            {
                PoolId = id == "codex" ? "subscription.general" : id == "gpt-reserve" ? "subscription.reserve" : null,
                WindowId = minutes == 300 ? "five_hour" : minutes == 10080 ? "seven_day" : minutes == 1440 ? "daily" : null,
                DurationMinutes = minutes,
                DurationSeconds = minutes.HasValue ? (long?)(minutes.Value * 60) : null,
                UsedPercent = used,
                ResetsAt = Json.Time(Json.Get(value, "resetsAt")),
                Name = name,
                Model = model
            };
        }

        public static string PlanName(string plan)
        {
            if (string.IsNullOrWhiteSpace(plan) || plan.Equals("unknown", StringComparison.OrdinalIgnoreCase)) return null;
            switch (plan.ToLowerInvariant())
            {
                case "pro": return "Pro";
                case "prolite": return "Pro Lite";
                case "promax": return "Pro Max";
                case "plus": return "Plus";
                case "go": return "Go";
                case "team": return "Team";
                case "business": return "Business";
                case "enterprise": return "Enterprise";
                case "edu": return "Edu";
                case "edu_plus": return "Edu Plus";
                case "edu_pro": return "Edu Pro";
                case "free": return "Free";
                default:
                    return string.Join(" ", plan.Split(new[] { '_' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(w => char.ToUpperInvariant(w[0]) + w.Substring(1)));
            }
        }
    }
}
