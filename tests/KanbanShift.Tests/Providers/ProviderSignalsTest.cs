using System.Text.Json.Nodes;
using KanbanShift.Modules.Providers.Agents;

namespace KanbanShift.Tests;

/// <summary>D5: quota reports and error classification, on the payloads recorded in PoC-Claude / PoC-Codex.</summary>
public class ProviderSignalsTest
{
    private const long Now = 1_797_237_673_736;

    [Fact]
    public void Claude_rate_limit_event_becomes_5h_and_7d_windows()
    {
        var info = JsonNode.Parse("""
            {"status":"allowed","resetsAt":1797248400,"rateLimitType":"five_hour","overageStatus":"rejected","overageDisabledReason":"org_level_disabled",
             "isUsingOverage":false,"unifiedWindows":{"five_hour":{"utilization":0.39,"resetsAt":1797248400,"status":"allowed"},
             "seven_day":{"utilization":0.31,"resetsAt":1797645600,"status":"allowed"}}}
            """);

        var quota = ProviderSignals.FromClaude(info, Now)!;

        Assert.False(quota.Limited);
        Assert.Null(quota.ResetsAt);
        Assert.Equal([("5h", 39.0, 1_797_248_400_000L), ("7d", 31.0, 1_797_645_600_000L)],
            quota.Windows.Select(w => (w.Name, w.UsedPercent, w.ResetsAt!.Value)));
        Assert.Equal(Now, quota.UpdatedAt);
    }

    [Fact]
    public void Claude_rejected_window_is_a_limit_with_its_reset_time()
    {
        var info = JsonNode.Parse("""
            {"status":"rejected","resetsAt":1797248400,"isUsingOverage":false,
             "unifiedWindows":{"five_hour":{"utilization":1.0,"resetsAt":1797248400,"status":"rejected"}}}
            """);

        var quota = ProviderSignals.FromClaude(info, Now)!;

        Assert.True(quota.Limited);
        Assert.Equal(1_797_248_400_000L, quota.ResetsAt);
        Assert.True(Assert.Single(quota.Windows).Limited);
    }

    [Fact]
    public void Codex_rate_limits_map_window_durations_and_reached_limit()
    {
        var normal = JsonNode.Parse("""
            {"limitId":"codex","limitName":null,"primary":{"usedPercent":6,"windowDurationMins":300,"resetsAt":1797255572},
             "secondary":{"usedPercent":17,"windowDurationMins":10080,"resetsAt":1797673943},
             "credits":{"hasCredits":false,"unlimited":false,"balance":"0"},"planType":"plus","rateLimitReachedType":null}
            """);
        var reached = JsonNode.Parse("""
            {"primary":{"usedPercent":100,"windowDurationMins":300,"resetsAt":1797255572},"rateLimitReachedType":"rate_limit_reached"}
            """);

        var quota = ProviderSignals.FromCodex(normal, Now)!;
        var limited = ProviderSignals.FromCodex(reached, Now)!;

        Assert.Equal([("5h", 6.0), ("7d", 17.0)], quota.Windows.Select(w => (w.Name, w.UsedPercent)));
        Assert.Equal(("plus", false), (quota.Plan, quota.Limited));
        Assert.True(limited.Limited);
        Assert.Equal(1_797_255_572_000L, limited.ResetsAt);
    }

    [Fact]
    public void Claude_overage_and_flat_rate_limit_payloads_are_parsed()
    {
        var overage = JsonNode.Parse("""
            {"status":"rejected","resetsAt":1797248400,"isUsingOverage":true,
             "unifiedWindows":{"five_hour":{"utilization":1.0,"resetsAt":1797248400,"status":"rejected"}}}
            """);
        var flat = JsonNode.Parse("""
            {"status":"rejected","resetsAt":1797248400,"rateLimitType":"five_hour","utilization":1.0,"isUsingOverage":false}
            """);

        var overageQuota = ProviderSignals.FromClaude(overage, Now)!;
        var flatQuota = ProviderSignals.FromClaude(flat, Now)!;

        Assert.True(overageQuota.UsingOverage);
        Assert.False(overageQuota.Limited);
        Assert.Null(overageQuota.ResetsAt);
        Assert.True(flatQuota.Limited);
        Assert.Equal(1_797_248_400_000L, flatQuota.ResetsAt);
        Assert.Equal(("5h", 100.0, true), (flatQuota.Windows[0].Name, flatQuota.Windows[0].UsedPercent, flatQuota.Windows[0].Limited));
    }

