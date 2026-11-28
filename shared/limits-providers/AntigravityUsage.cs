using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
#if NET10_0_OR_GREATER
using Json = DesktopWidgets.Limits.Core.Json;
#else
using Json = LimitsWidget.Json;
#endif

namespace DesktopWidgets.Limits.Providers
{
    sealed class AntigravityWindow
    {
        public ProviderWindow Quota;
        public string WindowName, Description;
        public bool Disabled;
    }

    sealed class AntigravityLimits
    {
        public readonly List<AntigravityWindow> Windows = new List<AntigravityWindow>();
        public bool Recognized;
        public bool ConfirmedRefresh;
    }

    static class AntigravityUsage
    {
        public const string UsageCommand = "/usage";
        public const string CreditsCommand = "/credits";
        static readonly DateTime EpochUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public static AntigravityLimits Parse(string text)
        {
            var parsed = new AntigravityLimits();
            object root = Json.TryParse(text);
            if (!ReadOnlyResult(root, "usage")) return parsed;

            var groups = Json.Arr(Json.Get(root, "command.data.groups"));
            if (groups != null)
            {
                parsed.Recognized = true;
                // The named headless command refreshes quotas from the backend. An old table or
                // an envelope without successful zero-turn execution cannot prove a fresh read.
                parsed.ConfirmedRefresh = Json.Str(Json.Get(root, "status")) == "SUCCESS"
                    && Json.Str(Json.Get(root, "command.name")) == "usage"
                    && Json.Num(Json.Get(root, "num_turns")) == 0;
                foreach (var group in groups)
                {
                    string name = Json.Str(Json.Get(group, "name")) ?? "Модели";
                    string description = Json.Str(Json.Get(group, "description"));
                    var buckets = Json.Arr(Json.Get(group, "buckets"));
                    if (buckets == null) continue;
                    foreach (var bucket in buckets.OrderBy(x => WindowOrder(Json.Str(Json.Get(x, "window")))))
                    {
                        var fields = Json.Obj(bucket);
                        string window = Json.Str(Json.Get(bucket, "window"));
                        if (fields == null || string.IsNullOrEmpty(window)) continue;
                        // Proto3 omits default zeros. An explicit null or malformed fraction is unknown.
                        object value;
                        bool hasFraction = fields.TryGetValue("remaining_fraction", out value);
                        bool disabled = Json.Bool(Json.Get(bucket, "disabled")) == true;
                        parsed.Windows.Add(Window(name, window, Json.Num(value), Json.Time(Json.Get(bucket, "reset_time")), description, disabled, !hasFraction));
                    }
                }
                return parsed;
            }

            string response = Json.Str(Json.Get(root, "response")) ?? text ?? "";
            foreach (var line in response.Split('\n'))
            {
                var columns = line.Split('\t');
                double percentage;
                if (columns.Length < 4 || !double.TryParse(columns[2].Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out percentage)) continue;
                string window = columns[1].IndexOf("five", StringComparison.OrdinalIgnoreCase) >= 0 ? "5h"
                    : columns[1].IndexOf("week", StringComparison.OrdinalIgnoreCase) >= 0 ? "weekly" : columns[1].Trim();
                parsed.Windows.Add(Window(columns[0].Trim(), window, percentage / 100, Json.Time(columns[3].Trim()), null, false));
            }
            parsed.Recognized = parsed.Windows.Count > 0;
            return parsed;
        }

        public static double? ParseCredits(string text)
        {
            object root = Json.TryParse(text);
            if (!ReadOnlyResult(root, "credits")) return null;
            double? balance = Json.Num(Json.Get(root, "command.data.remaining_credits"));
            return balance.HasValue && balance >= 0 && !double.IsInfinity(balance.Value) ? balance : null;
        }

        public static bool LoginRequired(string stdout, string stderr)
        {
            string error = Json.Str(Json.Get(Json.TryParse(stdout), "error"));
            return IsAuthenticationError(error) || IsAuthenticationError(stderr);
        }

        static bool IsAuthenticationError(string error)
        {
            if (string.IsNullOrEmpty(error)) return false;
            return error.IndexOf("authentication required", StringComparison.OrdinalIgnoreCase) >= 0
                || error.IndexOf("not authenticated", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static bool ReadOnlyResult(object root, string expectedCommand)
        {
            string status = Json.Str(Json.Get(root, "status"));
            string command = Json.Str(Json.Get(root, "command.name"));
            return (status == null || status == "SUCCESS") && (command == null || command == expectedCommand)
                && !(Json.Num(Json.Get(root, "num_turns")) > 0);
        }

        static AntigravityWindow Window(string group, string window, double? remaining, DateTime? reset, string description, bool disabled, bool fractionMissing = false)
        {
            // agy uses the Unix epoch for windows whose reset is unknown.
            if (reset.HasValue && reset.Value.ToUniversalTime() <= EpochUtc) reset = null;
            double? minutes = window == "5h" ? 300 : window == "daily" ? 1440 : window == "weekly" ? 10080 : (double?)null;
            string pool = group.Equals("Gemini Models", StringComparison.OrdinalIgnoreCase) ? "subscription.gemini"
                : group.Equals("Claude and GPT models", StringComparison.OrdinalIgnoreCase) ? "subscription.claude_gpt" : null;
            if (fractionMissing && pool != null && minutes.HasValue) remaining = 0;
            double? used = remaining >= 0 && remaining <= 1 ? (1 - remaining) * 100 : null;
            return new AntigravityWindow
            {
                WindowName = window, Description = description, Disabled = disabled,
                Quota = new ProviderWindow
                {
                    Name = group, PoolId = pool,
                    WindowId = window == "5h" ? "five_hour" : window == "daily" ? "daily" : window == "weekly" ? "seven_day" : null,
                    DurationMinutes = minutes, DurationSeconds = minutes.HasValue ? (long?)(minutes.Value * 60) : null,
                    UsedPercent = disabled ? null : used, ResetsAt = reset
                }
            };
        }

        static int WindowOrder(string window)
        {
            return window == "5h" ? 0 : window == "daily" ? 1 : window == "weekly" ? 2 : 3;
        }
    }
}
