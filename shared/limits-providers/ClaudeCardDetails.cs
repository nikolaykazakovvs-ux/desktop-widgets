using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
#if NET10_0_OR_GREATER
using DesktopWidgets.Limits.Core;
#else
using LimitsWidget;
#endif

namespace DesktopWidgets.Limits.Providers
{
    static class ClaudeCardDetails
    {
        public static void Apply(ServiceSnapshot snap, IDictionary<string, object> rl, DateTime now)
        {
            var week = snap.Bars.FirstOrDefault(b => b.Quota != null
                && b.Quota.PoolId == "subscription.general" && b.Quota.WindowId == "seven_day");
            if (week != null)
            {
#if NET10_0_OR_GREATER
                week.Parts = WeeklyParts(rl);
#endif
                object session;
                if (week.Used >= 100 && rl.TryGetValue("five_hour", out session) && session == null)
                    week.Note = "5-часовое окно закрыто до сброса недели";
            }

            // Заблокированное окно
            foreach (var kv in rl)
            {
                string reason = Json.Str(Json.Get(kv.Value, "locked_reason"));
                if (reason != null)
                {
                    snap.Attention = true;
                    snap.Message = "Лимит заблокирован";
                    break;
                }
            }

            // a) кредиты в долларах
            foreach (var kv in rl)
            {
                if (IsLimitKey(kv.Key) || kv.Key == "extra_usage" || kv.Key == "spend"
#if NET10_0_OR_GREATER
                    || IsDuetKey(kv.Key)
#endif
                    || Json.Obj(kv.Value) == null) continue;
                double? limit = Json.Num(Json.Get(kv.Value, "limit_dollars"));
                if (!limit.HasValue || limit.Value <= 0 || double.IsInfinity(limit.Value) || double.IsNaN(limit.Value)) continue;
                double? usedValue = NonNegative(Json.Get(kv.Value, "used_dollars"));
                double? leftValue = NonNegative(Json.Get(kv.Value, "remaining_dollars"));
                if (!usedValue.HasValue && !leftValue.HasValue) continue;
                double remaining = leftValue ?? (limit.Value - usedValue.Value);
                if (remaining > limit.Value || usedValue > limit.Value) continue;
                double used = usedValue ?? (limit.Value - remaining);
                // показываем только действующий кредит: есть остаток, окно не закрыто, срок не вышел, блокировки нет
                double? util = Json.Num(Json.Get(kv.Value, "utilization"));
                DateTime? creditEnds = Json.Time(Json.Get(kv.Value, "resets_at"));
                if (remaining <= 0.005 || (util.HasValue && util.Value >= 100)
                    || (creditEnds.HasValue && creditEnds.Value.ToUniversalTime() <= now.ToUniversalTime())
                    || !string.IsNullOrEmpty(Json.Str(Json.Get(kv.Value, "locked_reason")))) continue;
                var e = new ExtraItem();
                e.ExpiresAt = creditEnds;
                switch (kv.Key)
                {
                    case "iguana_necktie":
                        e.Label = "Кредит облачных сессий";
                        e.Tip = "Включённый кредит для облачных сессий Claude Code. Пока он есть, облачные сессии не расходуют лимиты тарифа; после него действуют обычные лимиты.";
                        break;
                    case "cinder_cove":
                        e.Label = "Разовый кредит Claude Code и Cowork";
                        e.Tip = "Разовый кредит на Claude Code и Cowork.";
                        break;
                    case "omelette_promotional":
                        e.Label = "Промо-кредит";
                        e.Tip = "Дополнительный кредит тарифа.";
                        break;
                    default:
                        e.Label = "Дополнительный кредит";
                        e.Tip = "Дополнительный кредит тарифа.";
                        break;
                }
                e.Icon = kv.Key == "iguana_necktie" ? "\uE753" : "\uE8C7";
                e.Value = CreditStats.Money(remaining) + " из " + CreditStats.Money(limit.Value);
                e.Fill = used / limit.Value;
                DateTime? ends = Json.Time(Json.Get(kv.Value, "resets_at"));
                e.Detail = "остаток" + (ends.HasValue ? " · действует до " + Fmt.When(ends.Value, now) : "");
                e.Accent = remaining < limit.Value * 0.1 ? "warn" : "info";
                snap.Extras.Add(e);
            }

            // b) Usage credits
            var eu = Json.Get(rl, "extra_usage");
            var spend = Json.Get(rl, "spend");
            if (Json.Bool(Json.Get(eu, "is_enabled")) == true || Json.Bool(Json.Get(spend, "enabled")) == true)
            {
                double? used = Amount(Json.Get(spend, "used.amount_minor"), Json.Get(spend, "used.exponent"))
                    ?? Amount(Json.Get(eu, "used_credits"), Json.Get(eu, "decimal_places"));
                double? limit = Amount(Json.Get(spend, "limit.amount_minor"), Json.Get(spend, "limit.exponent"))
                    ?? Amount(Json.Get(eu, "monthly_limit"), Json.Get(eu, "decimal_places"));
                string cur = Json.Str(Json.Get(spend, "used.currency")) ?? Json.Str(Json.Get(eu, "currency"));
                bool reached = Json.Bool(Json.Get(eu, "spend_limit_reached")) == true;
                double u5 = Util(rl, "five_hour") ?? 0, u7 = Util(rl, "seven_day") ?? 0;
                var e = new ExtraItem();
                e.Icon = "\uE8C7";
                e.Label = "Кредиты использования";
                e.CompactRow = true;
                e.Value = (used.HasValue ? CreditStats.Money(used.Value, cur) : "нет данных")
                    + (limit > 0 ? " из " + CreditStats.Money(limit.Value, cur) : "");
                e.Fill = limit > 0 ? used / limit : (double?)null;
                e.Detail = reached ? "лимит трат на месяц исчерпан" : (limit > 0 ? "лимит трат на месяц, сброс 1-го числа" : "месячный лимит не указан");
                e.Accent = reached ? "danger" : (u5 >= 100 || u7 >= 100 ? "warn" : "info");
                e.Tip = "Usage credits оплачивают работу Claude Code, когда исчерпаны лимиты тарифа.";
                snap.Extras.Add(e);
                if (e.Accent == "warn")
                {
                    snap.Attention = true;
                    snap.Message = "Лимит исчерпан — Claude Code работает за счёт Usage credits.";
                }
            }

#if !NET10_0_OR_GREATER
            var parts = WeeklyParts(rl);
            if (parts != null)
                snap.Extras.Add(new ExtraItem
                {
                    Label = "Неделя по продуктам",
                    Accent = "neutral",
                    Parts = parts,
                    ExpiresAt = Json.Time(Json.Get(rl, "seven_day.resets_at")),
                    Tip = "Доли расхода недельного лимита по продуктам Claude."
                });
#endif

            // Бесплатные сбросы
            double resets = 0;
            DateTime? until = null;
            var grants = Json.Arr(Json.Get(rl, "cedar_ember.grants"));
            if (grants != null)
                foreach (var g in grants)
                {
                    double left = NonNegative(Json.Get(g, "resets_left")) ?? 0;
                    DateTime? ge = Json.Time(Json.Get(g, "ends_at"));
                    if (Json.Bool(Json.Get(g, "usable_now")) == false || left <= 0 || left != Math.Truncate(left)
                        || (ge.HasValue && ge.Value.ToUniversalTime() <= now.ToUniversalTime())) continue;
                    resets += left;
                    if (ge.HasValue && (!until.HasValue || ge.Value < until.Value)) until = ge;
                }
            double avail = NonNegative(Json.Get(rl, "juniper_tide.available")) ?? 0;
            if (avail > 0 && avail == Math.Truncate(avail)) resets += avail;
            if (resets > 0)
                snap.Extras.Add(new ExtraItem
                {
                    Icon = "\uE72C",
                    Label = "Бесплатный сброс лимита",
                    Value = Math.Round(resets).ToString("0", CultureInfo.InvariantCulture),
                    Detail = until.HasValue ? "до " + Fmt.When(until.Value, now) : null,
                    Accent = "ok",
                    CompactRow = true,
                    ExpiresAt = avail > 0 ? null : until,
                    Tip = "Бесплатный сброс лимита Claude: применяется в Claude Code (/usage)."
                });
        }

