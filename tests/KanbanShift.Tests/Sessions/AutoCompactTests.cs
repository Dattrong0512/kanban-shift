using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Providers.Agents;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Usage;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

/// <summary>"Auto-compact at" (D8): the saved size, what each CLI receives, the context size it is compared with, and the saved notice.</summary>
public sealed class AutoCompactTests
{
    private const string SettingPath = "/api/settings/auto-compact";

    private static Task<JsonElement> SaveAsync(SessionsTests.Env env, object? tokens, HttpStatusCode expected = HttpStatusCode.OK) =>
        env.Ctx.JsonAsync(HttpMethod.Put, SettingPath, new
        {
            thresholdTokens = tokens,
        }, expected);

    private static Task<JsonElement> StartAsync(SessionsTests.Env env, object body, HttpStatusCode expected = HttpStatusCode.OK) =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/sessions", body, expected);

    private static async Task<JsonElement> WaitForReplyAsync(SessionsTests.Env env, string sessionId)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);
        JsonElement detail = default;
        while (DateTime.UtcNow < deadline)
        {
            detail = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{sessionId}");
            if (detail.GetProperty("session").GetProperty("status").GetString() == "idle"
                && detail.GetProperty("messages").EnumerateArray().Any(m => m.GetProperty("role").GetString() == "assistant"))
            {
                return detail;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"Session {sessionId} never replied. Last: {detail.GetRawText()}");
    }

    private static AgentSessionSpec Spec(ProviderKind kind, long? autoCompactAt) =>
        new("s1", @"C:\ws", AgentMode.Ask, new ResolvedProfile(kind, "cli.exe", "default", ProfileAuthMode.Subscription, null, null, null), null,
            null, null, null, null, null, ApprovalMode.ReadOnly)
        {
            AutoCompactAtTokens = autoCompactAt,
        };

    [Fact]
    public async Task Setting_defaults_to_the_cli_accepts_only_the_offered_sizes_and_is_read_back_from_the_database()
    {
        await using var env = await SessionsTests.SetupAsync();
        var initial = await env.Ctx.JsonAsync(HttpMethod.Get, SettingPath);
        Assert.Equal(JsonValueKind.Null, initial.GetProperty("thresholdTokens").ValueKind);

        foreach (var tokens in AutoCompactChoices.Tokens)
        {
            Assert.Equal(tokens, (await SaveAsync(env, tokens)).GetProperty("thresholdTokens").GetInt64());
        }

        await SaveAsync(env, 300_000);
        foreach (var invalid in new object[] { 0, -100_000, 99_999, 250_000, 2_000_000, 200_000.5, "200000", true })
        {
            var error = await SaveAsync(env, invalid, HttpStatusCode.BadRequest);
            Assert.Equal("invalid_auto_compact", error.GetProperty("code").GetString());
        }

        var missing = await env.Ctx.JsonAsync(HttpMethod.Put, SettingPath, new { }, HttpStatusCode.BadRequest);
        Assert.Equal("invalid_auto_compact", missing.GetProperty("code").GetString());

        // A new store on the same database is what a restarted app sees.
        var services = env.Ctx.F.App.Services;
        var restarted = new AppSettingsStore(services.GetRequiredService<SqliteDatabase>(), services.GetRequiredService<OutboxSignal>(),
            services.GetRequiredService<SessionOptions>(), services.GetRequiredService<TimeProvider>());
        Assert.Equal(300_000, (await restarted.GetAutoCompactAsync()).ThresholdTokens);

        await SaveAsync(env, null);
        Assert.Null((await restarted.GetAutoCompactAsync()).ThresholdTokens);
    }

    [Fact]
    public void Each_cli_gets_the_size_through_its_documented_setting_and_nothing_by_default()
    {
        Assert.Null(ClaudeCodeAgent.BuildEnvironment(Spec(ProviderKind.ClaudeCode, null)));
        var environment = ClaudeCodeAgent.BuildEnvironment(Spec(ProviderKind.ClaudeCode, 200_000))!;
        Assert.Equal(("CLAUDE_CODE_AUTO_COMPACT_WINDOW", "200000"), (Assert.Single(environment).Key, environment.Values.Single()));

        var byDefault = CodexAgent.BuildThreadParams(Spec(ProviderKind.Codex, null))["config"]!.AsObject();
        Assert.False(byDefault.ContainsKey("model_auto_compact_token_limit"));
        var limited = CodexAgent.BuildThreadParams(Spec(ProviderKind.Codex, 200_000))["config"]!.AsObject();
        Assert.Equal(200_000, limited["model_auto_compact_token_limit"]!.GetValue<long>());
        Assert.True(limited.ContainsKey("mcp_servers"));
    }

    [Fact]
    public async Task Chats_launch_with_the_saved_size_and_workflow_steps_do_not()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        await SaveAsync(env, 200_000);
        foreach (var provider in new[] { "claudeCode", "codex" })
        {
            var started = await StartAsync(env, new
            {
                provider,
                mode = "ask",
                text = "Hello",
            });
            await WaitForReplyAsync(env, started.GetProperty("id").GetString()!);
        }

        var chat = env.Claude.Log().Last(e => e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "-p"));
        Assert.Equal("200000", chat["autoCompactWindow"]!.GetValue<string>());
        var thread = File.ReadAllLines(Path.Combine(env.Codex.Dir, "fake-events.jsonl")).Select(l => JsonNode.Parse(l)!)
            .Last(e => e["event"]!.GetValue<string>() == "codex-thread/start");
        Assert.Equal(200_000, thread["payload"]!["autoCompactTokenLimit"]!.GetValue<long>());

        var launches = env.Claude.Log().Count;
        await WorkflowTests.StartAsync(env);
        JsonObject? step = null;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (step is null && DateTime.UtcNow < deadline)
        {
            step = env.Claude.Log().Skip(launches).FirstOrDefault(e => e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "--json-schema"));
            await Task.Delay(100);
        }

        Assert.NotNull(step);
        Assert.Null(step["autoCompactWindow"]);
    }

    [Fact]
    public async Task Claude_context_size_is_the_latest_request_not_the_sum_of_the_turn()
    {
        await using var env = await SessionsTests.SetupAsync();
        object Request(string id, int cached, int output, string? parent = null) => new
        {
            type = "stream_event",
            parent_tool_use_id = parent,
            @event = new
            {
                type = "message_start",
                message = new { id, model = "claude-opus-5-5", usage = new { input_tokens = 10, cache_creation_input_tokens = 990, cache_read_input_tokens = cached, output_tokens = output } },
            },
        };
        WorkflowTests.Script(env.Claude, new
        {
            match = "Measure",
            events = new object[]
            {
                new { type = "system", subtype = "init", session_id = "cli-size", model = "claude-opus-5-5", apiKeySource = "none" },
                Request("m1", 90_000, 1),
                Request("m2", 120_000, 1),
                new { type = "stream_event", @event = new { type = "message_delta", usage = new { output_tokens = 500 } } },
                Request("sub", 700_000, 1, parent: "toolu_1"),
                new { type = "assistant", message = new { id = "m2", content = new object[] { new { type = "text", text = "Done." } } } },
                new
                {
                    type = "result",
                    subtype = "success",
                    is_error = false,
                    usage = new { input_tokens = 20, cache_creation_input_tokens = 1_980, cache_read_input_tokens = 210_000, output_tokens = 900 },
                    modelUsage = new Dictionary<string, object>
                    {
                        ["claude-haiku-5-5"] = new { contextWindow = 200_000 },
                        ["claude-opus-5-5"] = new { contextWindow = 1_000_000 },
                    },
                },
            },
        }, new
        {
            match = "Compacted",
            events = new object[]
            {
                new { type = "system", subtype = "compact_boundary", compact_metadata = new { trigger = "auto", pre_tokens = 190_000 } },
                new { type = "assistant", message = new { id = "m3", content = new object[] { new { type = "text", text = "Smaller." } } } },
                new { type = "result", subtype = "success", is_error = false, usage = new { input_tokens = 5_000, output_tokens = 10 } },
            },
        });
        var id = (await StartAsync(env, new
        {
            provider = "claudeCode",
            mode = "ask",
            text = "Measure",
        })).GetProperty("id").GetString()!;
        await WaitForReplyAsync(env, id);

        var stats = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{id}/stats");
        Assert.Equal(121_500, stats.GetProperty("contextUsedTokens").GetInt64());
        Assert.Equal(121_500, stats.GetProperty("contextStartTokens").GetInt64());
        Assert.Equal(1_000_000, stats.GetProperty("contextWindow").GetInt64());
        var parts = stats.GetProperty("contextBreakdown");
        Assert.Equal((1_000, 120_000, 500), (parts.GetProperty("input").GetInt64(), parts.GetProperty("cached").GetInt64(), parts.GetProperty("output").GetInt64()));

        // After the CLI compacted, the old size is no longer true and nothing is invented.
        // The test clock stands still, and turns are ordered by their start.
        env.Ctx.F.Time.Advance(TimeSpan.FromSeconds(1));
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/messages", new
        {
            text = "Compacted",
        });
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        do
        {
            await Task.Delay(100);
            stats = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{id}/stats");
        }
        while (stats.GetProperty("turns").GetInt32() < 2 && DateTime.UtcNow < deadline);

        Assert.Equal(2, stats.GetProperty("turns").GetInt32());
        Assert.Equal(JsonValueKind.Null, stats.GetProperty("contextUsedTokens").ValueKind);
        Assert.Equal(121_500, stats.GetProperty("contextStartTokens").GetInt64());
    }

    [Theory]
    [InlineData("claudeCode")]
    [InlineData("codex")]
    public async Task Automatic_compaction_starts_a_new_conversation_with_a_saved_notice_before_the_message(string provider)
    {
        await using var env = await SessionsTests.SetupAsync();
        WorkflowTests.Script(provider == "codex" ? env.Codex : env.Claude, new
        {
            match = "Use the blue banner",
            contextTokens = 210_000,
        });
        var first = (await StartAsync(env, new
        {
            provider,
            mode = "ask",
            text = "Use the blue banner",
        })).GetProperty("id").GetString()!;
        var before = await WaitForReplyAsync(env, first);
        var stats = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{first}/stats");
        Assert.InRange(stats.GetProperty("contextUsedTokens").GetInt64(), 210_000, 211_000);

        var second = (await StartAsync(env, new
        {
            provider,
            mode = "ask",
            text = "Next message",
            continueConversation = false,
            includeSummary = true,
            autoCompactedAt = 200_000,
        })).GetProperty("id").GetString()!;
        var after = await WaitForReplyAsync(env, second);
        Assert.NotEqual(before.GetProperty("session").GetProperty("cliSessionId").GetString(), after.GetProperty("session").GetProperty("cliSessionId").GetString());

        var notice = Assert.Single(after.GetProperty("events").EnumerateArray(), e => e.GetProperty("type").GetString() == "notice");
        Assert.Equal("context_compacted", notice.GetProperty("data").GetProperty("code").GetString());
        Assert.Equal("Context reached 200K, so older messages were summarized.", notice.GetProperty("data").GetProperty("message").GetString());
        var message = Assert.Single(after.GetProperty("messages").EnumerateArray(), m => m.GetProperty("role").GetString() == "user");
        Assert.Equal("Next message", message.GetProperty("content").GetString());
        Assert.True(notice.GetProperty("seq").GetInt64() < message.GetProperty("seq").GetInt64());
    }

    [Fact]
    public async Task Automatic_compaction_never_replaces_a_running_turn_and_needs_a_summary()
    {
        await using var env = await SessionsTests.SetupAsync();
        var running = (await StartAsync(env, new
        {
            provider = "claudeCode",
            mode = "ask",
            text = "[slow] Long answer",
        })).GetProperty("id").GetString()!;
        var busy = await StartAsync(env, new
        {
            provider = "claudeCode",
            mode = "ask",
            text = "Next",
            includeSummary = true,
            autoCompactedAt = 200_000,
        }, HttpStatusCode.Conflict);
        Assert.Equal("ticket_busy", busy.GetProperty("code").GetString());
        var detail = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{running}");
        Assert.NotEqual("completed", detail.GetProperty("session").GetProperty("status").GetString());

        foreach (var (at, summary, reopen) in new[] { (150_000, true, false), (200_000, false, false), (200_000, true, true) })
        {
            var error = await StartAsync(env, new
            {
                provider = "claudeCode",
                mode = "ask",
                text = "Next",
                continueConversation = reopen,
                includeSummary = summary,
                autoCompactedAt = at,
            }, HttpStatusCode.BadRequest);
            Assert.Equal("invalid_request", error.GetProperty("code").GetString());
        }
    }

    [Theory]
    [InlineData("claude-opus-5-5", 1_000_000)]
    [InlineData("claude-opus-4-7", 1_000_000)]
    [InlineData("claude-opus-4-6", 200_000)]
    [InlineData("claude-sonnet-5", 1_000_000)]
    [InlineData("claude-sonnet-4-5-20250929", 200_000)]
    [InlineData("claude-opus-4-20250514", 200_000)]
    [InlineData("claude-haiku-4-5", 200_000)]
    [InlineData("claude-haiku-5-5", 1_000_000)]
    [InlineData("sonnet", 1_000_000)]
    [InlineData("", null)]
    [InlineData("my-gateway-model", null)]
    public void Claude_window_before_the_first_report_follows_the_documented_defaults(string model, int? expected)
    {
        Assert.Equal((long?)expected, UsageService.DefaultClaudeContextWindow(model));
    }
}
