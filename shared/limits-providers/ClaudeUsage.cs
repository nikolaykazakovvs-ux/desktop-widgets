using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
#if NET10_0_OR_GREATER
using Json = DesktopWidgets.Limits.Core.Json;
#else
using Json = LimitsWidget.Json;
#endif

namespace DesktopWidgets.Limits.Providers
{
    sealed class ClaudeLimits
    {
        public readonly List<ProviderWindow> Windows = new List<ProviderWindow>();
        public IDictionary<string, object> RateLimits;
        public DateTime? MeasuredAt;
    }

    static class ClaudeUsage
    {
        const string RequestId = "lw-usage";
        public const string ControlRequest = "{\"type\":\"control_request\",\"request_id\":\"" + RequestId
            + "\",\"request\":{\"subtype\":\"get_usage\",\"skip_behaviors\":true}}";
        public const string AuthSource = "Claude Code: claude auth status --json → subscriptionType";

        static readonly Regex UsageLine = new Regex(
            @"^\s*Current\s+(?<what>session|week)(?:\s*\((?<scope>[^)]+)\))?\s*:\s*(?<pct>\d+(?:[.,]\d+)?)\s*%\s*used(?:\s*\S\s*resets\s+(?<reset>.+?))?\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);
        static readonly Regex TrailingZone = new Regex(@"\s*\([^)]*\)\s*$", RegexOptions.Compiled);
        static readonly Regex AmPm = new Regex(@"(\d)\s*(am|pm)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex PlanToken = new Regex(@"^[a-z][a-z0-9_\-]{0,23}$", RegexOptions.Compiled);
        static readonly CultureInfo En = CultureInfo.GetCultureInfo("en-US");
        static readonly string[] DateFormats = { "MMM d, h:mmtt", "MMM d, htt", "MMM d h:mmtt", "MMM d htt", "MMM d, yyyy, h:mmtt", "MMM d, yyyy h:mmtt", "MMM d" };
        static readonly string[] TimeFormats = { "h:mmtt", "htt", "H:mm" };

        static readonly string[][] KnownWindows =
        {
            new[] { "five_hour", "" }, new[] { "seven_day", "" },
            new[] { "seven_day_opus", "Opus" }, new[] { "seven_day_sonnet", "Sonnet" },
            new[] { "seven_day_cowork", "Cowork" }, new[] { "seven_day_oauth_apps", "сторонние приложения" }
        };

        public static bool TryReadUsageResponse(string line, out object data, out string error)
        {
            data = null;
            error = null;
            var envelope = Json.TryParse(line);
            if (Json.Str(Json.Get(envelope, "type")) != "control_response"
                || Json.Str(Json.Get(envelope, "response.request_id")) != RequestId) return false;
            if (Json.Str(Json.Get(envelope, "response.subtype")) == "success")
            {
                data = Json.Get(envelope, "response.response");
                if (data == null) error = "get_usage вернул пустой ответ";
            }
            else
                error = "get_usage не удался";
            return true;
        }

        public static ClaudeLimits Parse(object data)
        {
            if (Json.Bool(Json.Get(data, "rate_limits_available")) == false) return null;
            var limits = Json.Obj(Json.Get(data, "rate_limits"));
            if (limits == null) return null;

            // get_usage may return a cached value without exposing its age. This also applies when cache_status is absent.
            var parsed = new ClaudeLimits { RateLimits = limits };
            var availability = Json.Arr(Json.Get(limits, "limits")) ?? Json.Arr(Json.Get(data, "limits"));
            foreach (var known in KnownWindows)
            {
                string key = known[0];
                var window = Json.Get(limits, key);
                if (Json.Obj(window) == null) continue;
                parsed.Windows.Add(Window(key == "five_hour", PoolOf(key), known[1],
                    ValidPercent(Json.Num(Json.Get(window, "utilization"))), Json.Time(Json.Get(window, "resets_at"))));
            }

            var modelScoped = Json.Arr(Json.Get(limits, "model_scoped")) ?? Json.Arr(Json.Get(data, "model_scoped"));
            if (modelScoped != null)
                foreach (var entry in modelScoped)
                {
                    string name = Json.Str(Json.Get(entry, "display_name"));
                    if (string.IsNullOrEmpty(name) || parsed.Windows.Any(w => w.WindowId == "seven_day" && w.Name == name)) continue;
                    // Marketing labels are for display only. A recognized provider key is needed for a contract pool.
                    string key = LimitKey(entry);
                    if (IsInactive(entry, availability, key, name)) continue;
                    string pool = key != null && key.StartsWith("seven_day_", StringComparison.Ordinal) ? PoolOf(key) : null;
                    var window = Window(false, pool, name, ValidPercent(Json.Num(Json.Get(entry, "utilization"))), Json.Time(Json.Get(entry, "resets_at")));
                    window.Model = name;
                    parsed.Windows.Add(window);
                }
            return parsed.Windows.Count == 0 ? null : parsed;
        }

        static string LimitKey(object entry)
        {
            return Json.Str(Json.Get(entry, "key")) ?? Json.Str(Json.Get(entry, "id"))
                ?? Json.Str(Json.Get(entry, "limit_key")) ?? Json.Str(Json.Get(entry, "limit_id"))
                ?? Json.Str(Json.Get(entry, "name"));
        }

        static bool IsInactive(object entry, IList<object> limits, string key, string name)
        {
            if (Json.Bool(Json.Get(entry, "is_active")) == false) return true;
            if (limits == null) return false;
            // Match provider identity first. Some records expose only a display name.
            var match = string.IsNullOrEmpty(key) ? null : limits.FirstOrDefault(limit =>
                string.Equals(key, LimitKey(limit), StringComparison.OrdinalIgnoreCase));
            if (match == null && !string.IsNullOrEmpty(name))
                match = limits.FirstOrDefault(limit => string.Equals(name,
                    Json.Str(Json.Get(limit, "display_name")) ?? Json.Str(Json.Get(limit, "name")), StringComparison.OrdinalIgnoreCase));
            return Json.Bool(Json.Get(match, "is_active")) == false;
        }

        public static List<ProviderWindow> ParseText(string text, DateTime now)
        {
            var windows = new List<ProviderWindow>();
            if (string.IsNullOrEmpty(text)) return windows;
            foreach (Match match in UsageLine.Matches(text))
            {
                double percent;
                if (!double.TryParse(match.Groups["pct"].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out percent)) continue;
                bool fiveHour = match.Groups["what"].Value.Equals("session", StringComparison.OrdinalIgnoreCase);
                string name = match.Groups["scope"].Value.Trim();
                string scope = name.ToLowerInvariant();
                bool general = fiveHour || scope == "all models" || scope == "";
                string pool = general ? "subscription.general" : scope == "opus" ? "subscription.opus" : scope == "sonnet" ? "subscription.sonnet" : null;
                var window = Window(fiveHour, pool, general ? "" : name, ValidPercent(percent), ParseReset(match.Groups["reset"].Value, now));
                window.TextLine = match.Value.Trim();
                windows.Add(window);
            }
            return windows;
        }

        // Claude uses the CLI machine's local time for human-readable reset strings.
        public static DateTime? ParseReset(string raw, DateTime now)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string s = TrailingZone.Replace(raw, "").Replace(" at ", " ").Trim();
            s = AmPm.Replace(s, m => m.Groups[1].Value + m.Groups[2].Value.ToUpperInvariant());
            if (now.Kind == DateTimeKind.Utc) now = now.ToLocalTime();
            DateTime dt;
            if (DateTime.TryParseExact(s, DateFormats, En, DateTimeStyles.AllowWhiteSpaces, out dt))
            {
                if (dt < now.AddDays(-180)) dt = dt.AddYears(1);
                return DateTime.SpecifyKind(dt, DateTimeKind.Local);
            }
            if (DateTime.TryParseExact(s, TimeFormats, En, DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.NoCurrentDateDefault, out dt))
            {
                DateTime t = now.Date + dt.TimeOfDay;
                if (t < now.AddMinutes(-1)) t = t.AddDays(1);
                return DateTime.SpecifyKind(t, DateTimeKind.Local);
            }
            return null;
        }

        public static ClaudeLimits ParseDesktopHistory(string text, DateTime now)
        {
            var samples = Json.Arr(Json.Get(Json.TryParse(text), "samples"));
            if (samples == null || samples.Count == 0) return null;
            object last = samples[samples.Count - 1];
            DateTime? t = Json.Time(Json.Get(last, "t"));
            if (!t.HasValue) return null;
            DateTime measured = t.Value.ToUniversalTime();
            TimeSpan age = now.ToUniversalTime() - measured;
            if (age < TimeSpan.Zero || age > TimeSpan.FromHours(1)) return null;

            var parsed = new ClaudeLimits { MeasuredAt = measured };
            double? fiveHour = ValidPercent(Json.Num(Json.Get(last, "u.fh")));
            double? sevenDay = ValidPercent(Json.Num(Json.Get(last, "u.sd")));
            if (fiveHour.HasValue) parsed.Windows.Add(Window(true, "subscription.general", "", fiveHour, null));
            if (sevenDay.HasValue) parsed.Windows.Add(Window(false, "subscription.general", "", sevenDay, null));
            return parsed.Windows.Count == 0 ? null : parsed;
        }

        public static bool ParseAuth(string stdout, out string plan)
        {
            var root = Json.Obj(Json.TryParse(stdout == null ? null : stdout.Trim()));
            plan = null;
            if (root == null) return false;
            if (Json.Bool(Json.Get(root, "loggedIn")) != false)
                plan = PlanName(Json.Get(root, "subscriptionType") as string);
            return true;
        }

        public static bool? LoggedIn(string stdout)
        {
            return Json.Bool(Json.Get(Json.TryParse(stdout), "loggedIn"));
        }

        public static string PlanName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string normalized = raw.Trim().ToLowerInvariant();
            if (!PlanToken.IsMatch(normalized)) return null;
            return string.Join(" ", normalized.Split(new[] { '_', '-' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(w => char.ToUpperInvariant(w[0]) + w.Substring(1)));
        }

        static ProviderWindow Window(bool fiveHour, string pool, string name, double? used, DateTime? resetsAt)
        {
            return new ProviderWindow
            {
                PoolId = pool,
                WindowId = fiveHour ? "five_hour" : "seven_day",
                DurationSeconds = fiveHour ? 18000 : 604800,
                UsedPercent = used,
                ResetsAt = resetsAt,
                Name = name
            };
        }

        static string PoolOf(string key)
        {
            switch (key)
            {
                case "five_hour": case "seven_day": return "subscription.general";
                case "seven_day_opus": return "subscription.opus";
                case "seven_day_sonnet": return "subscription.sonnet";
                case "seven_day_cowork": return "subscription.cowork";
                case "seven_day_oauth_apps": return "subscription.oauth_apps";
                default: return null;
            }
        }

        static double? ValidPercent(double? value)
        {
            return value.HasValue && !double.IsNaN(value.Value) && !double.IsInfinity(value.Value) && value >= 0 ? value : null;
        }
    }
}
