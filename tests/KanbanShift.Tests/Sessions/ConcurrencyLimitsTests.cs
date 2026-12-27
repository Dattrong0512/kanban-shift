using System.Net;
using System.Text.Json;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

/// <summary>Phase 3: configurable parallel-agent concurrency limits (<c>app_settings</c>) and shared live slot enforcement.</summary>
public sealed class ConcurrencyLimitsTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(45);

    private static Task<JsonElement> StartAsync(SessionsTests.Env env, string provider, string text, int ticket, string mode = "ask") =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[ticket]}/sessions", new
        {
            provider,
            mode,
            text,
        });

    private static Task<JsonElement> DetailAsync(SessionsTests.Env env, string sessionId) =>
        env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{sessionId}");

    private static string Status(JsonElement detail) => detail.GetProperty("session").GetProperty("status").GetString()!;

    private static async Task<JsonElement> WaitAsync(SessionsTests.Env env, string sessionId, Func<JsonElement, bool> done, string what)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        JsonElement detail = default;
        while (DateTime.UtcNow < deadline)
        {
            detail = await DetailAsync(env, sessionId);
            if (done(detail))
            {
                return detail;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"Session {sessionId} never reached: {what}. Last: {detail.GetRawText()}");
    }

    [Fact]
    public async Task Concurrency_settings_default_to_three_validate_bounds_persist_and_emit_realtime_event()
    {
        await using var env = await SessionsTests.SetupAsync(tickets: 1);

        var initial = await env.Ctx.JsonAsync(HttpMethod.Get, "/api/settings/concurrency");
        Assert.Equal(3, initial.GetProperty("maxConcurrentAgents").GetInt32());
        Assert.Equal(3, initial.GetProperty("maxPerSubscription").GetInt32());

        // Validation: per subscription must be 1..5, agents at once must be 1..16.
        var badSubHigh = await env.Ctx.JsonAsync(HttpMethod.Put, "/api/settings/concurrency", new
        {
            maxConcurrentAgents = 4,
            maxPerSubscription = 6,
        }, HttpStatusCode.BadRequest);
        Assert.Equal("invalid_limits", badSubHigh.GetProperty("code").GetString());

        var badSubLow = await env.Ctx.JsonAsync(HttpMethod.Put, "/api/settings/concurrency", new
        {
            maxConcurrentAgents = 4,
            maxPerSubscription = 0,
        }, HttpStatusCode.BadRequest);
        Assert.Equal("invalid_limits", badSubLow.GetProperty("code").GetString());

        var badGlobalLow = await env.Ctx.JsonAsync(HttpMethod.Put, "/api/settings/concurrency", new
        {
            maxConcurrentAgents = 0,
            maxPerSubscription = 3,
        }, HttpStatusCode.BadRequest);
        Assert.Equal("invalid_limits", badGlobalLow.GetProperty("code").GetString());

        var badGlobalHigh = await env.Ctx.JsonAsync(HttpMethod.Put, "/api/settings/concurrency", new
        {
            maxConcurrentAgents = 17,
            maxPerSubscription = 3,
        }, HttpStatusCode.BadRequest);
        Assert.Equal("invalid_limits", badGlobalHigh.GetProperty("code").GetString());

        // Local auth & CSRF protection (D12): unauthenticated requests and CSRF-less PUTs are rejected.
        using (var client = env.Ctx.F.Client())
        {
            using (var anon = new HttpRequestMessage(HttpMethod.Get, "/api/settings/concurrency"))
            using (var res = await client.SendAsync(anon))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            }

            using (var noCsrf = new HttpRequestMessage(HttpMethod.Put, "/api/settings/concurrency")
            {
                Content = new StringContent("""{"maxConcurrentAgents":4,"maxPerSubscription":3}""", System.Text.Encoding.UTF8, "application/json"),
            })
            {
                noCsrf.Headers.Add("Origin", env.Ctx.F.Origin);
                noCsrf.Headers.Add("Cookie", env.Ctx.Cookie);
                using var res = await client.SendAsync(noCsrf);
                Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
            }
        }

        // Realtime notification on valid save.
        await using var hub = new HubConnectionBuilder()
            .WithUrl(env.Ctx.F.Origin + "/hubs/app", o =>
            {
                o.Headers["Cookie"] = env.Ctx.Cookie;
                o.Headers["Origin"] = env.Ctx.F.Origin;
            })
            .Build();
        var changed = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.On<JsonElement[]>("events", batch =>
        {
            foreach (var e in batch)
            {
                if (e.GetProperty("type").GetString() == SessionEventTypes.ConcurrencyLimitsChanged)
                {
                    changed.TrySetResult(e.GetProperty("payload"));
                }
            }
        });
        await hub.StartAsync();
        // A hub invocation waits for OnConnectedAsync to finish joining the global group.
        await hub.InvokeAsync("SubscribeProject", env.ProjectId);

        var saved = await env.Ctx.JsonAsync(HttpMethod.Put, "/api/settings/concurrency", new
        {
            maxConcurrentAgents = 5,
            maxPerSubscription = 4,
        });
        Assert.Equal(5, saved.GetProperty("maxConcurrentAgents").GetInt32());
        Assert.Equal(4, saved.GetProperty("maxPerSubscription").GetInt32());
        Assert.True(saved.GetProperty("updatedAt").GetInt64() > 0);

        var reloaded = await env.Ctx.JsonAsync(HttpMethod.Get, "/api/settings/concurrency");
        Assert.Equal(5, reloaded.GetProperty("maxConcurrentAgents").GetInt32());
        Assert.Equal(4, reloaded.GetProperty("maxPerSubscription").GetInt32());

        var payload = await changed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(5, payload.GetProperty("maxConcurrentAgents").GetInt32());
        Assert.Equal(4, payload.GetProperty("maxPerSubscription").GetInt32());
    }

    [Fact]
    public async Task Default_limits_run_three_agents_concurrently_fourth_waits_and_starts_when_slot_frees()
    {
        await using var env = await SessionsTests.SetupAsync(tickets: 4);

        var s1 = (await StartAsync(env, "claudeCode", "[slow] first", ticket: 0)).GetProperty("id").GetString()!;
        var s2 = (await StartAsync(env, "claudeCode", "[slow] second", ticket: 1)).GetProperty("id").GetString()!;
        var s3 = (await StartAsync(env, "claudeCode", "[slow] third", ticket: 2)).GetProperty("id").GetString()!;

        await WaitAsync(env, s1, d => Status(d) == "running", "s1 running");
        await WaitAsync(env, s2, d => Status(d) == "running", "s2 running");
        await WaitAsync(env, s3, d => Status(d) == "running", "s3 running");

        var s4 = await StartAsync(env, "claudeCode", "fourth", ticket: 3);
        var s4Id = s4.GetProperty("id").GetString()!;
        Assert.Equal("queued", s4.GetProperty("status").GetString());
        Assert.Equal(SessionQueueCodes.ConcurrencyLimit, s4.GetProperty("statusCode").GetString());

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{s1}/stop");
        await WaitAsync(env, s1, d => Status(d) == "cancelled", "s1 cancelled");

        var s4Detail = await WaitAsync(env, s4Id, d => Status(d) == "idle", "s4 started after slot freed");
        Assert.Contains(s4Detail.GetProperty("messages").EnumerateArray(),
            m => m.GetProperty("role").GetString() == "assistant" && m.GetProperty("content").GetString()!.Contains("fourth", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Raising_concurrency_limits_live_starts_waiting_fourth_agent_immediately()
    {
        await using var env = await SessionsTests.SetupAsync(tickets: 4);

        var s1 = (await StartAsync(env, "claudeCode", "[slow] first", ticket: 0)).GetProperty("id").GetString()!;
        var s2 = (await StartAsync(env, "claudeCode", "[slow] second", ticket: 1)).GetProperty("id").GetString()!;
        var s3 = (await StartAsync(env, "claudeCode", "[slow] third", ticket: 2)).GetProperty("id").GetString()!;

        await WaitAsync(env, s1, d => Status(d) == "running", "s1 running");
        await WaitAsync(env, s2, d => Status(d) == "running", "s2 running");
        await WaitAsync(env, s3, d => Status(d) == "running", "s3 running");

        var s4 = await StartAsync(env, "claudeCode", "fourth wakes on limit raise", ticket: 3);
        var s4Id = s4.GetProperty("id").GetString()!;
        Assert.Equal("queued", s4.GetProperty("status").GetString());
        Assert.Equal(SessionQueueCodes.ConcurrencyLimit, s4.GetProperty("statusCode").GetString());

        // Raise global limit to 4 while keeping per-subscription at 3 -> now waits on subscription limit!
        await env.Ctx.JsonAsync(HttpMethod.Put, "/api/settings/concurrency", new
        {
            maxConcurrentAgents = 4,
            maxPerSubscription = 3,
        });

        await WaitAsync(env, s4Id,
            d => Status(d) == "queued" && d.GetProperty("session").GetProperty("statusCode").GetString() == SessionQueueCodes.SubscriptionLimit,
            "s4 waiting_subscription");

        // Raise per-subscription limit to 4 -> 4th agent launches immediately without stopping any of the first 3!
        await env.Ctx.JsonAsync(HttpMethod.Put, "/api/settings/concurrency", new
        {
            maxConcurrentAgents = 4,
            maxPerSubscription = 4,
        });

        var s4Detail = await WaitAsync(env, s4Id, d => Status(d) == "idle", "s4 ran after live limit increase");
        Assert.Contains(s4Detail.GetProperty("messages").EnumerateArray(),
            m => m.GetProperty("role").GetString() == "assistant"
                 && m.GetProperty("content").GetString()!.Contains("fourth wakes on limit raise", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Shared_slot_coordinator_counts_terminals_alongside_sessions_and_wakes_queue_on_release()
    {
        await using var env = await SessionsTests.SetupAsync(tickets: 3);
        var slots = env.Ctx.F.App.Services.GetRequiredService<IAgentSlotCoordinator>();

        // Configure 3 global / 2 per subscription so we test both counters with terminal + session sharing.
        await env.Ctx.JsonAsync(HttpMethod.Put, "/api/settings/concurrency", new
        {
            maxConcurrentAgents = 3,
            maxPerSubscription = 2,
        });

        // Reserve 1 Claude subscription terminal slot via the shared coordinator.
        var term1 = await slots.TryAcquireAsync("term-1", AgentSlotSource.Terminal, ProviderKind.ClaudeCode, isSubscription: true);
        Assert.True(term1.Acquired);

        // Start 1 Claude structured session -> now 2 Claude subscription slots are occupied (1 terminal + 1 session).
        var s1 = (await StartAsync(env, "claudeCode", "[slow] first claude", ticket: 0)).GetProperty("id").GetString()!;
        await WaitAsync(env, s1, d => Status(d) == "running", "s1 running");

        // Second Claude structured session waits on waiting_subscription (global is 2/3, Claude sub is 2/2).
        var s2 = await StartAsync(env, "claudeCode", "second claude", ticket: 1);
        var s2Id = s2.GetProperty("id").GetString()!;
        Assert.Equal("queued", s2.GetProperty("status").GetString());
        Assert.Equal(SessionQueueCodes.SubscriptionLimit, s2.GetProperty("statusCode").GetString());

        // A Codex session still takes the 3rd global slot.
        var s3 = (await StartAsync(env, "codex", "[slow] codex third", ticket: 2)).GetProperty("id").GetString()!;
        await WaitAsync(env, s3, d => Status(d) == "running", "codex s3 running");

        // Another terminal trying to launch is blocked by waiting_slot (3/3 global).
        var blockedTerm = await slots.TryAcquireAsync("term-2", AgentSlotSource.Terminal, ProviderKind.Codex, isSubscription: true);
        Assert.False(blockedTerm.Acquired);
        Assert.Equal(SessionQueueCodes.ConcurrencyLimit, blockedTerm.WaitCode);

        // Releasing the Claude terminal frees both a global slot and a Claude subscription slot -> s2 starts immediately!
        slots.Release("term-1");
        var s2Detail = await WaitAsync(env, s2Id, d => Status(d) == "idle", "s2 started when terminal released");
        Assert.Contains(s2Detail.GetProperty("messages").EnumerateArray(),
            m => m.GetProperty("role").GetString() == "assistant"
                 && m.GetProperty("content").GetString()!.Contains("second claude", StringComparison.Ordinal));
    }
}
