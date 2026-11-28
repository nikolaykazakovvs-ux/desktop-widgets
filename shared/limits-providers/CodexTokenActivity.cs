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
    public sealed class CodexActivityDay
    {
        public DateTime Date { get; private set; }
        public long? Tokens { get; private set; }

        internal CodexActivityDay(DateTime date, long? tokens)
        {
            Date = date;
            Tokens = tokens;
        }
    }

    public sealed class CodexTokenActivity
    {
        internal const string Method = "account/usage/read";
        const long MaxExactCount = 9007199254740991L;

        public DateTime? MeasuredAt { get; private set; }
        public bool Stale { get; private set; }
        public IReadOnlyList<CodexActivityDay> Days { get; private set; }
        public long? LifetimeTokens { get; private set; }
        public long? PeakDailyTokens { get; private set; }
        public long? CurrentStreakDays { get; private set; }
        public long? LongestStreakDays { get; private set; }
        public long? LongestRunningTurnSec { get; private set; }

        CodexTokenActivity() { }

        internal static CodexTokenActivity Parse(object result, DateTime? measuredUtc)
        {
            var summary = Json.Obj(Json.Get(result, "summary"));
            var buckets = Json.Arr(Json.Get(result, "dailyUsageBuckets"));
            if (summary == null && buckets == null) return null;

            return new CodexTokenActivity
            {
                MeasuredAt = measuredUtc,
                LifetimeTokens = ReadCount(Json.Get(summary, "lifetimeTokens")),
                PeakDailyTokens = ReadCount(Json.Get(summary, "peakDailyTokens")),
                CurrentStreakDays = ReadCount(Json.Get(summary, "currentStreakDays")),
                LongestStreakDays = ReadCount(Json.Get(summary, "longestStreakDays")),
                LongestRunningTurnSec = ReadCount(Json.Get(summary, "longestRunningTurnSec")),
                Days = buckets == null ? null : ParseDays(buckets)
            };
        }

        internal CodexTokenActivity AsStale()
        {
            var copy = (CodexTokenActivity)MemberwiseClone();
            copy.Stale = true;
            return copy;
        }

        public IReadOnlyList<CodexActivityDay> LastWeek(DateTime today)
        {
            if (Days == null) return null;
            DateTime end = today.Date;
            if (Days.Count > 0 && Days[Days.Count - 1].Date > end) end = Days[Days.Count - 1].Date;
            var week = new CodexActivityDay[7];
            for (int i = 0; i < week.Length; i++)
            {
                DateTime date = end.AddDays(i - 6);
                week[i] = Days.FirstOrDefault(day => day.Date == date) ?? new CodexActivityDay(date, null);
            }
            return week;
        }

        static IReadOnlyList<CodexActivityDay> ParseDays(IList<object> buckets)
        {
            var byDate = new SortedDictionary<DateTime, long?>();
            var overflowed = new HashSet<DateTime>();
            foreach (var bucket in buckets)
            {
                DateTime date;
                if (!TryDate(Json.Get(bucket, "startDate") as string, out date)) continue;
                if (overflowed.Contains(date)) continue;
                long? tokens = ReadCount(Json.Get(bucket, "tokens"));
                long? previous;
                if (byDate.TryGetValue(date, out previous))
                {
                    if (previous.HasValue && tokens.HasValue && previous.Value > MaxExactCount - tokens.Value)
                    {
                        overflowed.Add(date);
                        byDate[date] = null;
                        continue;
                    }
                    tokens = previous.HasValue && tokens.HasValue ? previous + tokens : previous ?? tokens;
                }
                byDate[date] = tokens;
            }
            return Array.AsReadOnly(byDate.Select(item => new CodexActivityDay(item.Key, item.Value)).ToArray());
        }

        static bool TryDate(string value, out DateTime date)
        {
            date = default(DateTime);
            if (string.IsNullOrEmpty(value)) return false;
            if (value.Length > 10) value = value.Substring(0, 10);
            return DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
        }

        internal static long? ReadCount(object value)
        {
            double? n = Json.Num(value);
            if (!n.HasValue || n.Value < 0 || n.Value > MaxExactCount || Math.Truncate(n.Value) != n.Value) return null;
            return (long)n.Value;
        }
    }
}
