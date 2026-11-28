using System;
using System.Linq;
using System.Text;
#if NET10_0_OR_GREATER
using Json = DesktopWidgets.Limits.Core.Json;
#else
using Json = LimitsWidget.Json;
#endif

namespace DesktopWidgets.Limits.Providers
{
    sealed class KimiEntry
    {
        public double UsedRatio;
        public DateTime? ResetAt;
    }

    sealed class KimiBooster
    {
        public double LeftCents, TotalCents;
        public bool LimitEnabled;
        public double? LimitCents, UsedCents;
        public string Currency;
    }

    sealed class KimiQuota
    {
        public KimiEntry Limit5h, Limit7d, MonthTotal, MonthCode;
        public KimiBooster Booster;
    }

    static class KimiUsage
    {
        public const string UsagePath = "/api/v1/oauth/usage";
        public const string AuthPath = "/api/v1/auth";
        public const string LevelPath = "/api/v1/oauth/userinfo";
        public const string CodePool = "subscription.code";
        public const string SharedPool = "subscription.shared";
        const double FixedPointCents = 1e6;

        // ---------- разбор ----------

        // Доля расхода 0..1: отсутствующее/нечисловое — окна нет (не ноль); NaN, бесконечность и выход за диапазон — ответ недостоверен.
        sealed class RatioCheck
        {
            public string Bad;

            public KimiEntry Make(object node, string ratioKey, string resetKey, string name)
            {
                object raw = Json.Get(node, ratioKey);
                if (raw == null) return null;
                double? ratio = Json.Num(raw);
                if (!ratio.HasValue) return null;
                if (double.IsNaN(ratio.Value) || double.IsInfinity(ratio.Value) || ratio.Value < 0 || ratio.Value > 1)
                {
                    if (Bad == null) Bad = name;
                    return null;
                }
                return new KimiEntry { UsedRatio = ratio.Value, ResetAt = Json.Time(Json.Get(node, resetKey)) };
            }
        }

        // Сырой ответ API: snake_case, Booster в fixed-point. null — ответ недостоверен (err).
        public static KimiQuota ParseApi(object root, out string err)
        {
            err = null;
            var q = new KimiQuota();
            var usages = Json.Get(root, "usages");
            var check = new RatioCheck();
            q.Limit5h = check.Make(Json.Get(usages, "limit_5h"), "used_ratio", "reset_time", "limit_5h");
            q.Limit7d = check.Make(Json.Get(usages, "limit_7d"), "used_ratio", "reset_time", "limit_7d");
            q.MonthTotal = check.Make(Json.Get(usages, "limit_month_total"), "used_ratio", "reset_time", "limit_month_total");
            q.MonthCode = check.Make(Json.Get(usages, "limit_month_code"), "used_ratio", "reset_time", "limit_month_code");
            if (check.Bad != null) { err = "недопустимая доля расхода (" + check.Bad + ")"; return null; }

            var wallet = Json.Get(root, "boosterWallet");
            var balance = Json.Get(wallet, "balance");
            if (Json.Str(Json.Get(balance, "type")) == "BOOSTER")
            {
                double? amount = Json.Num(Json.Get(balance, "amount"));
                double? amountLeft = Json.Num(Json.Get(balance, "amountLeft"));
                if (amount.HasValue && amountLeft.HasValue && amount >= 0 && amountLeft >= 0)
                    q.Booster = new KimiBooster
                    {
                        TotalCents = amount.Value / FixedPointCents,
                        LeftCents = amountLeft.Value / FixedPointCents,
                        LimitEnabled = Json.Bool(Json.Get(wallet, "monthlyChargeLimitEnabled")) == true,
                        LimitCents = Json.Num(Json.Get(wallet, "monthlyChargeLimit.priceInCents")),
                        UsedCents = Json.Num(Json.Get(wallet, "monthlyUsed.priceInCents")),
                        Currency = Json.Str(Json.Get(wallet, "monthlyChargeLimit.currency"))
                            ?? Json.Str(Json.Get(wallet, "monthlyUsed.currency")) ?? "USD"
                    };
            }
            return q;
        }

