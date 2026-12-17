using System;
using System.Collections.Generic;
using System.Linq;
using DesktopWidgets.Limits.Providers;

namespace DesktopWidgets.Limits.Core.Claude;

public enum ClaudeDuetState { Available, RunningLow, DailyCapReached, UsedUp }
public enum ClaudeDuetCategory { Messages, MorningBrief, CheckIns }

public sealed record ClaudeDuetPart(ClaudeDuetCategory Category, double Percent);

public sealed record ClaudeDuetCredit(ClaudeDuetState State, double Used, double Limit, double Remaining,
    double Utilization, DateTime? ResetsAt, DateTime? EndsAt, IReadOnlyList<ClaudeDuetPart> Parts)
{
    static readonly string[] LegacyPromotionKeys = ["kumquat_keel", "amber_ladder", "tangelo"];
    static readonly string[] PromotionIdentityFields = ["key", "id", "type", "name", "display_name", "promotion", "promotion_id", "promo_id", "promo_key"];

    public bool IsExpired(DateTime now) => EndsAt?.ToUniversalTime() <= now.ToUniversalTime()
        || ResetsAt?.ToUniversalTime() <= now.ToUniversalTime();

    // True also for an explicit inactive or invalid record, so the CLI remains authoritative.
    public static bool TryRead(object response, out ClaudeDuetCredit credit)
    {
        foreach (object source in new[] { Json.Get(response, "rate_limits"), response })
        {
            if (Json.Obj(Json.Get(source, "maple_sundial")) is { } maple)
            {
                credit = ReadCredit(maple);
                return true;
            }
            if (Json.Arr(Json.Get(source, "promo_credits")) is { } credits)
            {
                foreach (object item in credits)
                {
                    var named = Json.Obj(Json.Get(item, "maple_sundial"))
                        ?? LegacyPromotionKeys.Select(key => Json.Obj(Json.Get(item, key))).FirstOrDefault(x => x != null);
                    if (named == null && !IsNamedDuet(item)) continue;
                    credit = ReadCredit(named ?? item);
                    return true;
                }
            }
            foreach (string key in LegacyPromotionKeys)
            {
                if (Json.Obj(Json.Get(source, key)) is not { } item
                    || (!IsNamedDuet(item) && Json.Get(item, "limit_dollars") == null)) continue;
                credit = ReadCredit(item);
                return true;
            }
        }
        credit = null;
        return false;
    }

    static bool IsNamedDuet(object item) =>
        PromotionIdentityFields.Select(key => Json.Str(Json.Get(item, key)))
        .Any(name => name is "claude_duet" or "duet" || ClaudeCardDetails.IsDuetKey(name)
            || string.Equals(name, "Claude Duet", StringComparison.OrdinalIgnoreCase));

    static ClaudeDuetCredit ReadCredit(object item)
    {
        ClaudeDuetState? state = Json.Str(Json.Get(item, "state")) switch
        {
            "available" => ClaudeDuetState.Available,
            "running_low" => ClaudeDuetState.RunningLow,
            "daily_cap_reached" => ClaudeDuetState.DailyCapReached,
            "used_up" => ClaudeDuetState.UsedUp,
            _ => null
        };
        double? limit = Money(item, "limit_dollars");
        double? used = Money(item, "used_dollars");
        double? remaining = Money(item, "remaining_dollars");
        if (state == null || limit is not > 0 || (!used.HasValue && !remaining.HasValue)
            || Json.Bool(Json.Get(item, "is_active")) == false) return null;
        used ??= limit - remaining;
        remaining ??= limit - used;
        if (used < 0 || used > limit || remaining < 0 || remaining > limit) return null;
        double utilization = Percent(item, "utilization") ?? used.Value / limit.Value * 100;
        return new ClaudeDuetCredit(state.Value, used.Value, limit.Value, remaining.Value, utilization,
            Json.Time(Json.Get(item, "resets_at")), Json.Time(Json.Get(item, "ends_at")), ReadParts(item));
    }

    static ClaudeDuetPart[] ReadParts(object item)
    {
        var rows = Json.Arr(Json.Get(item, "breakdown.rows")) ?? Json.Arr(Json.Get(item, "usage_breakdown.rows"))
            ?? Json.Arr(Json.Get(item, "breakdown")) ?? Json.Arr(Json.Get(item, "categories"));
        var parts = new List<ClaudeDuetPart>();
        if (rows == null) return parts.ToArray();
        foreach (object row in rows)
        {
            string key = Json.Str(Json.Get(row, "key")) ?? Json.Str(Json.Get(row, "category")) ?? Json.Str(Json.Get(row, "name"));
            ClaudeDuetCategory? category = key?.ToLowerInvariant() switch
            {
                "messages" or "сообщения" => ClaudeDuetCategory.Messages,
                "morning_brief" or "morning_briefing" or "morning_summary" or "morning brief" or "утренняя сводка" => ClaudeDuetCategory.MorningBrief,
                "check_ins" or "checkins" or "check-ins" => ClaudeDuetCategory.CheckIns,
                _ => null
            };
            var percent = Percent(row, "percent_of_limit") ?? Percent(row, "percent") ?? Percent(row, "utilization");
            if (category.HasValue && percent.HasValue && !parts.Any(p => p.Category == category))
                parts.Add(new ClaudeDuetPart(category.Value, percent.Value));
        }
        return parts.ToArray();
    }

    static double? Percent(object item, string key) => Money(item, key) is double value && value <= 100 ? value : null;
    static double? Money(object item, string key) => Json.Num(Json.Get(item, key)) is double value && double.IsFinite(value) && value >= 0 ? value : null;
}

public interface IClaudeDuetReader
{
    ClaudeDuetCredit Read(DateTime now);
    ClaudeDuetReadResult ReadWithStatus(DateTime now) => new(Read(now));
}

public readonly record struct ClaudeDuetReadResult(ClaudeDuetCredit Credit, bool CacheLocked = false, bool CacheRead = true);

public interface IClaudeDuetCache
{
    void Update(ClaudeDuetCredit credit, DateTime now);
    ClaudeDuetCredit Restore(DateTime now, out DateTime? savedAt);
}
