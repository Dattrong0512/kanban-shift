using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Providers.Agents;

/// <summary>
/// D5: turns provider-specific quota reports and error texts into one shape. Quota formats are the ones recorded in
/// PoC-Claude (F12) and PoC-Codex; error classification is deliberately conservative (unknown → agent_error).
/// </summary>
internal static partial class ProviderSignals
{
    public const string AuthExpired = "auth_expired";
    public const string RateLimited = "rate_limited";
    public const string ProviderPolicy = "provider_policy";
    public const string AgentError = "agent_error";

    /// <summary>Claude <c>rate_limit_event.rate_limit_info</c>.</summary>
    public static ProviderQuotaDto? FromClaude(JsonNode? info, long nowMs)
    {
        if (info is not JsonObject o)
        {
            return null;
        }

        var windows = new List<QuotaWindowDto>();
        if (o["unifiedWindows"] is JsonObject unified)
        {
            foreach (var (key, value) in unified)
            {
                if (value is not JsonObject w)
                {
                    continue;
                }

                windows.Add(new QuotaWindowDto(WindowName(key), Math.Round((Num(w["utilization"]) ?? 0) * 100, 1), Ms(Num(w["resetsAt"])),
                    Str(w["status"]) == "rejected"));
            }
        }

        var limited = Str(o["status"]) == "rejected" || windows.Any(w => w.Limited);
        return new ProviderQuotaDto(windows, limited, limited ? Ms(Num(o["resetsAt"])) ?? windows.FirstOrDefault(w => w.Limited)?.ResetsAt : null,
            o["isUsingOverage"] is JsonValue ov && ov.TryGetValue<bool>(out var b) && b, null, nowMs);
    }

    /// <summary>Codex <c>account/rateLimits/updated.rateLimits</c> (or the <c>account/rateLimits/read</c> result).</summary>
    public static ProviderQuotaDto? FromCodex(JsonNode? rateLimits, long nowMs)
    {
        if (rateLimits is not JsonObject o)
        {
            return null;
        }

        var windows = new List<QuotaWindowDto>();
        foreach (var key in new[] { "primary", "secondary" })
        {
            if (o[key] is not JsonObject w)
            {
                continue;
            }

            var used = Num(w["usedPercent"]) ?? 0;
            var minutes = Num(w["windowDurationMins"]);
            windows.Add(new QuotaWindowDto(minutes is { } m ? Duration(m) : key, used, Ms(Num(w["resetsAt"])), used >= 100));
        }

        var reached = o["rateLimitReachedType"] is JsonValue r && r.GetValueKind() != System.Text.Json.JsonValueKind.Null;
        var limited = reached || windows.Any(w => w.Limited);
        var resets = limited ? windows.Where(w => w.Limited).Select(w => w.ResetsAt).Max() ?? windows.Select(w => w.ResetsAt).Min() : null;
        return new ProviderQuotaDto(windows, limited, resets, false, Str(o["planType"]), nowMs);
    }

    /// <summary>Classifies a failed turn: sign-in expired, usage limit, provider refused the account, or anything else.</summary>
    public static string Classify(string? message, string? providerCode = null)
    {
        var code = (providerCode ?? string.Empty).ToLowerInvariant();
        if (code is "unauthorized" or "unauthenticated" or "providerautherror" or "autherror" or "authenticationerror" or "401"
            || LooksLikeAuthFailure(message))
        {
            return AuthExpired;
        }

        if (code is "usagelimitexceeded" or "ratelimitexceeded" or "toomanyrequests" or "resource_exhausted" or "resourceexhausted" or "429"
            || RateLimit().IsMatch(message ?? string.Empty))
        {
            return RateLimited;
        }

        if (code is "forbidden" or "accountsuspended" or "accountdisabled" || Policy().IsMatch(message ?? string.Empty))
        {
            return ProviderPolicy;
        }

        return AgentError;
    }

    internal static bool LooksLikeAuthFailure(string? text) =>
        text is not null && (text.Contains("OAuth", StringComparison.OrdinalIgnoreCase)
                             || text.Contains("/login", StringComparison.OrdinalIgnoreCase)
                             || text.Contains("authentication_error", StringComparison.OrdinalIgnoreCase)
                             || text.Contains("authentication failed", StringComparison.OrdinalIgnoreCase)
                             || text.Contains("unauthenticated", StringComparison.OrdinalIgnoreCase)
                             || text.Contains("not authenticated", StringComparison.OrdinalIgnoreCase)
                             || text.Contains("invalid credentials", StringComparison.OrdinalIgnoreCase)
                             || text.Contains("401 unauthorized", StringComparison.OrdinalIgnoreCase)
                             || text.Contains("Invalid API key", StringComparison.OrdinalIgnoreCase));

    /// <summary>Codex <c>codexErrorInfo</c>: a string ("usageLimitExceeded") or an object keyed by the variant.</summary>
    public static string? CodexErrorCode(JsonNode? info) => info switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonObject o => o.Select(p => p.Key).FirstOrDefault(),
        _ => null,
    };

    private static string WindowName(string key) => key switch
    {
        "five_hour" => "5h",
        "seven_day" => "7d",
        _ => key.Replace('_', ' '),
    };

    private static string Duration(double minutes) => minutes switch
    {
        >= 1440 when minutes % 1440 == 0 => (minutes / 1440).ToString(CultureInfo.InvariantCulture) + "d",
        >= 60 when minutes % 60 == 0 => (minutes / 60).ToString(CultureInfo.InvariantCulture) + "h",
        _ => minutes.ToString(CultureInfo.InvariantCulture) + "m",
    };

    /// <summary>Provider timestamps are Unix seconds.</summary>
    private static long? Ms(double? seconds) => seconds is { } s && s > 0 ? (long)(s * 1000) : null;

    private static double? Num(JsonNode? node) => node is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    [GeneratedRegex(@"usage limit|rate[ _-]?limit|hit your limit|limit reached|too many requests|\b429\b|quota exceeded|exceeded your (current )?quota|resource[_ ]exhausted", RegexOptions.IgnoreCase)]
    private static partial Regex RateLimit();

    [GeneratedRegex(@"permission_error|organization (has been )?disabled|account (has been )?(suspended|disabled|banned)|not (permitted|allowed) to use|violat\w* (our|the) (usage )?polic|terms of (service|use)", RegexOptions.IgnoreCase)]
    private static partial Regex Policy();
}