    [Fact]
    public void Codex_spend_control_reached_sets_limited_and_uses_individual_reset()
    {
        var spendControl = JsonNode.Parse("""
            {"primary":{"usedPercent":12,"windowDurationMins":300,"resetsAt":null},
             "spendControlReached":true,
             "individualLimit":{"limit":"100","used":"100","remainingPercent":0,"resetsAt":1797299999,"unit":"credit"}}
            """);

        var quota = ProviderSignals.FromCodex(spendControl, Now)!;

        Assert.True(quota.Limited);
        Assert.Equal(1_797_299_999_000L, quota.ResetsAt);
    }

    [Theory]
    [InlineData("OAuth token has expired. Please run /login", null, "auth_expired")]
    [InlineData("anything", "unauthorized", "auth_expired")]
    [InlineData("You've hit your usage limit · resets 5pm", null, "rate_limited")]
    [InlineData("Claude AI usage limit reached|1797248400", null, "rate_limited")]
    [InlineData("API Error: 429 Too Many Requests", null, "rate_limited")]
    [InlineData("stream ended", "usageLimitExceeded", "rate_limited")]
    [InlineData("stream ended", "apiKeySpendLimitExceeded", "rate_limited")]
    [InlineData("stream ended", "cyberPolicy", "provider_policy")]
    [InlineData("stream ended", "misalignmentPolicyViolation", "provider_policy")]
    [InlineData("stream ended", "inferenceHookDenied", "provider_policy")]
    [InlineData("API Error: 403 {\"type\":\"permission_error\"}", null, "provider_policy")]
    [InlineData("This organization has been disabled.", null, "provider_policy")]
    [InlineData("Tool failed: file not found", null, "agent_error")]
    [InlineData("No conversation found with session ID: abc-123", null, "resume_not_found")]
    [InlineData(null, "contextWindowExceeded", "agent_error")]
    [InlineData("You hit your usage limit of context tokens", "contextWindowExceeded", "agent_error")]
    [InlineData("Selected model hit policy capacity limit", "policyCapacityUnavailable", "agent_error")]
    public void Failed_turns_are_classified(string? message, string? code, string expected)
    {
        Assert.Equal(expected, ProviderSignals.Classify(message, code));
    }

    [Theory]
    [InlineData("""{"type":"result","subtype":"success","is_error":true,"api_error_status":401,"api_error_type":"authentication_error","result":"x"}""", "authentication_failed", null, null, false, "auth_expired")]
    [InlineData("""{"type":"result","subtype":"success","is_error":true,"result":"x"}""", "rate_limit", null, null, false, "rate_limited")]
    [InlineData("""{"type":"result","subtype":"success","is_error":true,"result":"x"}""", "oauth_org_not_allowed", null, null, false, "provider_policy")]
    [InlineData("""{"type":"result","subtype":"success","is_error":true,"result":"x"}""", "account_on_hold", null, null, false, "provider_policy")]
    [InlineData("""{"type":"result","subtype":"success","is_error":true,"result":"x"}""", "billing_error", null, null, false, "provider_policy")]
    [InlineData("""{"type":"result","subtype":"success","is_error":true,"api_error_type":"rate_limit_error","result":"x"}""", null, null, null, false, "rate_limited")]
    [InlineData("""{"type":"result","subtype":"success","is_error":true,"api_error_status":403,"result":"x"}""", null, null, null, false, "provider_policy")]
    [InlineData("""{"type":"result","subtype":"success","is_error":true,"result":"x"}""", null, null, null, true, "rate_limited")]
    [InlineData("""{"type":"result","subtype":"success","is_error":true,"api_error_status":400,"api_error_type":"invalid_request_error","result":"usage limit mentioned in prompt"}""", "invalid_request", null, null, false, "agent_error")]
    [InlineData("""{"type":"result","subtype":"error_max_turns","is_error":true,"result":"hit your limit of turns"}""", null, null, null, false, "agent_error")]
    [InlineData("""{"type":"result","subtype":"error_during_execution","is_error":true,"errors":["OAuth session expired"]}""", null, null, null, false, "auth_expired")]
    public void Claude_errors_prefer_structured_fields_before_message_fallback(string resultJson, string? assistantError, string? apiErrorType, int? apiErrorStatus,
        bool rateLimitRejected, string expected)
    {
        var result = JsonNode.Parse(resultJson)!.AsObject();

        Assert.Equal(expected, ProviderSignals.ClassifyClaude(result, assistantError, apiErrorType, apiErrorStatus, rateLimitRejected));
    }

