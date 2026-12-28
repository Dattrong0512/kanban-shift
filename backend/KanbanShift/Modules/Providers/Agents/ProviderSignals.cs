using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KanbanShift.Modules.Providers.Contracts;
using static KanbanShift.Modules.Providers.Agents.AgentJson;

namespace KanbanShift.Modules.Providers.Agents;

/// <summary>
/// D5: turns provider-specific quota reports and error payloads into one shape. Structured protocol fields
/// (Claude <c>error</c>/<c>api_error_type</c>/<c>api_error_status</c>/<c>rate_limit_event</c>, Codex
/// <c>codexErrorInfo</c>/<c>httpStatusCode</c>/<c>misalignment</c>/<c>account/rateLimits</c>) always win;
/// message text matching is used only when structured fields are absent or generic (<c>other</c>/<c>unknown</c>).
/// </summary>
internal static partial class ProviderSignals
{
    public const string AuthExpired = "auth_expired";
    public const string RateLimited = "rate_limited";
    public const string ProviderPolicy = "provider_policy";
    public const string AgentError = AgentErrorCodes.AgentError;

    public const string ResumeNotFound = AgentErrorCodes.ResumeNotFound;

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
        else
        {
            var topUtilization = Num(o["utilization"]);
            var topRejected = Str(o["status"]) == "rejected";
            if (topUtilization is not null || topRejected)
            {
                windows.Add(new QuotaWindowDto(WindowName(Str(o["rateLimitType"]) ?? "limit"),
                    Math.Round((topUtilization ?? (topRejected ? 1.0 : 0.0)) * 100, 1),
                    Ms(Num(o["resetsAt"])),
                    topRejected));
            }
        }

        var usingOverage = o["isUsingOverage"] is JsonValue ov && ov.TryGetValue<bool>(out var b) && b;
        var limited = !usingOverage && (Str(o["status"]) == "rejected" || windows.Any(w => w.Limited));
        return new ProviderQuotaDto(windows, limited, limited ? Ms(Num(o["resetsAt"])) ?? windows.FirstOrDefault(w => w.Limited)?.ResetsAt : null,
            usingOverage, null, nowMs);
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

