using System;
using System.Collections.Generic;
#if NET10_0_OR_GREATER
using DesktopWidgets.Limits.Core;
#else
using LimitsWidget;
#endif

namespace DesktopWidgets.Limits.Providers
{
    static class KimiCardDetails
    {
        internal static List<ExtraPart> MonthParts(KimiQuota quota)
        {
            if (quota.MonthCode == null || quota.MonthTotal == null || quota.MonthCode.UsedRatio > quota.MonthTotal.UsedRatio) return null;
            return new List<ExtraPart>
            {
                new ExtraPart { Key = "kimi_code", Name = "Kimi Code", Percent = quota.MonthCode.UsedRatio * 100 },
                new ExtraPart { Key = "kimi_other", Name = "Work, Claw и прочее", Percent = (quota.MonthTotal.UsedRatio - quota.MonthCode.UsedRatio) * 100 }
            };
        }

        // Booster — платное использование сверх лимитов тарифа: остаток, а при заданном лимите трат — расход за месяц
        internal static ExtraItem BoosterItem(KimiBooster b)
        {
            double total = b.TotalCents / 100, left = b.LeftCents / 100;
            string cur = b.Currency;
            var e = new ExtraItem();
            e.Icon = "";
            e.Label = "Booster";
            e.Value = CreditStats.Money(left, cur) + " из " + CreditStats.Money(total, cur);
            e.Fill = total > 0 ? (double?)Math.Max(0, Math.Min(1, (total - left) / total)) : null;
            double? used = b.UsedCents;
            double? limit = b.LimitCents;
            if (b.LimitEnabled && limit.HasValue && limit.Value > 0 && used.HasValue)
                e.Detail = "за месяц " + CreditStats.Money(used.Value / 100, cur) + " из " + CreditStats.Money(limit.Value / 100, cur);
            else if (used.HasValue)
                e.Detail = "за месяц " + CreditStats.Money(used.Value / 100, cur);
            e.Detail = e.Detail != null ? "остаток · " + e.Detail : "остаток";
            e.Accent = left < total * 0.1 ? "warn" : "info";
            e.Tip = "Booster — оплачиваемое дополнительное использование Kimi Code сверх лимитов тарифа.";
            return e;
        }
    }
}