    [Theory]
    [InlineData("""{"message":"x","codexErrorInfo":"unauthorized"}""", false, "auth_expired")]
    [InlineData("""{"message":"x","codexErrorInfo":"usageLimitExceeded"}""", false, "rate_limited")]
    [InlineData("""{"message":"x","codexErrorInfo":"rateLimitExceeded"}""", false, "rate_limited")]
    [InlineData("""{"message":"x","codexErrorInfo":"organizationSpendLimitExceeded"}""", false, "rate_limited")]
    [InlineData("""{"message":"x","codexErrorInfo":"cyberPolicy"}""", false, "provider_policy")]
    [InlineData("""{"message":"x","codexErrorInfo":"misalignmentPolicyViolation"}""", false, "provider_policy")]
    [InlineData("""{"message":"x","codexErrorInfo":"other","misalignment":{"errorType":"policy"}}""", false, "provider_policy")]
    [InlineData("""{"message":"x","codexErrorInfo":{"httpConnectionFailed":{"httpStatusCode":401}}}""", false, "auth_expired")]
    [InlineData("""{"message":"x","codexErrorInfo":{"responseStreamConnectionFailed":{"httpStatusCode":429}}}""", false, "rate_limited")]
    [InlineData("""{"message":"x","codexErrorInfo":{"responseTooManyFailedAttempts":{"httpStatusCode":403}}}""", false, "provider_policy")]
    [InlineData("""{"message":"usage limit text","codexErrorInfo":{"httpConnectionFailed":{"httpStatusCode":502}}}""", false, "agent_error")]
    [InlineData("""{"message":"usage limit text","codexErrorInfo":"contextWindowExceeded"}""", true, "agent_error")]
    [InlineData("""{"message":"x","codexErrorInfo":"other"}""", true, "rate_limited")]
    [InlineData("""{"message":"Too many requests","codexErrorInfo":"other"}""", false, "rate_limited")]
    public void Codex_errors_prefer_structured_fields_before_message_fallback(string turnErrorJson, bool rateLimitReached, string expected)
    {
        var error = JsonNode.Parse(turnErrorJson)!.AsObject();

        Assert.Equal(expected, ProviderSignals.ClassifyCodex(error, rateLimitReached));
    }

    [Fact]
    public void Codex_error_info_may_be_a_string_or_an_object()
    {
        Assert.Equal("usageLimitExceeded", ProviderSignals.CodexErrorCode(JsonValue.Create("usageLimitExceeded")));
        Assert.Equal("httpConnectionFailed", ProviderSignals.CodexErrorCode(JsonNode.Parse("""{"httpConnectionFailed":{"httpStatusCode":502}}""")));
        Assert.Equal(502, ProviderSignals.CodexHttpStatus(JsonNode.Parse("""{"httpConnectionFailed":{"httpStatusCode":502}}""")));
        Assert.Null(ProviderSignals.CodexHttpStatus(JsonValue.Create("usageLimitExceeded")));
        Assert.Null(ProviderSignals.CodexErrorCode(null));
    }
}