        var reached = o["rateLimitReachedType"] is JsonValue r && r.GetValueKind() != JsonValueKind.Null;
        var spendControlReached = o["spendControlReached"] is JsonValue sc && sc.TryGetValue<bool>(out var sb) && sb;
        var limited = reached || spendControlReached || windows.Any(w => w.Limited);
        var individualReset = o["individualLimit"] is JsonObject ind ? Ms(Num(ind["resetsAt"])) : null;
        var resets = limited
            ? windows.Where(w => w.Limited).Select(w => w.ResetsAt).Max()
              ?? windows.Select(w => w.ResetsAt).Min()
              ?? individualReset
            : null;
        return new ProviderQuotaDto(windows, limited, resets, false, Str(o["planType"]), nowMs);
    }

    /// <summary>
    /// Classifies a failed Claude Code turn from structured stream fields first
    /// (<c>error</c>, <c>api_error_type</c>, <c>api_error_status</c>, rejected <c>rate_limit_event</c>, <c>subtype</c>),
    /// falling back to message text only when structured fields are absent or generic.
    /// </summary>
    public static string ClassifyClaude(JsonObject? result, string? assistantError = null, string? apiErrorType = null, int? apiErrorStatus = null,
        bool rateLimitRejected = false)
    {
        if (Str(result?["startup_failure_reason"]) == "resume_target_not_found")
        {
            return ResumeNotFound;
        }

        var err = Str(result?["error"]) ?? assistantError;
        if (ClassifyClaudeAssistantError(err) is { } byAssistantError)
        {
            return byAssistantError;
        }

        var type = Str(result?["api_error_type"]) ?? apiErrorType;
        if (ClassifyAnthropicApiErrorType(type) is { } byApiType)
        {
            return byApiType;
        }

        var status = Int(result?["api_error_status"]) ?? apiErrorStatus;
        if (ClassifyHttpStatus(status) is { } byStatus)
        {
            return byStatus;
        }

        if (rateLimitRejected)
        {
            return RateLimited;
        }

        var subtype = Str(result?["subtype"]);
        if (subtype is "error_max_turns" or "error_max_budget_usd" or "error_max_structured_output_retries")
        {
            return AgentError;
        }

        return ClassifyByMessage(ExtractClaudeErrorMessage(result));
    }

    /// <summary>
    /// Classifies a failed Codex turn from structured <c>TurnError</c> fields first
    /// (<c>misalignment</c>, <c>codexErrorInfo</c> variant or nested <c>httpStatusCode</c>, active rate-limit state),
    /// falling back to message text only when structured fields are absent or <c>other</c>.
    /// </summary>
    public static string ClassifyCodex(JsonObject? turnError, bool rateLimitReached = false)
    {
        if (turnError?["misalignment"] is JsonObject)
        {
            return ProviderPolicy;
        }

        var info = turnError?["codexErrorInfo"];
        if (ClassifyHttpStatus(CodexHttpStatus(info)) is { } byHttpStatus)
        {
            return byHttpStatus;
        }

        var code = CodexErrorCode(info);
        if (ClassifyStructuredCode(code) is { } byCode)
        {
            return byCode;
        }

        if (rateLimitReached)
        {
            return RateLimited;
        }

        return ClassifyByMessage(Str(turnError?["message"]));
    }

    /// <summary>Classifies a failed turn: structured provider code first, message text fallback only when absent or generic.</summary>
    public static string Classify(string? message, string? providerCode = null)
    {
        if (ClassifyStructuredCode(providerCode) is { } byCode)
        {
            return byCode;
        }

        return ClassifyByMessage(message);
    }

    internal static string? ExtractClaudeErrorMessage(JsonObject? result)
    {
        if (Str(result?["result"]) is { Length: > 0 } text)
        {
            return text;
        }

        if (result?["errors"] is JsonArray errors)
        {
            var joined = string.Join("\n", errors.Select(Str).Where(s => !string.IsNullOrWhiteSpace(s)));
            if (joined.Length > 0)
            {
                return joined;
            }
        }

        return null;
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

    /// <summary>Extracts <c>httpStatusCode</c> from a Codex <c>codexErrorInfo</c> object variant when present.</summary>
    public static int? CodexHttpStatus(JsonNode? info)
    {
        if (info is not JsonObject o)
        {
            return null;
        }

        foreach (var (_, value) in o)
        {
            if (value is JsonObject detail && Int(detail["httpStatusCode"]) is { } status)
            {
                return status;
            }
        }

        return null;
    }

    private static string? ClassifyClaudeAssistantError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return null;
        }

        return error.ToLowerInvariant() switch
        {
            "authentication_failed" or "cloud_credential_error" => AuthExpired,
            "rate_limit" => RateLimited,
            "oauth_org_not_allowed" or "account_on_hold" or "verification_required" or "billing_error" => ProviderPolicy,
            "invalid_request" or "model_not_found" or "server_error" or "overloaded" or "max_output_tokens" => AgentError,
            _ => null,
        };
    }

    private static string? ClassifyAnthropicApiErrorType(string? errorType)
    {
        if (string.IsNullOrWhiteSpace(errorType))
        {
            return null;
        }

        return errorType.ToLowerInvariant() switch
        {
            "authentication_error" => AuthExpired,
            "rate_limit_error" => RateLimited,
            "permission_error" => ProviderPolicy,
            "invalid_request_error" or "not_found_error" or "request_too_large" or "api_error" or "overloaded_error" => AgentError,
            _ => null,
        };
    }

    private static string? ClassifyHttpStatus(int? status) => status switch
    {
        401 => AuthExpired,
        429 => RateLimited,
        403 => ProviderPolicy,
        > 0 => AgentError,
        _ => null,
    };

    private static string? ClassifyStructuredCode(string? providerCode)
    {
        if (string.IsNullOrWhiteSpace(providerCode))
        {
            return null;
        }

        return providerCode.ToLowerInvariant() switch
        {
            "unauthorized" or "unauthenticated" or "providerautherror" or "autherror" or "authenticationerror" or "401"
                or "authentication_failed" or "authentication_error" or "cloud_credential_error" => AuthExpired,
            "usagelimitexceeded" or "ratelimitexceeded" or "apikeyspendlimitexceeded" or "projectspendlimitexceeded"
                or "organizationspendlimitexceeded" or "sessionbudgetexceeded" or "toomanyrequests" or "resource_exhausted"
                or "resourceexhausted" or "429" or "rate_limit" or "rate_limit_error" => RateLimited,
            "cyberpolicy" or "biopolicy" or "misalignmentpolicyviolation" or "inferencehookdenied" or "forbidden"
                or "accountsuspended" or "accountdisabled" or "modelproviderpolicyconflict" or "permission_error"
                or "oauth_org_not_allowed" or "account_on_hold" or "verification_required" or "billing_error" => ProviderPolicy,
            "contextwindowexceeded" or "modelnotfound" or "badrequest" or "internalservererror" or "serveroverloaded"
                or "flexunavailable" or "policycapacityunavailable" or "toomanydenials" or "threadrollbackfailed"
                or "sandboxerror" or "activeturnnotsteerable" or "httpconnectionfailed" or "responsestreamconnectionfailed"
                or "responsestreamdisconnected" or "responsetoomanyfailedattempts" => AgentError,
            _ => null,
        };
    }

    private static string ClassifyByMessage(string? message)
    {
        if (LooksLikeResumeNotFound(message))
        {
            return ResumeNotFound;
        }

        if (LooksLikeAuthFailure(message))
        {
            return AuthExpired;
        }

        if (RateLimit().IsMatch(message ?? string.Empty))
        {
            return RateLimited;
        }

        if (Policy().IsMatch(message ?? string.Empty))
        {
            return ProviderPolicy;
        }

        return AgentError;
    }

    private static bool LooksLikeResumeNotFound(string? text) =>
        text is not null && text.Contains("No conversation found with session ID", StringComparison.OrdinalIgnoreCase);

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

    private static int? Int(JsonNode? node) => node is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    [GeneratedRegex(@"usage limit|rate[ _-]?limit|hit your limit|limit reached|too many requests|\b429\b|quota exceeded|exceeded your (current )?quota|resource[_ ]exhausted", RegexOptions.IgnoreCase)]
    private static partial Regex RateLimit();

    [GeneratedRegex(@"permission_error|organization (has been )?disabled|account (has been )?(suspended|disabled|banned)|not (permitted|allowed) to use|violat\w* (our|the) (usage )?polic|terms of (service|use)", RegexOptions.IgnoreCase)]
    private static partial Regex Policy();
}
