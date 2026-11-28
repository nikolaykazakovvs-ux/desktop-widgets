using System;
using System.Text.RegularExpressions;

namespace DesktopWidgets.Limits.Core;

internal static class ProviderConnection
{
    static readonly Regex Network = new(@"\b(?:502|503|504|dns|enotfound|econnreset|econnrefused|etimedout)\b|error sending request|failed to connect|connection (?:refused|reset|closed)|network (?:error|unavailable|unreachable|is unreachable)|name resolution|no such host|could not resolve|reset by peer|нет связи",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex AuthOrLimit = new(@"\b(?:401|403|429|unauthenticated|unauthorized|forbidden)\b|not logged in|token expired|rate limit",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool Failed(string diagnostic)
    {
        if (string.IsNullOrWhiteSpace(diagnostic)) return false;
        string sample = diagnostic.Length <= 4096 ? diagnostic : diagnostic[..4096];
        return !AuthOrLimit.IsMatch(sample) && Network.IsMatch(sample);
    }
}
