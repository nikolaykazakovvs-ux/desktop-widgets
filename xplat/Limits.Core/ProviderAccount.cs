using System;
using System.Security.Cryptography;
using System.Text;

namespace DesktopWidgets.Limits.Core;

internal static class ProviderAccount
{
    public static string Digest(string provider, string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(provider + "\0" + id)));
    }

    public static string Codex(object account)
    {
        if (Json.Get(account, "type") as string != "chatgpt") return null;
        string id = Json.Get(account, "accountId") as string;
        if (!string.IsNullOrWhiteSpace(id))
            return Digest("codex-account", id + "\0" + (Json.Get(account, "workspaceId") as string));
        // A workspace login may share its email with another workspace or a personal plan.
        string plan = (Json.Get(account, "planType") as string)?.ToLowerInvariant();
        return plan is "free" or "go" or "plus" or "pro" or "prolite" or "promax"
            ? Digest("codex-personal", (Json.Get(account, "email") as string)?.Trim().ToLowerInvariant()) : null;
    }

    public static string Kimi(object envelope) => Json.Get(envelope, "data.kind") as string == "ok"
        ? Digest("kimi-code", Json.Str(Json.Get(envelope, "data.userInfo.userId"))) : null;
}
