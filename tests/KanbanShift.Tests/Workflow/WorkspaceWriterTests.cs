using System.Net;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Workflow;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

/// <summary>D43: one writer per workspace. The user decides who, and nothing is cut off.</summary>
public sealed class WorkspaceWriterTests
{
    private const string File1 = "app-notes.txt";

    private static object SlowImplement(bool background = false) => new
    {
        match = "Current step: Implement.",
        times = 1,
        structured = new { summary = "Done.", filesChanged = new[] { File1 } },
        slowEdit = new { path = File1, first = "one\n", second = "two\n", between = "between", background = background ? "background" : null, end = "end" },
    };

    private static readonly object Implement = new
    {
        match = "Current step: Implement.",
        structured = new { summary = "Done.", filesChanged = new[] { File1 } },
    };

    private static object Chat(string? waitFor = null, string content = "chat\n") => new
    {
        match = "Rename it",
        text = "Renamed.",
        waitFor,
        writeFiles = new Dictionary<string, string> { [File1] = content },
    };

    private static async Task<string> StartImplementAsync(SessionsTests.Env env)
    {
        var started = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/start", new
        {
            workspaceMode = "worktree",
            reuseExisting = false,
            codeProvider = "claudeCode",
            targetColumn = "implement",
            skip = true,
        });
        return Path.Combine(started.GetProperty("workspacePath").GetString()!, File1);
    }

    private static Task<JsonElement> WriterAsync(SessionsTests.Env env) => env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/writer");

    private static Task<JsonElement> PostAsync(SessionsTests.Env env, string action, object? body = null, HttpStatusCode expected = HttpStatusCode.OK) =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/writer/{action}", body ?? new { }, expected);

    private static async Task<string> AskAsync(SessionsTests.Env env, string text = "Rename it")
    {
        Assert.Equal("needsDecision", (await PostAsync(env, "request", new { text })).GetProperty("outcome").GetString());
        return (await WriterAsync(env)).GetProperty("request").GetProperty("id").GetString()!;
    }

    private static async Task<T> UntilAsync<T>(Func<Task<T>> read, Func<T, bool> done, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (true)
        {
            var value = await read();
            if (done(value))
            {
                return value;
            }

            Assert.True(DateTime.UtcNow < deadline, $"Never happened: {what}. Last: {value}");
            await Task.Delay(50);
        }
    }

    private static Task<JsonElement> WriterAsync(SessionsTests.Env env, string phase) =>
        UntilAsync(() => WriterAsync(env), w => w.GetProperty("phase").GetString() == phase, phase);

    private static Task<string> FileAsync(string path, string content) =>
        UntilAsync(async () => File.Exists(path) ? (await ReadAsync(path)).ReplaceLineEndings("\n") : "", text => text == content, $"{Path.GetFileName(path)} = {content}");

    private static async Task<string> ReadAsync(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    private static async Task<List<JsonElement>> SessionsAsync(SessionsTests.Env env) =>
        [.. (await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/sessions")).EnumerateArray()];

    private static bool IsChat(JsonElement s) => s.GetProperty("workflowStep").ValueKind == JsonValueKind.Null;

    [Fact]
    public async Task Take_over_waits_for_the_tool_and_the_background_command_then_saves_a_checkpoint()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude, SlowImplement(background: true), Implement, Chat("chat"));
        var file = await StartImplementAsync(env);
        await FileAsync(file, "one\n");

        var request = await AskAsync(env);
        Assert.Equal("workflow", (await WriterAsync(env)).GetProperty("holder").GetString());
        await PostAsync(env, "decide", new { requestId = request, choice = "takeOver" });
        await UntilAsync(() => WriterAsync(env), w => w.GetProperty("waitingFor").GetString() == "Edit", "waiting for the edit");
        await Task.Delay(500);
        Assert.Equal("implement/running", State(await GetAsync(env)));
        Assert.Equal("one\n", await ReadAsync(file));

        env.Claude.Release("between");
        await UntilAsync(() => WriterAsync(env), w => w.GetProperty("waitingFor").GetString() == "a command in the background", "waiting for the command");
        Assert.Equal("one\ntwo\n", await ReadAsync(file));
        Assert.Equal("implement/running", State(await GetAsync(env)));

        env.Claude.Release("background");
        // The chat starts a moment before the handover ends.
        var paused = await UntilAsync(() => WriterAsync(env), w => w.GetProperty("phase").GetString() != "pausing", "the handover ends");
        Assert.Equal(("chat", "paused", JsonValueKind.Null),
            (paused.GetProperty("holder").GetString(), paused.GetProperty("phase").GetString(), paused.GetProperty("request").ValueKind));
        var workflow = await GetAsync(env);
        Assert.Equal(("implement/interrupted", "pausedForChat"), (State(workflow), workflow.GetProperty("reason").GetString()));
        Assert.Contains("resume", workflow.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));

        var checkpoints = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/checkpoints");
        var saved = checkpoints.GetProperty("checkpoints").EnumerateArray().First();
        Assert.Equal(("takeover", 1), (saved.GetProperty("reason").GetString(), saved.GetProperty("files").GetInt32()));

        // Resume waits for the chat, and the agent learns that the code changed.
        await PostAsync(env, "resume");
        Assert.Equal("waitingForChat", (await WriterAsync(env)).GetProperty("phase").GetString());
        await Task.Delay(500);
        Assert.Equal("implement/interrupted", State(await GetAsync(env)));
        env.Claude.Release("chat");
        await WaitAsync(env, "testing/blocked");
        Assert.Equal("chat\n", await ReadAsync(file));
        var runs = (await StepRunsAsync(env)).Where(r => r.GetProperty("step").GetString() == "implement").ToList();
        Assert.Equal(["succeeded", "interrupted"], runs.Select(r => r.GetProperty("status").GetString()));
        Assert.Contains("changed the code in a chat", runs[0].GetProperty("note").GetString(), StringComparison.Ordinal);
        Assert.Equal("completed", (await SessionsAsync(env)).Single(IsChat).GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_cancelled_takeover_leaves_the_agent_at_work()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude, SlowImplement(), Implement, Chat());
        var file = await StartImplementAsync(env);
        await FileAsync(file, "one\n");
        var request = await AskAsync(env);
        await PostAsync(env, "decide", new { requestId = request, choice = "takeOver" });
        await PostAsync(env, "decide", new { requestId = request, choice = "takeOver" }, HttpStatusCode.Conflict);

        var after = await PostAsync(env, "cancel-takeover");
        Assert.Equal(("idle", request), (after.GetProperty("phase").GetString(), after.GetProperty("request").GetProperty("id").GetString()));
        env.Claude.Release("between");
        await FileAsync(file, "one\ntwo\n");
        env.Claude.Release("end");
        await WaitAsync(env, "testing/blocked");
        Assert.Equal("succeeded", Assert.Single(await StepRunsAsync(env)).GetProperty("status").GetString());
        Assert.DoesNotContain(await SessionsAsync(env), IsChat);
        await PostAsync(env, "decide", new { requestId = request, choice = "cancel" });
        Assert.Equal(JsonValueKind.Null, (await WriterAsync(env)).GetProperty("request").ValueKind);
    }

    private sealed class BrokenCheckpoints : ICheckpoints
    {
        public Task<CheckpointDto> SaveAsync(string ticketId, string workspacePath, CheckpointReason reason, string? label, CancellationToken ct = default) =>
            throw new IOException("The disk is full.");

        public Task<IReadOnlyList<CheckpointDto>> ListAsync(string ticketId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<CheckpointDto>>([]);

        public Task<CheckpointDto> RestoreAsync(string ticketId, string checkpointId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task DeleteForTicketAsync(string ticketId, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task Without_a_checkpoint_the_chat_gets_nothing_and_the_workflow_goes_on()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc, configure: s => s.AddSingleton<ICheckpoints>(new BrokenCheckpoints()));
        Script(env.Claude, SlowImplement(), Implement, Chat());
        var file = await StartImplementAsync(env);
        await FileAsync(file, "one\n");
        var request = await AskAsync(env);
        await PostAsync(env, "decide", new { requestId = request, choice = "takeOver" });
        await UntilAsync(() => WriterAsync(env), w => w.GetProperty("waitingFor").GetString() == "Edit", "waiting for the edit");
        env.Claude.Release("between");

        await WaitAsync(env, "testing/blocked");
        Assert.Equal(["succeeded", "interrupted"], (await StepRunsAsync(env)).Select(r => r.GetProperty("status").GetString()));
        Assert.DoesNotContain(await SessionsAsync(env), IsChat);
        Assert.Equal("The disk is full.", (await WriterAsync(env)).GetProperty("request").GetProperty("problem").GetString());
        await using var c = await env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>().OpenReadAsync();
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM workspace_leases"));
    }

    [Fact]
    public async Task A_message_for_later_is_sent_when_the_ticket_is_done_and_asks_again_when_the_workflow_stops()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude, SlowImplement(), Chat());
        var file = await StartImplementAsync(env);
        await FileAsync(file, "one\n");
        var request = await AskAsync(env);
        var queued = await PostAsync(env, "decide", new { requestId = request, choice = "afterWorkflow" });
        Assert.Equal((request, JsonValueKind.Null), (queued.GetProperty("queued")[0].GetProperty("id").GetString(), queued.GetProperty("request").ValueKind));
        env.Claude.Release("between");
        env.Claude.Release("end");
        await WaitAsync(env, "testing/blocked");
        var asked = await UntilAsync(() => WriterAsync(env), w => w.GetProperty("request").ValueKind == JsonValueKind.Object, "the question");
        Assert.Contains("stopped", asked.GetProperty("request").GetProperty("problem").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(await SessionsAsync(env), IsChat);

        await PostAsync(env, "decide", new { requestId = request, choice = "afterWorkflow" });
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/drag", new { column = "done", skip = true });
        await FileAsync(file, "chat\n");
        Assert.Empty((await WriterAsync(env)).GetProperty("queued").EnumerateArray());
        Assert.Equal("write", (await SessionsAsync(env)).Single(IsChat).GetProperty("mode").GetString());
    }

    [Fact]
    public async Task A_step_waits_for_a_chat_that_writes()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude, Implement, Chat("chat"));
        await StartImplementAsync(env);
        await WaitAsync(env, "testing/blocked");
        Assert.Equal("sent", (await PostAsync(env, "request", new { text = "Rename it" })).GetProperty("outcome").GetString());
        await UntilAsync(() => SessionsAsync(env), list => list.Any(s => IsChat(s) && s.GetProperty("status").GetString() == "running"), "the chat runs");

        async Task RunAsync() => await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/changeCode", new { text = "Do it again" });
        await RunAsync();
        var waiting = await WriterAsync(env, "waitingForChat");
        Assert.Equal("chat", waiting.GetProperty("holder").GetString());
        Assert.Equal("chat", (await GetAsync(env)).GetProperty("waiting").GetString());
        await PostAsync(env, "cancel-wait");
        Assert.Equal("implement/interrupted", State(await GetAsync(env)));

        await RunAsync();
        await WriterAsync(env, "waitingForChat");
        Assert.Equal("running", (await SessionsAsync(env)).Single(IsChat).GetProperty("status").GetString());
        env.Claude.Release("chat");
        await WaitAsync(env, "testing/blocked");
        Assert.Equal("completed", (await SessionsAsync(env)).Single(IsChat).GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_question_during_a_step_is_answered_from_a_copy_of_the_conversation()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude,
            new { match = "Current step: Implement.", times = 1, structured = new { summary = "Done.", filesChanged = Array.Empty<string>() } },
            SlowImplement(), new { match = "How is it going", text = "Half done.", waitFor = "answer" }, new { match = "Hello", text = "Hi." });
        var chats = $"/api/tickets/{env.Tickets[0]}/sessions";
        var file = await StartImplementAsync(env);
        await WaitAsync(env, "testing/blocked");
        await env.Ctx.JsonAsync(HttpMethod.Post, chats, new { provider = "claudeCode", mode = "ask", text = "Hello" });
        await UntilAsync(() => SessionsAsync(env), list => list.Any(s => s.GetProperty("status").GetString() == "idle"), "the answer");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/changeCode", new { text = "Do it again" });
        await FileAsync(file, "one\n");

        var reader = await env.Ctx.JsonAsync(HttpMethod.Post, chats, new { provider = "claudeCode", mode = "ask", text = "How is it going?", continueConversation = true });
        Assert.Equal("reader", reader.GetProperty("agentRole").GetString());
        await UntilAsync(() => SessionsAsync(env), list => list.Any(s => s.GetProperty("id").GetString() == reader.GetProperty("id").GetString()
            && s.GetProperty("status").GetString() == "running"), "the reader runs");
        Assert.Equal("implement/running", State(await GetAsync(env)));
        env.Claude.Release("between");
        env.Claude.Release("end");
        await WaitAsync(env, "testing/blocked");
        Assert.Equal("running", (await SessionsAsync(env)).Single(s => s.GetProperty("id").GetString() == reader.GetProperty("id").GetString()).GetProperty("status").GetString());

        env.Claude.Release("answer");
        await UntilAsync(() => SessionsAsync(env), list => list.Single(s => s.GetProperty("id").GetString() == reader.GetProperty("id").GetString())
            .GetProperty("status").GetString() == "idle", "the answer of the reader");
        var fork = Assert.Single(env.Claude.Log(), e => e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "--fork-session"))["args"]!.AsArray()
            .Select(a => a!.GetValue<string>()).ToList();
        Assert.NotEqual(fork[fork.IndexOf("--resume") + 1], fork[fork.IndexOf("--session-id") + 1]);
    }

    [Fact]
    public async Task A_paused_workflow_and_its_messages_survive_a_restart()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude, SlowImplement(), Implement, Chat());
        var file = await StartImplementAsync(env);
        await FileAsync(file, "one\n");
        var request = await AskAsync(env);
        env.Claude.Release("between");
        await PostAsync(env, "decide", new { requestId = request, choice = "takeOver" });
        await FileAsync(file, "chat\n");
        await UntilAsync(() => WriterAsync(env), w => w.GetProperty("holder").GetString() == "none", "the end of the chat turn");

        var again = await env.RestartAsync();
        Assert.Equal("paused", (await WriterAsync(again)).GetProperty("phase").GetString());
        await PostAsync(again, "resume");
        await WaitAsync(again, "testing/blocked");
    }

    // ================================================================ decisions

    private static WorkflowState Paused(Column column) =>
        WorkflowState.New.To(column, Substate.Interrupted, WorkflowReasons.PausedForChat);

    private static readonly DecideContext Ready = new(HasConfirmedAc: true, new RetryLimits(), HasApprovedPlan: true);

    [Theory]
    [InlineData(Column.CodeReview, true, Column.Testing, true)]
    [InlineData(Column.Testing, true, Column.Testing, true)]
    [InlineData(Column.CodeReview, false, Column.CodeReview, false)]
    [InlineData(Column.Implement, true, Column.Implement, false)]
    public void Resume_checks_again_only_what_the_chat_changed(Column paused, bool changed, Column next, bool invalidates)
    {
        var decision = WorkflowDecider.Decide(Paused(paused), new ResumeCommand(changed), Ready);

        Assert.Null(decision.Error);
        Assert.Equal((next, Substate.Running), (decision.State.Column, decision.State.Substate));
        Assert.Equal(invalidates, decision.Effects.Any(e => e is InvalidateResultsEffect));
    }

    [Fact]
    public void Changes_of_the_chat_do_not_end_the_pause()
    {
        Assert.False(WorkflowDecider.Decide(Paused(Column.CodeReview), new ManualChangesCommand(), Ready).Changed);
        Assert.Equal("not_paused", WorkflowDecider.Decide(WorkflowState.New.To(Column.Testing, Substate.Blocked), new ResumeCommand(false), Ready).Error);
    }
}