        static List<ExtraPart> WeeklyParts(object limits)
        {
            var rows = Json.Arr(Json.Get(limits, "seven_day_breakdown.rows"));
            if (rows == null) return null;
            var parts = new List<ExtraPart>();
            foreach (var row in rows)
            {
                string key = Json.Str(Json.Get(row, "key"));
                string name;
                switch (key)
                {
                    case "claude_code": name = "Claude Code"; break;
                    case "chat": name = "Чаты"; break;
                    case "cowork": name = "Cowork"; break;
                    case "claude_duet": name = "Claude Duet"; break;
                    case "other": name = "Прочее"; break;
                    default: continue;
                }
                object limitShare = Json.Get(row, "percent_of_limit");
                double? percent = limitShare != null ? NonNegative(limitShare) : NonNegative(Json.Get(row, "percent"));
                if (percent > 0 && percent <= 100 && !parts.Any(p => p.Key == key))
                    parts.Add(new ExtraPart { Key = key, Name = name, Percent = percent.Value });
            }
            return parts.Count > 0 ? parts : null;
        }

        public static bool IsDuetKey(string key)
        {
            return key == "maple_sundial" || key == "kumquat_keel" || key == "amber_ladder" || key == "tangelo";
        }

        static double? NonNegative(object raw)
        {
            double? value = Json.Num(raw);
            return value.HasValue && value.Value >= 0 && !double.IsInfinity(value.Value) ? value : null;
        }

        static double? Amount(object minor, object places)
        {
            double? exponent = places == null ? 2 : NonNegative(places);
            if (!exponent.HasValue || exponent > 12 || exponent.Value != Math.Truncate(exponent.Value)) return null;
            return NonNegative(minor) / Math.Pow(10, exponent.Value);
        }

        static bool IsLimitKey(string k)
        {
            return k == "five_hour" || k.StartsWith("seven_day", StringComparison.Ordinal);
        }

        static double? Util(object rl, string key)
        {
            return Json.Num(Json.Get(rl, key + ".utilization"));
        }
    }
}
