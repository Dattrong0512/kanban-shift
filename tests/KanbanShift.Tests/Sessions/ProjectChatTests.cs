using System.Net;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Providers.Contracts;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.IssueTrackingTests;

namespace KanbanShift.Tests;

/// <summary>D44: a chat with one agent that belongs to a project and to no ticket. Jira is not connected in these tests.</summary>
public sealed class ProjectChatTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(45);

    private static readonly HttpMethod[] ReadThenWrite = [HttpMethod.Get, HttpMethod.Post];

    /// <summary>Two repositories in different places whose folders have the same name.</summary>
    private sealed record TwoProjects(SessionsTests.Env First, GitTestRepo OtherRepo, string OtherProject) : IAsyncDisposable
    {
        public Ctx Ctx => First.Ctx;

        public async Task<TwoProjects> RestartAsync() => this with { First = await First.RestartAsync() };

        public async ValueTask DisposeAsync()
        {
            await First.DisposeAsync();
            OtherRepo.Dispose();
        }
    }

    private static async Task<TwoProjects> SetupAsync()
    {
        var fake = await FakeAtlassianMcp.StartAsync();
        var host = await HostFixture.StartAsync();
        var (cookie, csrf) = await host.LoginAsync();
        var ctx = new Ctx(host, fake, cookie, csrf);
        var repo = await GitTestRepo.CreateAsync(withRemote: false);
        var other = await GitTestRepo.CreateAsync(withRemote: false);
        Assert.Equal(Path.GetFileName(repo.Path), Path.GetFileName(other.Path));
        var state = new
        {
            loggedIn = true,
        };
        var claude = FakeAgent.Create(ProviderKind.ClaudeCode, state);
        var codex = FakeAgent.Create(ProviderKind.Codex, state);
        await ctx.JsonAsync(HttpMethod.Put, "/api/providers/claudeCode/path", new
        {
            path = claude.Exe,
        });
        await ctx.JsonAsync(HttpMethod.Put, "/api/providers/codex/path", new
        {
            path = codex.Exe,
        });
        var first = new SessionsTests.Env(ctx, repo, claude, codex, await AddProjectAsync(ctx, repo), []);
        return new TwoProjects(first, other, await AddProjectAsync(ctx, other));
    }

    private static async Task<string> AddProjectAsync(Ctx ctx, GitTestRepo repo) => (await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new
    {
        path = repo.Path,
    }, HttpStatusCode.Created)).GetProperty("id").GetString()!;

    private static Task<JsonElement> StartAsync(Ctx ctx, string projectId, string text, string provider = "claudeCode", string mode = "ask",
        string? approvalMode = null, HttpStatusCode expected = HttpStatusCode.OK) =>
        ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/sessions", new
        {
            provider,
            mode,
            text,
            approvalMode,
        }, expected);

    private static async Task<string> StartedAsync(Ctx ctx, string projectId, string text, string provider = "claudeCode", string mode = "ask",
        string? approvalMode = null) =>
        (await StartAsync(ctx, projectId, text, provider, mode, approvalMode)).GetProperty("id").GetString()!;

    private static Task<JsonElement> SendAsync(Ctx ctx, string projectId, string sessionId, string text, HttpStatusCode expected = HttpStatusCode.OK) =>
        ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/sessions/{sessionId}/messages", new
        {
            text,
        }, expected);

    private static Task<JsonElement> ListAsync(Ctx ctx, string projectId) => ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectId}/sessions");

    private static string Status(JsonElement detail) => detail.GetProperty("session").GetProperty("status").GetString()!;

    private static List<string> Texts(JsonElement detail, string role) =>
        [.. detail.GetProperty("messages").EnumerateArray().Where(m => m.GetProperty("role").GetString() == role).Select(m => m.GetProperty("content").GetString()!)];

    private static async Task<JsonElement> WaitAsync(Ctx ctx, string projectId, string sessionId, Func<JsonElement, bool> done)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        JsonElement detail = default;
        while (DateTime.UtcNow < deadline)
        {
            detail = await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectId}/sessions/{sessionId}");
            if (done(detail))
            {
                return detail;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"The chat never got there. Last: {detail.GetRawText()}");
    }

    private static Task<JsonElement> WaitRepliesAsync(Ctx ctx, string projectId, string sessionId, int replies = 1) =>
        WaitAsync(ctx, projectId, sessionId, d => Status(d) == "idle" && Texts(d, "assistant").Count >= replies);

    /// <summary>The starts of Claude that answered a chat, oldest first.</summary>
    private static List<(string Folder, List<string> Args)> Runs(FakeAgent claude) =>
        [.. claude.Log().Select(e => (Folder: e["cwd"]!.GetValue<string>(), Args: e["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToList()))
            .Where(r => r.Args.Contains("--append-system-prompt"))];

    private static string Arg(List<string> args, string name) => args[args.IndexOf(name) + 1];

    private static void AssertSameFolder(string expected, string actual) =>
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(expected)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(actual)),
            ignoreCase: OperatingSystem.IsWindows());

    [Fact]
    public async Task Chats_of_two_folders_with_the_same_name_work_each_in_its_own_folder()
    {
        await using var env = await SetupAsync();
        var (ctx, first, second) = (env.Ctx, env.First.ProjectId, env.OtherProject);

        var a = await StartedAsync(ctx, first, "[edit:marker-a.txt]", mode: "write", approvalMode: "autoEdits");
        var b = await StartedAsync(ctx, second, "[edit:marker-b.txt]", mode: "write", approvalMode: "autoEdits");
        await WaitRepliesAsync(ctx, first, a);
        await WaitRepliesAsync(ctx, second, b);

        // Back to the first one, after the second was in use.
        await SendAsync(ctx, first, a, "[edit:again-a.txt]");
        var detail = await WaitRepliesAsync(ctx, first, a, 2);

        Assert.Equal((first, JsonValueKind.Null), (detail.GetProperty("session").GetProperty("projectId").GetString(), detail.GetProperty("session").GetProperty("ticketId").ValueKind));
        Assert.True(File.Exists(Path.Combine(env.First.Repo.Path, "marker-a.txt")));
        Assert.True(File.Exists(Path.Combine(env.First.Repo.Path, "again-a.txt")));
        Assert.True(File.Exists(Path.Combine(env.OtherRepo.Path, "marker-b.txt")));
        Assert.False(File.Exists(Path.Combine(env.First.Repo.Path, "marker-b.txt")));
        Assert.False(File.Exists(Path.Combine(env.OtherRepo.Path, "marker-a.txt")));
        Assert.False(File.Exists(Path.Combine(env.OtherRepo.Path, "again-a.txt")));
        Assert.Equal([a], (await ListAsync(ctx, first)).EnumerateArray().Select(s => s.GetProperty("id").GetString()));
        Assert.Equal([b], (await ListAsync(ctx, second)).EnumerateArray().Select(s => s.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task A_chat_goes_on_in_the_same_conversation_and_folder_after_two_restarts_without_a_ticket()
    {
        var env = await SetupAsync();
        await using var owner = env;
        var id = await StartedAsync(env.Ctx, env.OtherProject, "Remember blue");
        var before = await WaitRepliesAsync(env.Ctx, env.OtherProject, id);
        var conversation = before.GetProperty("session").GetProperty("cliSessionId").GetString()!;

        env = await env.RestartAsync();
        env = await env.RestartAsync();

        var listed = Assert.Single((await ListAsync(env.Ctx, env.OtherProject)).EnumerateArray());
        Assert.Equal((id, "interrupted"), (listed.GetProperty("id").GetString(), listed.GetProperty("status").GetString()));
        Assert.Empty((await ListAsync(env.Ctx, env.First.ProjectId)).EnumerateArray());
        var runsBefore = Runs(env.First.Claude).Count;

        await SendAsync(env.Ctx, env.OtherProject, id, "Which color?");
        var after = await WaitRepliesAsync(env.Ctx, env.OtherProject, id, 2);

        Assert.Equal(["Remember blue", "Which color?"], Texts(after, "user"));
        var run = Assert.Single(Runs(env.First.Claude).Skip(runsBefore));
        Assert.Equal(conversation, Arg(run.Args, "--resume"));
        AssertSameFolder(env.OtherRepo.Path, run.Folder);
        await AssertNoTicketsAsync(env);
    }

    [Fact]
    public async Task Another_project_cannot_read_or_change_a_chat()
    {
        await using var env = await SetupAsync();
        var ctx = env.Ctx;
        var id = await StartedAsync(ctx, env.First.ProjectId, "Mine");
        await WaitRepliesAsync(ctx, env.First.ProjectId, id);

        var foreign = $"/api/projects/{env.OtherProject}/sessions/{id}";
        foreach (var path in new[] { foreign, foreign + "/events", foreign + "/queue" })
        {
            Assert.Equal("not_found", (await ctx.JsonAsync(HttpMethod.Get, path, expected: HttpStatusCode.NotFound)).GetProperty("code").GetString());
        }

        foreach (var action in new[] { "/interrupt", "/stop", "/run-next" })
        {
            Assert.Equal("not_found", (await ctx.JsonAsync(HttpMethod.Post, foreign + action, expected: HttpStatusCode.NotFound)).GetProperty("code").GetString());
        }

        await SendAsync(ctx, env.OtherProject, id, "Not yours", HttpStatusCode.NotFound);
        await ctx.JsonAsync(HttpMethod.Patch, foreign + "/settings", new
        {
            model = "opus",
        }, HttpStatusCode.NotFound);
        await ctx.JsonAsync(HttpMethod.Patch, foreign + "/approval-mode", new
        {
            approvalMode = "ask",
        }, HttpStatusCode.NotFound);
        await ctx.JsonAsync(HttpMethod.Post, foreign + "/approvals/any", new
        {
            decision = "allow",
        }, HttpStatusCode.NotFound);
        await ctx.JsonAsync(HttpMethod.Delete, foreign + "/queue/any", expected: HttpStatusCode.NotFound);

        var detail = await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.First.ProjectId}/sessions/{id}");
        Assert.Equal("idle", Status(detail));
        Assert.Equal(["Mine"], Texts(detail, "user"));
    }

    [Fact]
    public async Task A_removed_or_unknown_project_has_no_chats()
    {
        await using var env = await SetupAsync();
        var ctx = env.Ctx;
        var id = await StartedAsync(ctx, env.OtherProject, "Hello");
        await WaitRepliesAsync(ctx, env.OtherProject, id);
        await ctx.JsonAsync(HttpMethod.Delete, $"/api/projects/{env.OtherProject}", expected: HttpStatusCode.NoContent);

        foreach (var project in new[] { env.OtherProject, "unknown" })
        {
            await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{project}/sessions", expected: HttpStatusCode.NotFound);
            Assert.Equal("not_found", (await StartAsync(ctx, project, "Hello", expected: HttpStatusCode.NotFound)).GetProperty("code").GetString());
            await SendAsync(ctx, project, id, "Still there?", HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task Removing_a_project_stops_its_chat_and_no_other()
    {
        await using var env = await SetupAsync();
        var ctx = env.Ctx;
        var removed = await StartedAsync(ctx, env.OtherProject, "[slow] Long work", mode: "write");
        var kept = await StartedAsync(ctx, env.First.ProjectId, "[slow] Other work");
        await WaitAsync(ctx, env.OtherProject, removed, d => Status(d) == "running");
        await WaitAsync(ctx, env.First.ProjectId, kept, d => Status(d) == "running");

        await ctx.JsonAsync(HttpMethod.Delete, $"/api/projects/{env.OtherProject}", expected: HttpStatusCode.NoContent);

        // The routes of the project are gone, so its chat is read by its own id.
        Assert.Equal("cancelled", Status(await ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{removed}")));
        Assert.Equal("running", Status(await ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{kept}")));
    }

    [Fact]
    public async Task One_agent_gets_the_message_and_the_board_stays_empty()
    {
        await using var env = await SetupAsync();
        var (ctx, project) = (env.Ctx, env.First.ProjectId);
        var id = await StartedAsync(ctx, project, "[slow] A long answer");
        await WaitAsync(ctx, project, id, d => Status(d) == "running");

        var busy = await StartAsync(ctx, project, "Me too", provider: "codex", expected: HttpStatusCode.Conflict);
        Assert.Equal("project_busy", busy.GetProperty("code").GetString());

        // The other project is not in the way.
        await WaitRepliesAsync(ctx, env.OtherProject, await StartedAsync(ctx, env.OtherProject, "Hello", provider: "codex"));

        await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{project}/sessions/{id}/stop");
        var stopped = (await WaitAsync(ctx, project, id, d => Status(d) == "cancelled")).GetProperty("session");
        foreach (var name in new[] { "ticketId", "workflowStep", "stepGroup", "agentLabel" })
        {
            Assert.Equal(JsonValueKind.Null, stopped.GetProperty(name).ValueKind);
        }

        Assert.Single(Runs(env.First.Claude));
        await AssertNoTicketsAsync(env);
    }

    [Fact]
    public async Task A_new_chat_ends_the_idle_one_and_the_old_one_waits_while_the_new_one_works()
    {
        await using var env = await SetupAsync();
        var (ctx, project) = (env.Ctx, env.First.ProjectId);
        var old = await StartedAsync(ctx, project, "First");
        await WaitRepliesAsync(ctx, project, old);

        var next = await StartedAsync(ctx, project, "[slow] Second");
        await WaitAsync(ctx, project, next, d => Status(d) == "running");
        var ended = (await WaitAsync(ctx, project, old, d => Status(d) == "completed")).GetProperty("session");
        Assert.Equal("replaced_by_new_chat", ended.GetProperty("statusCode").GetString());
        Assert.Equal("project_busy", (await SendAsync(ctx, project, old, "Back to this", HttpStatusCode.Conflict)).GetProperty("code").GetString());

        await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{project}/sessions/{next}/stop");
        await SendAsync(ctx, project, old, "Back to this");
        await WaitRepliesAsync(ctx, project, old, 2);
        Assert.Equal([old, next], (await ListAsync(ctx, project)).EnumerateArray().Select(s => s.GetProperty("id").GetString()));

        // An idle chat only waits for the user, so going back to the other one needs no extra step.
        await SendAsync(ctx, project, next, "Short this time");
        await WaitRepliesAsync(ctx, project, next, 2);
        Assert.Equal([next, old], (await ListAsync(ctx, project)).EnumerateArray().Select(s => s.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task Live_events_reach_only_the_project_of_the_chat()
    {
        await using var env = await SetupAsync();
        await using var own = await ListenAsync(env.Ctx, env.First.ProjectId);
        await using var foreign = await ListenAsync(env.Ctx, env.OtherProject);
        await using var global = await ListenAsync(env.Ctx, null);

        var id = await StartedAsync(env.Ctx, env.First.ProjectId, "Hello there");
        await WaitRepliesAsync(env.Ctx, env.First.ProjectId, id);
        var deadline = DateTime.UtcNow + WaitLimit;
        while (!own.Types(id).Contains("turnCompleted") && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.Contains("delta", own.Types(id));
        Assert.Contains("turnCompleted", own.Types(id));
        Assert.Empty(foreign.Types(id));
        Assert.Empty(global.Types(id));
    }

    [Fact]
    public async Task A_lost_conversation_starts_again_with_a_summary_of_this_chat_only()
    {
        await using var env = await SetupAsync();
        var (ctx, project) = (env.Ctx, env.First.ProjectId);
        await WaitRepliesAsync(ctx, project, await StartedAsync(ctx, project, "Secret of another chat"));
        var id = await StartedAsync(ctx, project, "Remember blue");
        await WaitRepliesAsync(ctx, project, id);
        await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{project}/sessions/{id}/stop");
        env.First.Claude.SetState(new
        {
            loggedIn = true,
            conversations = "lost",
        });

        await SendAsync(ctx, project, id, "Which color?");
        var detail = await WaitRepliesAsync(ctx, project, id, 2);

        Assert.Equal(["Remember blue", "Which color?"], Texts(detail, "user"));
        Assert.Contains(detail.GetProperty("events").EnumerateArray(), e => e.GetProperty("type").GetString() == "notice"
            && e.GetProperty("data").GetProperty("code").GetString() == "conversation_restarted");
        var run = Runs(env.First.Claude)[^1];
        var brief = Arg(run.Args, "--append-system-prompt");
        Assert.DoesNotContain("--resume", run.Args);
        Assert.Contains("User: Remember blue", brief, StringComparison.Ordinal);
        Assert.DoesNotContain("Secret of another chat", brief, StringComparison.Ordinal);
        AssertSameFolder(env.First.Repo.Path, run.Folder);
    }

    [Fact]
    public async Task Ticket_chats_and_project_chats_of_one_project_stay_apart()
    {
        await using var env = await SessionsTests.SetupAsync();
        var (ctx, project, ticket) = (env.Ctx, env.ProjectId, env.Tickets[0]);
        var ticketChat = (await ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticket}/sessions", new
        {
            provider = "codex",
            mode = "ask",
            text = "About the ticket",
        })).GetProperty("id").GetString()!;
        var projectChat = await StartedAsync(ctx, project, "About the project");
        await WaitRepliesAsync(ctx, project, projectChat);

        Assert.Equal([projectChat], (await ListAsync(ctx, project)).EnumerateArray().Select(s => s.GetProperty("id").GetString()));
        Assert.Equal([ticketChat], (await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticket}/sessions")).EnumerateArray().Select(s => s.GetProperty("id").GetString()));
        foreach (var method in ReadThenWrite)
        {
            var path = $"/api/projects/{project}/sessions/{ticketChat}" + (method == HttpMethod.Get ? "" : "/stop");
            await ctx.JsonAsync(method, path, expected: HttpStatusCode.NotFound);
        }

        // The project chat did not replace the ticket chat, and the board still shows one card with one agent.
        var still = await ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{ticketChat}");
        Assert.NotEqual("completed", Status(still));
        Assert.Equal(ticket, Assert.Single((await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{project}/tickets")).EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal([ticket], (await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{project}/agents")).EnumerateArray().Select(a => a.GetProperty("ticketId").GetString()));
    }

    private static async Task AssertNoTicketsAsync(TwoProjects env)
    {
        foreach (var project in new[] { env.First.ProjectId, env.OtherProject })
        {
            Assert.Empty((await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{project}/tickets")).EnumerateArray());
            Assert.Empty((await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{project}/agents")).EnumerateArray());
        }

        await using var c = await env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>().OpenReadAsync();
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT (SELECT COUNT(*) FROM tickets) + (SELECT COUNT(*) FROM ticket_workflow) + (SELECT COUNT(*) FROM step_runs)"));
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM agent_sessions WHERE ticket_id IS NOT NULL OR step_group IS NOT NULL OR workflow_step IS NOT NULL"));
    }

    private sealed class Listener(HubConnection hub) : IAsyncDisposable
    {
        public List<(string Session, string Type)> Seen { get; } = [];

        public List<string> Types(string sessionId)
        {
            lock (Seen)
            {
                return [.. Seen.Where(e => e.Session == sessionId).Select(e => e.Type)];
            }
        }

        public ValueTask DisposeAsync() => hub.DisposeAsync();
    }

    private static async Task<Listener> ListenAsync(Ctx ctx, string? projectId)
    {
        var hub = new HubConnectionBuilder()
            .WithUrl(ctx.F.Origin + "/hubs/app", o =>
            {
                o.Headers["Cookie"] = ctx.Cookie;
                o.Headers["Origin"] = ctx.F.Origin;
            })
            .Build();
        var listener = new Listener(hub);
        hub.On<JsonElement[]>("events", batch =>
        {
            lock (listener.Seen)
            {
                listener.Seen.AddRange(batch.Where(e => e.GetProperty("type").GetString() == "SessionEvent")
                    .Select(e => (e.GetProperty("sessionId").GetString()!, e.GetProperty("payload").GetProperty("type").GetString()!)));
            }
        });
        await hub.StartAsync();
        if (projectId is not null)
        {
            await hub.InvokeAsync("SubscribeProject", projectId);
        }

        return listener;
    }
}