        // Конверт сервера { code, msg, data }: data.kind == "ok" -> data.quota (camelCase, суммы уже в центах).
        public static KimiQuota ParseServer(object env, out string err)
        {
            err = null;
            var data = Json.Get(env, "data");
            if (data == null) { err = "нет data"; return null; }
            string kind = Json.Str(Json.Get(data, "kind"));
            if (kind != "ok")
            {
                double? st = Json.Num(Json.Get(data, "status"));
                err = (kind == "error" ? "kind=error" : "неизвестный ответ Kimi") + (st.HasValue ? ", status " + st.Value : "");
                return null;
            }
            var quota = Json.Get(data, "quota");
            if (quota == null) { err = "нет quota"; return null; }
            var u = Json.Get(quota, "usages");
            var q = new KimiQuota();
            var check = new RatioCheck();
            q.Limit5h = check.Make(Json.Get(u, "limit5h"), "usedRatio", "resetAt", "limit5h");
            q.Limit7d = check.Make(Json.Get(u, "limit7d"), "usedRatio", "resetAt", "limit7d");
            q.MonthTotal = check.Make(Json.Get(u, "monthTotal"), "usedRatio", "resetAt", "monthTotal");
            q.MonthCode = check.Make(Json.Get(u, "monthCode"), "usedRatio", "resetAt", "monthCode");
            if (check.Bad != null) { err = "недопустимая доля расхода (" + check.Bad + ")"; return null; }

            var ex = Json.Get(quota, "extraUsage");
            if (ex != null)
            {
                double? bal = Json.Num(Json.Get(ex, "balanceCents"));
                double? tot = Json.Num(Json.Get(ex, "totalCents"));
                if (bal.HasValue && tot.HasValue && bal >= 0 && tot >= 0 && !double.IsInfinity(bal.Value) && !double.IsInfinity(tot.Value))
                    q.Booster = new KimiBooster
                    {
                        LeftCents = bal.Value,
                        TotalCents = tot.Value,
                        LimitEnabled = Json.Bool(Json.Get(ex, "monthlyChargeLimitEnabled")) == true,
                        LimitCents = Json.Num(Json.Get(ex, "monthlyChargeLimitCents")),
                        UsedCents = Json.Num(Json.Get(ex, "monthlyUsedCents")),
                        Currency = Json.Str(Json.Get(ex, "currency")) ?? "USD"
                    };
            }
            return q;
        }

        public static string ManagedStatusOf(object env)
        {
            var data = Json.Obj(Json.Get(env, "data"));
            if (data == null || !data.ContainsKey("managed_provider")) return null;
            var mp = data["managed_provider"];
            if (mp == null) return "none";
            if (Json.Obj(mp) == null) return null;
            string v = Json.Str(Json.Get(mp, "status"));
            switch (v)
            {
                case "authenticated": case "expired": case "revoked": case "unauthenticated": return v;
                default: return null;
            }
        }

        public static bool NeedsLogin(string status)
        {
            return status == "none" || status == "unauthenticated" || status == "revoked" || status == "expired";
        }

        public static bool UsageRequiresLogin(object envelope)
        {
            if (Json.Str(Json.Get(envelope, "data.kind")) != "error") return false;
            double? status = Json.Num(Json.Get(envelope, "data.status"));
            if (status.HasValue) return status == 401;
            string message = Json.Get(envelope, "data.message") as string;
            // Kimi's OAuth manager reports these credential failures without a status code.
            return MatchesTokenError(message, "No token for ", ". Run /login to authenticate.")
                || MatchesTokenError(message, "Stored token for ", " was rejected; re-login required.")
                || MatchesTokenError(message, "Token for ", " has no refresh_token; re-login required.");
        }

        static bool MatchesTokenError(string message, string prefix, string suffix)
        {
            if (message == null || !message.StartsWith(prefix + "\"", StringComparison.Ordinal)) return false;
            int closeQuote = message.IndexOf('"', prefix.Length + 1);
            return closeQuote > prefix.Length + 1 && message.Substring(closeQuote + 1) == suffix;
        }

        // data = { kind: "ok", userInfo: { userLevelName } }; всё прочее — нет уровня. Строка, похожая на контакт, отбрасывается.
        public static string ParseLevel(object env)
        {
            var data = Json.Get(env, "data");
            if (Json.Str(Json.Get(data, "kind")) != "ok") return null;
            var raw = Json.Get(data, "userInfo.userLevelName") as string;
            if (raw == null) return null;
            var sb = new StringBuilder();
            foreach (char c in raw.Trim())
            {
                if (char.IsControl(c)) continue;
                if (char.IsWhiteSpace(c)) { if (sb.Length > 0 && sb[sb.Length - 1] != ' ') sb.Append(' '); continue; }
                sb.Append(c);
            }
            string level = sb.ToString().Trim();
            if (level.Length == 0 || level.Length > 40) return null;
            if (level.IndexOf('@') >= 0 || level.Count(char.IsDigit) >= 6) return null;
            return level;
        }

    }
}
