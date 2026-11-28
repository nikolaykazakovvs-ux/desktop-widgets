using System;
using System.Collections.Generic;
#if NET10_0_OR_GREATER
using DesktopWidgets.Limits.Core;
#else
using LimitsWidget;
#endif

namespace DesktopWidgets.Limits.Providers
{
    static class CodexCardDetails
    {
        internal static void Apply(ServiceSnapshot snap, object result, CodexLimits limits, DateTime now,
            Func<double?, List<double[]>> readSamples, bool allowDetailCount, bool showZeroCount)
        {
            var head = limits.Head;
            var allowance = limits.ResetAllowance;
            var credits = head != null ? Json.Get(head, "credits") : null;
            bool unlimited = Json.Bool(Json.Get(credits, "unlimited")) == true;
            double? balance = Json.Bool(Json.Get(credits, "hasCredits")) == true ? Json.Num(Json.Get(credits, "balance")) : null;
            bool hasCreditsRow = unlimited || balance.HasValue;

            long? resets = allowance == null ? null : allowance.AvailableCount;
            if (!resets.HasValue && allowDetailCount && allowance != null && allowance.AvailableDetailCount > 0)
                resets = allowance.AvailableDetailCount;
            DateTime? resetExpires = resets > 0 && allowance != null ? allowance.DetailExpiresAt : (DateTime?)null;
            string resetTitle = resets > 0 && allowance != null ? allowance.Title : null;

            string reached = head != null ? Json.Str(Json.Get(head, "rateLimitReachedType")) : null;
            bool exhausted = Json.Bool(Json.Get(result, "ordinaryUsageAllowed")) == false || !string.IsNullOrEmpty(reached);
            if (hasCreditsRow)
            {
                var samples = readSamples == null ? null : readSamples(unlimited ? null : balance);
                var cr = CreditStats.Describe(balance ?? 0, unlimited, exhausted, samples, now);
                if (!unlimited && samples == null) cr.Detail = null;
                // плашка — только пока кредиты есть; обнулённый остаток (кончилась акция) не держим
                if (unlimited || (balance.HasValue && balance.Value >= 1)) snap.Extras.Add(cr);
            }

            if (resets > 0 || (resets == 0 && showZeroCount))
            {
                var r = new ExtraItem();
                r.Icon = "\uE72C";
                r.Label = "Бесплатный сброс лимита";
                r.Value = resets.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                string detail = resetExpires.HasValue ? (resets == 1 ? "до " : "один из сбросов до ") + resetExpires.Value.ToLocalTime().ToString("dd.MM.yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture) : null;
                if (!string.IsNullOrEmpty(resetTitle)) detail = detail != null ? detail + " · " + resetTitle : resetTitle;
                r.Detail = detail;
                r.Accent = resets == 0 ? "neutral" : "ok";
                r.ExpiresAt = resets == 1 ? resetExpires : null;
                r.Tip = "Бесплатный сброс недельного лимита Codex: применяется в приложении Codex.";
                snap.Extras.Add(r);
            }

            // индивидуальный лимит трат, заданный администратором рабочей области
            var il = head != null ? Json.Get(head, "individualLimit") : null;
            if (Json.Obj(il) != null)
            {
                double? used = Json.Num(Json.Get(il, "used"));
                double? limit = Json.Num(Json.Get(il, "limit"));
                if (used.HasValue && limit.HasValue)
                {
                    var x = new ExtraItem();
                    x.Icon = "\uE8C7";
                    x.Label = "Лимит трат";
                    x.Value = CreditStats.Number(used.Value) + " из " + CreditStats.Number(limit.Value);
                    x.Fill = limit.Value > 0 ? (double?)(used.Value / limit.Value) : null;
                    DateTime? at = Json.Time(Json.Get(il, "resetsAt"));
                    x.Detail = at.HasValue ? "сброс " + Fmt.When(at.Value, now) : null;
                    x.Accent = Json.Bool(Json.Get(head, "spendControlReached")) == true ? "danger" : "info";
                    x.Tip = "Индивидуальный лимит трат, заданный администратором рабочей области.";
                    snap.Extras.Add(x);
                }
            }

            if (exhausted)
            {
                snap.Attention = true;
                switch (reached)
                {
                    case "workspace_owner_credits_depleted": snap.Message = "Кредиты рабочей области закончились."; break;
                    case "workspace_member_credits_depleted": snap.Message = "Ваши кредиты в рабочей области закончились."; break;
                    case "workspace_owner_usage_limit_reached": snap.Message = "Достигнут лимит использования рабочей области."; break;
                    case "workspace_member_usage_limit_reached": snap.Message = "Достигнут ваш лимит в рабочей области."; break;
                    default:
                        snap.Message = unlimited || (balance.HasValue && balance.Value >= 1)
                            ? "Лимит исчерпан — Codex работает за счёт кредитов."
                            : "Лимит исчерпан — Codex недоступен до сброса.";
                        break;
                }
                if (resets > 0) snap.Message += " Можно применить бесплатный сброс в Codex.";
            }
        }

    }
}
