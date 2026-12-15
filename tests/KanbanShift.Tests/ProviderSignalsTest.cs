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
            {"primary":{"usedPercent":100,"windowDurationMins":300,"resetsAt":1797255572},"rateLimitReachedType":"primary"}
            """);

        var quota = ProviderSignals.FromCodex(normal, Now)!;
        var limited = ProviderSignals.FromCodex(reached, Now)!;

        Assert.Equal([("5h", 6.0), ("7d", 17.0)], quota.Windows.Select(w => (w.Name, w.UsedPercent)));
        Assert.Equal(("plus", false), (quota.Plan, quota.Limited));
        Assert.True(limited.Limited);
        Assert.Equal(1_797_255_572_000L, limited.ResetsAt);
    }

    [Theory]
    [InlineData("OAuth token has expired. Please run /login", null, "auth_expired")]
    [InlineData("anything", "unauthorized", "auth_expired")]
    [InlineData("You've hit your usage limit · resets 5pm", null, "rate_limited")]
    [InlineData("Claude AI usage limit reached|1797248400", null, "rate_limited")]
    [InlineData("API Error: 429 Too Many Requests", null, "rate_limited")]
    [InlineData("stream ended", "usageLimitExceeded", "rate_limited")]
    [InlineData("API Error: 403 {\"type\":\"permission_error\"}", null, "provider_policy")]
    [InlineData("This organization has been disabled.", null, "provider_policy")]
    [InlineData("Tool failed: file not found", null, "agent_error")]
    [InlineData(null, "contextWindowExceeded", "agent_error")]
    public void Failed_turns_are_classified(string? message, string? code, string expected)
    {
        Assert.Equal(expected, ProviderSignals.Classify(message, code));
    }

    [Fact]
    public void Codex_error_info_may_be_a_string_or_an_object()
    {
        Assert.Equal("usageLimitExceeded", ProviderSignals.CodexErrorCode(JsonValue.Create("usageLimitExceeded")));
        Assert.Equal("httpConnectionFailed", ProviderSignals.CodexErrorCode(JsonNode.Parse("""{"httpConnectionFailed":{"httpStatusCode":502}}""")));
        Assert.Null(ProviderSignals.CodexErrorCode(null));
    }
}
