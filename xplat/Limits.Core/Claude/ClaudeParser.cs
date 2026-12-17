using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DesktopWidgets.Limits.Providers;

namespace DesktopWidgets.Limits.Core.Claude
{
    // Отображение нормализованных наблюдений Claude в Avalonia и проекция окон в контракт.
    public static class ClaudeParser
    {
        public const string AuthSource = ClaudeUsage.AuthSource;
        static string Chip5 => "5" + Fmt.Nbsp + "ч";
        static string Chip7 => "7" + Fmt.Nbsp + "д";

        public static LimitBar[] Placeholders() => new[]
        {
            new LimitBar { Chip = Chip5, Label = "Сессия · окно 5 часов", Placeholder = true },
            new LimitBar { Chip = Chip7, Label = "Неделя · все модели", Placeholder = true }
        };

        static LimitBar ToBar(ProviderWindow window)
        {
            bool session = window.WindowId == "five_hour";
            var bar = new LimitBar
            {
                Chip = session ? Chip5 : Chip7,
                Label = session ? "Сессия · окно 5 часов" : "Неделя · " + (window.Name == "" ? "все модели" : window.Name),
                Used = window.UsedPercent,
                ResetsAt = window.ResetsAt,
                Tip = window.TextLine,
                Informational = window.PoolId == null,
                DetailsKey = !session && window.PoolId == "subscription.general" ? "week-products" : null,
                Quota = QuotaObservation.Create("claude", window.PoolId, window.WindowId, window.DurationSeconds, window.UsedPercent, window.ResetsAt)
            };
            if (window.Model != null)
                bar.Tip = "Недельный лимит модели " + window.Model + (window.PoolId == null ? ". Ответ не указывает подтверждённый идентификатор пула — окно показано только здесь." : ".");
            if (!bar.Used.HasValue) bar.Note = bar.ResetsAt.HasValue || window.Model != null ? "нет данных о расходе" : "окно не открыто";
            if (window.TextLine != null && session && bar.Used <= 0 && !bar.ResetsAt.HasValue) bar.Note = "окно не открыто";
            return bar;
        }

        // Ответ get_usage (response.response). false — нет окон.
        public static bool FillFromUsage(ServiceSnapshot snap, object data, DateTime now)
        {
            if (!FillSubscriptionFromUsage(snap, data, now)) return false;
            if (ClaudeDuetCredit.TryRead(data, out var credit)) AddDuet(snap, credit, now);
            return true;
        }

        internal static bool FillSubscriptionFromUsage(ServiceSnapshot snap, object data, DateTime now)
        {
            var parsed = ClaudeUsage.Parse(data);
            if (parsed == null) return false;
            snap.ObservationTimeUnknown = !parsed.MeasuredAt.HasValue;
            snap.Bars.AddRange(parsed.Windows.Select(ToBar));
            ClaudeCardDetails.Apply(snap, parsed.RateLimits, now);
            snap.Source = "claude get_usage (stream-json) — лимиты тарифа, кредиты, расход по продуктам";
            return true;
        }

        internal static void AddDuet(ServiceSnapshot snap, ClaudeDuetCredit credit, DateTime now, DateTime? savedAt = null)
        {
            if (credit == null || credit.IsExpired(now)) return;
            string note = credit.State switch
            {
                ClaudeDuetState.RunningLow => "кредит заканчивается",
                ClaudeDuetState.DailyCapReached => "дневной лимит исчерпан",
                ClaudeDuetState.UsedUp => "кредит исчерпан",
                _ => null
            };
            snap.Bars.Add(new LimitBar
            {
                Chip = "Duet", Label = "Промо-кредит", DetailsKey = "duet", Informational = true,
                Value = CreditStats.Money(credit.Used) + " / " + CreditStats.Money(credit.Limit),
                Used = credit.Utilization, ResetsAt = credit.ResetsAt, ExpiresAt = credit.EndsAt, Note = note,
                Tip = "Claude Duet · остаток " + CreditStats.Money(credit.Remaining)
                    + (savedAt.HasValue ? $" · локальный снимок от {savedAt.Value.ToLocalTime():dd.MM.yyyy HH:mm:ss}" : ""),
                Parts = credit.Parts.Select(p => new ExtraPart
                {
                    Key = p.Category.ToString(), Percent = p.Percent,
                    Name = p.Category switch
                    {
                        ClaudeDuetCategory.Messages => "Сообщения",
                        ClaudeDuetCategory.MorningBrief => "Утренняя сводка",
                        ClaudeDuetCategory.CheckIns => "Check-ins",
                        _ => ""
                    }
                }).ToList()
            });
        }

        public static List<LimitBar> ParseUsageText(string text, DateTime now) =>
            ClaudeUsage.ParseText(text, now).Select(ToBar).ToList();

        public static DateTime? ParseReset(string raw, DateTime now) => ClaudeUsage.ParseReset(raw, now);

        public static bool FillFromDesktopHistory(ServiceSnapshot snap, string text, DateTime now)
        {
            var parsed = ClaudeUsage.ParseDesktopHistory(text, now);
            if (parsed == null) return false;
            snap.DataTime = parsed.MeasuredAt;
            snap.ObservationTimeUnknown = false;
            foreach (var window in parsed.Windows)
            {
                var bar = ToBar(window);
                bar.Quota.MeasuredAt = parsed.MeasuredAt;
                snap.Bars.Add(bar);
            }
            snap.Source = "приложение Claude (plan-usage-history.json) — запасной источник, пока у CLI нет входа";
            return true;
        }

        public static (bool Answered, string Plan) ParseAuth(string stdout) =>
            (ClaudeUsage.ParseAuth(stdout, out string plan), plan);

        public static bool? LoggedIn(string stdout) => ClaudeUsage.LoggedIn(stdout);

        public static string PlanName(string raw) => ClaudeUsage.PlanName(raw);

        public static string Money(double amount, string currency) => CreditStats.Money(amount, currency);
    }
}
