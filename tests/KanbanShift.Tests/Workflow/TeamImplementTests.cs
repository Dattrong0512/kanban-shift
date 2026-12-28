using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using KanbanShift.Modules.Workflow.Team;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

/// <summary>D38: Implement with a team, with real Git and the fake CLIs. Testing passes when the files of the parts exist.</summary>
public sealed class TeamImplementTests
{
    private static string Read(string workspace, string file) => File.ReadAllText(Path.Combine(workspace, file));

    private static string Workspace(JsonElement workflow) => workflow.GetProperty("workspacePath").GetString()!;

    private static async Task<SessionsTests.Env> SetupAsync(SessionOptions? options = null) =>
        await SessionsTests.SetupAsync(options ?? TeamScript.NoLimits(), description: WithAc);

    private static async Task<string> LeadBriefAsync(SessionsTests.Env env) => (await QueryAsync<string>(env,
        "SELECT brief FROM step_runs WHERE ticket_id = @ticketId AND step = 'implement' ORDER BY rowid DESC LIMIT 1")).Single();

    private static async Task<List<T>> QueryAsync<T>(SessionsTests.Env env, string sql)
    {
        await using var c = await env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>().OpenReadAsync();
        return [.. await c.QueryAsync<T>(sql, new { ticketId = env.Tickets[0] })];
    }

    private static int[] TurnCounts(SessionsTests.Env env, params string[] names) => [.. names.Select(n => TeamScript.Turns(env, n).Count)];

    private static IEnumerable<string> Attempts(IReadOnlyList<JsonElement> agents, string label) =>
        agents.Where(a => a.GetProperty("label").GetString() == label && a.GetProperty("role").GetString() == "worker")
            .Select(a => $"{a.GetProperty("attempt").GetInt32()} {a.GetProperty("status").GetString()}");

    private static Task<JsonElement> RetryAsync(SessionsTests.Env env) =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/retry");

    private static Task<JsonElement> CancelAsync(SessionsTests.Env env) =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/cancel");

    [Fact]
    public async Task Three_workers_run_at_the_same_time_and_the_lead_goes_on_in_its_conversation()
    {
        await using var env = await SetupAsync();
        await TeamScript.VerifyAsync(env, "one/a.txt", "two/b.txt", "three/c.txt");
        Script(env.Claude,
        [
            .. TeamScript.BeforeImplement,
            TeamScript.Split(TeamScript.Part(1, "one/"), TeamScript.Part(2, "two/"), TeamScript.Part(3, "three/")),
            TeamScript.Worker(1, "one/a.txt", "from worker 1", waitFor: "go"),
            TeamScript.Worker(3, "three/c.txt", "from worker 3", waitFor: "go"),
            TeamScript.Finish(),
            TeamScript.CodeReview(TeamScript.Approved),
        ]);
        Script(env.Codex, TeamScript.Worker(2, "two/b.txt", "from worker 2", waitFor: "go"));

        await TeamScript.StartAsync(env, TeamScript.Team(TeamScript.Manual("claudeCode", "codex", "claudeCode")), "explain");
        var workspace = Workspace(await WaitAsync(env, "explain/idle"));
        var git = await TeamScript.GitStateAsync(workspace);
        await MoveToPlanAfterExplainAsync(env);

        // No worker may go on before all three are in their turn, and the team keeps everybody else out of the ticket's folder meanwhile.
        var working = await TeamScript.WaitForPhaseAsync(env, "workers", running: 3);
        await TeamScript.WaitForTurnsAsync(env, "worker-1", "worker-2", "worker-3");
        var run = working.GetProperty("teamRun");
        Assert.Equal(3, run.GetProperty("maxWorkers").GetInt32());
        Assert.Equal(["Part 1", "Part 2", "Part 3"], run.GetProperty("agents").EnumerateArray()
            .Where(a => a.GetProperty("role").GetString() == "worker").Select(a => a.GetProperty("title").GetString()).Order());
        var holder = await env.Ctx.F.App.Services.GetRequiredService<IWorkspaceLeases>().HolderAsync(workspace);
        Assert.Equal(WorkspaceLeaseHolders.ForTeam(run.GetProperty("stepRunId").GetString()!), holder?.HolderId);
        env.Claude.Release("go");
        env.Codex.Release("go");

        var done = await WaitAsync(env, "done/idle");
        Assert.Equal(("from worker 1", "from worker 2", "from worker 3"),
            (Read(workspace, "one/a.txt"), Read(workspace, "two/b.txt"), Read(workspace, "three/c.txt")));
        Assert.Equal(git, await TeamScript.GitStateAsync(workspace));
        Assert.Equal(["codeReview", "testing", "implement", "plan", "explain"], (await StepRunsAsync(env)).Select(s => s.GetProperty("step").GetString()));

        var agents = await TeamScript.AgentsAsync(env);
        Assert.Equal([("split", 0), ("worker", 1), ("worker", 2), ("worker", 3)],
            agents.Select(a => (a.GetProperty("role").GetString()!, a.GetProperty("position").GetInt32())).Order());
        Assert.All(agents, a => Assert.Equal(("succeeded", 1), (a.GetProperty("status").GetString(), a.GetProperty("attempt").GetInt32())));
        var folders = new[] { "worker-1", "worker-2", "worker-3", "finish" }.Select(name => Assert.Single(TeamScript.Turns(env, name))).ToList();
        Assert.Equal(4, folders.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(Path.GetFullPath(workspace), Path.GetFullPath(folders[3]), ignoreCase: true);

        // One conversation of the Lead from Explain to its last turn; each worker has its own.
        var conversations = await QueryAsync<(string? Role, string? Label, string Conversation)>(env,
            "SELECT agent_role, agent_label, cli_session_id FROM agent_sessions WHERE ticket_id = @ticketId AND workflow_step <> 'codeReview' ORDER BY rowid");
        Assert.Single(conversations.Where(s => s.Role != "worker").Select(s => s.Conversation).Distinct());
        Assert.Equal(4, conversations.Select(s => s.Conversation).Distinct().Count());
        Assert.Equal("done/idle", State(done));
        await TeamScript.AssertNothingLeftAsync(env);
    }

    [Fact]
    public async Task The_lead_chooses_the_workers_and_a_dependent_task_starts_from_the_work_before_it()
    {
        await using var env = await SetupAsync();
        await TeamScript.VerifyAsync(env, "one/a.txt", "two/b.txt");
        Script(env.Claude,
            TeamScript.Split(TeamScript.ChosenPart(1, "codex", ["one/"]), TeamScript.ChosenPart(2, "claudeCode", ["two/", "one/a.txt"], 1)),
            TeamScript.Worker(2, new Dictionary<string, string> { ["two/b.txt"] = "from worker 2", ["one/a.txt"] = "changed by worker 2" }, waitFor: "look"),
            TeamScript.Finish(),
            TeamScript.CodeReview(TeamScript.Approved));
        Script(env.Codex, TeamScript.Worker(1, "one/a.txt", "from worker 1", waitFor: "first"));

        await TeamScript.StartAsync(env, TeamScript.Team(TeamScript.Auto(4)));
        await TeamScript.WaitForTurnsAsync(env, "worker-1");
        Assert.Empty(TeamScript.Turns(env, "worker-2"));
        env.Codex.Release("first");
        await TeamScript.WaitForTurnsAsync(env, "worker-2");
        Assert.Equal("from worker 1", Read(TeamScript.Turns(env, "worker-2")[0], "one/a.txt"));
        env.Claude.Release("look");

        var workspace = Workspace(await WaitAsync(env, "done/idle"));
        Assert.Equal(("changed by worker 2", "from worker 2"), (Read(workspace, "one/a.txt"), Read(workspace, "two/b.txt")));
        await TeamScript.AssertNothingLeftAsync(env);
    }

    /// <summary>Gemini has no provider status of its own, so the Lead's list once left it out.</summary>
    [Fact]
    public async Task The_lead_can_give_a_task_to_antigravity()
    {
        await using var env = await SetupAsync();
        using var gemini = FakeAgent.Create(ProviderKind.GeminiCli);
        await env.Ctx.JsonAsync(HttpMethod.Put, "/api/providers/additional/geminiCli/path", new
        {
            path = gemini.AsAntigravity(),
        });
        await env.Ctx.JsonAsync(HttpMethod.Put, $"/api/tickets/{env.Tickets[0]}/approval-mode", new
        {
            approvalMode = "fullAccess",
            confirmFullAccess = true,
        });
        var choices = env.Ctx.F.App.Services.GetRequiredService<AgentChoices>();
        var offer = Assert.Single(await choices.OffersAsync(write: true), o => o.Provider == ProviderKind.GeminiCli);
        Assert.Contains("Antigravity", offer.Name, StringComparison.Ordinal);
        Assert.NotEmpty(offer.Models);
        Assert.DoesNotContain(offer.Models, m => m.Older);
        Assert.Contains("does not offer the model gemini-0", await choices.ProblemAsync(new AgentChoiceDto(ProviderKind.GeminiCli, null, "gemini-0", null), write: true),
            StringComparison.Ordinal);

        await TeamScript.VerifyAsync(env, "one/a.txt", "two/b.txt");
        Script(env.Claude,
            TeamScript.Split(TeamScript.ChosenPart(1, "geminiCli", ["one/"]), TeamScript.ChosenPart(2, "codex", ["two/"])),
            TeamScript.Finish(),
            TeamScript.CodeReview(TeamScript.Approved));
        Script(gemini, TeamScript.Worker(1, "one/a.txt", "from antigravity"));
        Script(env.Codex, TeamScript.Worker(2, "two/b.txt", "from codex"));

        await TeamScript.StartAsync(env, TeamScript.Team(TeamScript.Auto(2)));
        var workspace = Workspace(await WaitAsync(env, "done/idle"));
        Assert.Equal(("from antigravity", "from codex"), (Read(workspace, "one/a.txt"), Read(workspace, "two/b.txt")));
        Assert.Single(gemini.Scripted("worker-1"));
        await TeamScript.AssertNothingLeftAsync(env);
    }

    [Fact]
    public async Task A_worker_asks_the_lead_and_goes_on_in_its_folder_with_the_answer()
    {
        await using var env = await SetupAsync();
        await TeamScript.VerifyAsync(env, "one/a.txt");
        Script(env.Claude,
            TeamScript.Split(TeamScript.Part(1, "one/")),
            TeamScript.Asks(1, "Which name does the field have?"),
            TeamScript.Clarify("Field name", "Use userEmail", assumption: true),
            TeamScript.Worker(1, "one/a.txt", "userEmail"),
            TeamScript.Finish(),
            TeamScript.CodeReview(TeamScript.Approved));

        await TeamScript.StartAsync(env, TeamScript.Team(TeamScript.Manual("claudeCode")));
        await WaitAsync(env, "done/idle");
        Assert.Equal([1, 1, 1], TurnCounts(env, "asks-1", "clarify", "worker-1"));
        Assert.Equal(TeamScript.Turns(env, "asks-1")[0], TeamScript.Turns(env, "worker-1")[0]);
        var agents = await TeamScript.AgentsAsync(env);
        Assert.Equal(["split", "worker", "clarify", "worker"], agents.Select(a => a.GetProperty("role").GetString()));
        Assert.All(agents, a => Assert.Equal("succeeded", a.GetProperty("status").GetString()));
        Assert.Single(await QueryAsync<string>(env, "SELECT DISTINCT cli_session_id FROM agent_sessions WHERE ticket_id = @ticketId AND agent_role = 'worker'"));

        // The decision is a shared fact now: every later agent of the ticket reads it.
        var shared = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/workflow/context");
        Assert.Contains("Use userEmail", shared.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("Use userEmail", await LeadBriefAsync(env), StringComparison.Ordinal);
        await TeamScript.AssertNothingLeftAsync(env);
    }

    [Fact]
    public async Task Two_workers_change_the_same_line_and_the_lead_resolves_the_conflict()
    {
        await using var env = await SetupAsync();
        await TeamScript.VerifyAsync(env, "two/b.txt");
        Script(env.Claude,
            TeamScript.Split(TeamScript.Part(1, "src/"), TeamScript.Part(2, "two/")),
            TeamScript.Worker(1, "src/app.txt", "one\nfrom worker 1\nthree\n"),
            TeamScript.Worker(2, new Dictionary<string, string> { ["src/app.txt"] = "one\nfrom worker 2\nthree\n", ["two/b.txt"] = "from worker 2" }),
            // The first answer leaves the markers, so it goes back once. No worker runs again.
            TeamScript.Finish(times: 1, waitFor: "resolve"),
            TeamScript.Finish(new Dictionary<string, string> { ["src/app.txt"] = "one\nfrom both workers\nthree\n" }),
            TeamScript.CodeReview(TeamScript.Approved));

        await TeamScript.StartAsync(env, TeamScript.Team(TeamScript.Manual("claudeCode", "claudeCode")));
        var finishing = await TeamScript.WaitForPhaseAsync(env, "finish");
        await TeamScript.WaitForTurnsAsync(env, "finish");
        var workspace = Workspace(finishing);
        Assert.Equal(["src/app.txt"], finishing.GetProperty("teamRun").GetProperty("conflicts").EnumerateArray().Select(c => c.GetString()));
        var conflicted = Read(workspace, "src/app.txt");
        Assert.All(["<<<<<<<", "from worker 1", "from worker 2", ">>>>>>>"], part => Assert.Contains(part, conflicted, StringComparison.Ordinal));
        Assert.Equal("from worker 2", Read(workspace, "two/b.txt"));
        var brief = await LeadBriefAsync(env);
        Assert.Contains("These files conflicted", brief, StringComparison.Ordinal);
        Assert.Contains("changed outside the paths of a task", brief, StringComparison.Ordinal);

        env.Claude.Release("resolve");
        await WaitAsync(env, "done/idle");
        Assert.Equal("one\nfrom both workers\nthree\n", Read(workspace, "src/app.txt"));
        Assert.Equal([1, 1, 1, 2], TurnCounts(env, "split", "worker-1", "worker-2", "finish"));
        await TeamScript.AssertNothingLeftAsync(env);
    }

    [Fact]
    public async Task A_worker_that_fails_twice_leaves_its_task_to_the_lead_and_the_other_result_stays()
    {
        await using var env = await SetupAsync();
        await TeamScript.VerifyAsync(env, "one/a.txt", "two/b.txt");
        Script(env.Claude,
            TeamScript.Split(TeamScript.Part(1, "one/"), TeamScript.Part(2, "two/"), TeamScript.Part(3, ["three/"], 2)),
            TeamScript.Worker(1, "one/a.txt", "from worker 1"),
            TeamScript.Worker(2, "two/partial.txt", "half", times: 2, fail: "error"),
            TeamScript.Finish(new Dictionary<string, string> { ["two/b.txt"] = "from the lead" }),
            TeamScript.CodeReview(TeamScript.Approved));

        await TeamScript.StartAsync(env, TeamScript.Team(TeamScript.Manual("claudeCode", "claudeCode", "claudeCode")));
        var workspace = Workspace(await WaitAsync(env, "done/idle"));
        Assert.Equal(("from worker 1", "from the lead"), (Read(workspace, "one/a.txt"), Read(workspace, "two/b.txt")));
        Assert.False(File.Exists(Path.Combine(workspace, "two", "partial.txt")), "The files of a failed worker reached the ticket.");

        var agents = await TeamScript.AgentsAsync(env);
        Assert.Equal(["1 succeeded"], Attempts(agents, "Worker 1"));
        Assert.Equal(["1 failed", "2 failed"], Attempts(agents, "Worker 2"));
        Assert.Empty(Attempts(agents, "Worker 3"));
        var brief = await LeadBriefAsync(env);
        Assert.Contains("Part 1 (Worker 1): done", brief, StringComparison.Ordinal);
        Assert.Contains("Part 2 (Worker 2): OPEN.", brief, StringComparison.Ordinal);
        Assert.Contains("Part 3 (Worker 3): OPEN. It needs \"Part 2\", which is not done.", brief, StringComparison.Ordinal);
        await TeamScript.AssertNothingLeftAsync(env);
    }

    /// <summary>D38: a worker whose folder Git could not make failed like any other. It gets its second try, and the user sees why the first one ended.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_worker_without_a_folder_gets_one_more_try(int failures)
    {
        await using var env = await SetupAsync();
        await TeamScript.VerifyAsync(env, "one/a.txt", "two/b.txt");
        Script(env.Claude,
            TeamScript.Split(TeamScript.Part(1, "one/"), TeamScript.Part(2, "two/")),
            TeamScript.Worker(1, "one/a.txt", "from worker 1"),
            TeamScript.Worker(2, "two/b.txt", "from worker 2"),
            TeamScript.Finish(failures == 1 ? null : new Dictionary<string, string> { ["one/a.txt"] = "from the lead" }),
            TeamScript.CodeReview(TeamScript.Approved));

        // Git ends "worktree add" with the exit code of this hook. It only refuses the folder of the first worker.
        var hook = Path.Combine(env.Repo.Path, ".git", "hooks", "post-checkout");
        Directory.CreateDirectory(Path.GetDirectoryName(hook)!);
        await File.WriteAllTextAsync(hook,
            "#!/bin/sh\ncase \"$PWD\" in *-w1*) ;; *) exit 0 ;; esac\n"
            + $"count=\"$(git rev-parse --git-common-dir)/ks-test-refused\"\n"
            + $"if [ \"$(cat \"$count\" 2>/dev/null | wc -l)\" -lt {failures} ]; then echo x >> \"$count\"; echo 'folder refused' >&2; exit 1; fi\n",
            TestContext.Current.CancellationToken);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        await TeamScript.StartAsync(env, TeamScript.Team(TeamScript.Manual("claudeCode", "claudeCode")));
        var workspace = Workspace(await WaitAsync(env, "done/idle"));
        Assert.Equal((failures == 1 ? "from worker 1" : "from the lead", "from worker 2"), (Read(workspace, "one/a.txt"), Read(workspace, "two/b.txt")));

        var agents = await TeamScript.AgentsAsync(env);
        Assert.Equal(failures == 1 ? ["1 failed", "2 succeeded"] : ["1 failed", "2 failed"], Attempts(agents, "Worker 1"));
        Assert.Equal(["1 succeeded"], Attempts(agents, "Worker 2"));
        Assert.All(agents.Where(a => a.GetProperty("status").GetString() == "failed"),
            a => Assert.False(string.IsNullOrWhiteSpace(a.GetProperty("detail").GetString())));
        Assert.Contains($"Part 1 (Worker 1): {(failures == 1 ? "done" : "OPEN.")}", await LeadBriefAsync(env), StringComparison.Ordinal);
        await TeamScript.AssertNothingLeftAsync(env);
    }

    [Fact]
    public async Task A_usage_limit_of_a_worker_is_not_tried_again_and_no_other_model_takes_over()
    {
        await using var env = await SetupAsync();
        await TeamScript.VerifyAsync(env, "one/a.txt");
        Script(env.Claude,
            TeamScript.Split(TeamScript.Part(1, "one/"), TeamScript.Part(2, "two/")),
            TeamScript.Worker(1, "one/a.txt", "from worker 1"),
            TeamScript.Finish(),
            TeamScript.CodeReview(TeamScript.Approved));
        Script(env.Codex, TeamScript.Worker(2, "two/b.txt", "never", fail: "rateLimited"));

        await TeamScript.StartAsync(env, TeamScript.Team(TeamScript.Manual("claudeCode", "codex")));
        await WaitAsync(env, "done/idle");
        Assert.Equal(["1 failed"], Attempts(await TeamScript.AgentsAsync(env), "Worker 2"));
        Assert.Contains("OPEN. The provider's usage limit was reached.", await LeadBriefAsync(env), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_small_ticket_is_done_by_the_lead_alone()
    {
        await using var env = await SetupAsync();
        await TeamScript.VerifyAsync(env, "login.txt");
        Script(env.Claude,
            TeamScript.Split(),
            TeamScript.Finish(new Dictionary<string, string> { ["login.txt"] = "form" }),
            TeamScript.CodeReview(TeamScript.Approved));

        await TeamScript.StartAsync(env, TeamScript.Team(TeamScript.Auto()));
        await WaitAsync(env, "done/idle");
        Assert.Equal(["split"], (await TeamScript.AgentsAsync(env)).Select(a => a.GetProperty("role").GetString()));
        await TeamScript.AssertNothingLeftAsync(env);
    }

    [Fact]
    public async Task A_division_that_breaks_a_rule_twice_leaves_the_work_to_the_lead_and_says_why()
    {
        await using var env = await SetupAsync();
        await TeamScript.VerifyAsync(env, "login.txt");
        Script(env.Claude,
            TeamScript.Split(TeamScript.Part(1, "src/"), TeamScript.Part(2, "src/api/")),
            TeamScript.Finish(new Dictionary<string, string> { ["login.txt"] = "form" }, waitFor: "go"),
            TeamScript.CodeReview(TeamScript.Approved));

        await TeamScript.StartAsync(env, TeamScript.Team(TeamScript.Manual("claudeCode", "claudeCode")));
        var w = await TeamScript.WaitForPhaseAsync(env, "finish");
        Assert.Contains("T1 and T2 both change src/", w.GetProperty("teamRun").GetProperty("note").GetString(), StringComparison.Ordinal);
        env.Claude.Release("go");
        await WaitAsync(env, "done/idle");
        Assert.Equal([2, 1], TurnCounts(env, "split", "finish"));
        Assert.Equal(["failed", "failed"], (await TeamScript.AgentsAsync(env)).Select(a => a.GetProperty("status").GetString()));
    }

    [Fact]
    public async Task A_limit_of_one_agent_runs_the_workers_one_after_the_other()
    {
        await using var env = await SetupAsync(new SessionOptions { MaxConcurrent = 1, MaxPerSubscriptionProvider = 1 });
        await TeamScript.VerifyAsync(env, "one/a.txt", "two/b.txt");
        Script(env.Claude,
            TeamScript.Split(TeamScript.Part(1, "one/"), TeamScript.Part(2, "two/")),
            TeamScript.Worker(1, "one/a.txt", "from worker 1"),
            TeamScript.Worker(2, "two/b.txt", "from worker 2"),
            TeamScript.Finish(),
            TeamScript.CodeReview(TeamScript.Approved));

        await TeamScript.StartAsync(env, TeamScript.Team(TeamScript.Manual("claudeCode", "claudeCode")));
        await WaitAsync(env, "done/idle");
        Assert.Equal([1, 1, 1, 1], TurnCounts(env, "split", "worker-1", "worker-2", "finish"));
        await TeamScript.AssertNothingLeftAsync(env);
    }

    [Fact]
    public async Task Retry_after_a_restart_runs_only_the_missing_worker()
    {
        await using var env = await SetupAsync();
        await TeamScript.VerifyAsync(env, "one/a.txt", "two/b.txt");
        Script(env.Claude,
            TeamScript.Split(TeamScript.Part(1, "one/"), TeamScript.Part(2, "two/")),
            TeamScript.Worker(1, "one/a.txt", "from worker 1"),
            TeamScript.Worker(2, "two/b.txt", "too late", times: 1, waitFor: "never"),
            TeamScript.Worker(2, "two/b.txt", "from worker 2"),
            TeamScript.Finish(),
            TeamScript.CodeReview(TeamScript.Approved));

        await TeamScript.StartAsync(env, TeamScript.Team(TeamScript.Manual("claudeCode", "claudeCode")));
        await TeamScript.WaitForAgentsAsync(env, ("Worker 1", "succeeded"), ("Worker 2", "running"));
        await TeamScript.WaitForTurnsAsync(env, "worker-2");

        var again = await env.RestartAsync();
        await WaitAsync(again, "implement/interrupted");
        await TeamScript.WaitForAgentsAsync(again, ("Worker 1", "succeeded"), ("Worker 2", "interrupted"));

        await RetryAsync(again);
        var workspace = Workspace(await WaitAsync(again, "done/idle"));
        Assert.Equal(("from worker 1", "from worker 2"), (Read(workspace, "one/a.txt"), Read(workspace, "two/b.txt")));
        Assert.Equal([1, 1, 2, 1], TurnCounts(again, "split", "worker-1", "worker-2", "finish"));
        await TeamScript.AssertNothingLeftAsync(again);
    }

    [Fact]
    public async Task Retry_after_a_stop_in_the_last_turn_merges_nothing_again()
    {
        await using var env = await SetupAsync();
        await TeamScript.VerifyAsync(env, "one/a.txt");
        Script(env.Claude,
            TeamScript.Split(TeamScript.Part(1, "one/")),
            TeamScript.Worker(1, "one/a.txt", "from worker 1"),
            TeamScript.Finish(times: 1, waitFor: "never"),
            TeamScript.Finish(),
            TeamScript.CodeReview(TeamScript.Approved));

        await TeamScript.StartAsync(env, TeamScript.Team(TeamScript.Manual("claudeCode")));
        await TeamScript.WaitForTurnsAsync(env, "finish");
        await CancelAsync(env);
        var workspace = Workspace(await WaitAsync(env, "implement/interrupted"));

        // The user goes on with the merged file. Merging again would conflict with it.
        await File.WriteAllTextAsync(Path.Combine(workspace, "one", "a.txt"), "from the user");
        await RetryAsync(env);
        await WaitAsync(env, "done/idle");
        Assert.Equal("from the user", Read(workspace, "one/a.txt"));
        Assert.Equal([1, 1, 2], TurnCounts(env, "split", "worker-1", "finish"));
        Assert.Contains("Part 1 (Worker 1): done", await LeadBriefAsync(env), StringComparison.Ordinal);
        await TeamScript.AssertNothingLeftAsync(env);
    }

    [Fact]
    public async Task Cancel_leaves_no_process_worktree_ref_or_lease_and_a_retry_at_once_starts_over()
    {
        // Two places for three workers: the third one waits in the queue when the user stops the step.
        await using var env = await SetupAsync(new SessionOptions { MaxConcurrent = 2, MaxPerSubscriptionProvider = 5 });
        await TeamScript.VerifyAsync(env, "one/a.txt");
        Script(env.Claude,
            TeamScript.Split(TeamScript.Part(1, "one/"), TeamScript.Part(2, "two/"), TeamScript.Part(3, "three/")),
            TeamScript.Worker(1, "one/a.txt", "from worker 1", waitFor: "retry-workers"),
            TeamScript.Worker(2, "two/b.txt", "from worker 2", waitFor: "retry-workers"),
            TeamScript.Worker(3, "three/c.txt", "from worker 3", waitFor: "retry-workers"),
            TeamScript.Finish(),
            TeamScript.CodeReview(TeamScript.Approved));

        await TeamScript.StartAsync(env, TeamScript.Team(TeamScript.Manual("claudeCode", "claudeCode", "claudeCode")));
        var workspace = Workspace(await TeamScript.WaitForPhaseAsync(env, "workers", running: 3));
        await TeamScript.WaitForWorkerSessionsAsync(env, ["queued", "running", "running"]);
        await CancelAsync(env);
        Assert.Equal("implement/interrupted", State(await GetAsync(env)));
        await TeamScript.AssertNothingLeftAsync(env);
        Assert.Empty(await QueryAsync<string>(env,
            "SELECT status FROM agent_sessions WHERE ticket_id = @ticketId AND status IN ('queued', 'starting', 'running', 'awaitingApproval', 'idle')"));
        Assert.Equal(["cancelled", "cancelled", "cancelled"],
            (await TeamScript.AgentsAsync(env)).Where(a => a.GetProperty("role").GetString() == "worker").Select(a => a.GetProperty("status").GetString()));
        Assert.Equal("", (await GitTestRepo.RunAsync(workspace, "status", "--porcelain")).Trim());

        // A cancelled run gave its results up. Stop and retry at once: the clean-up of the old run must not touch the new one.
        await RetryAsync(env);
        await TeamScript.WaitForPhaseAsync(env, "split");
        await CancelAsync(env);
        env.Claude.Release("retry-workers");
        await RetryAsync(env);
        await WaitAsync(env, "done/idle");
        Assert.Equal(("from worker 1", "from worker 2", "from worker 3"),
            (Read(workspace, "one/a.txt"), Read(workspace, "two/b.txt"), Read(workspace, "three/c.txt")));
        await TeamScript.AssertNothingLeftAsync(env);
    }

    [Fact]
    public async Task A_finished_worker_cannot_be_started_again_with_a_message()
    {
        await using var env = await SetupAsync();
        Script(env.Claude,
            TeamScript.Split(TeamScript.Part(1, "one/"), TeamScript.Part(2, "two/")),
            TeamScript.Worker(1, "one/a.txt", "from worker 1"),
            TeamScript.Worker(2, "two/b.txt", "from worker 2", waitFor: "go"),
            TeamScript.Finish(),
            TeamScript.CodeReview(TeamScript.Approved));

        await TeamScript.StartAsync(env, TeamScript.Team(TeamScript.Manual("claudeCode", "claudeCode")));
        await TeamScript.WaitForAgentsAsync(env, ("Worker 1", "succeeded"), ("Worker 2", "running"));
        var first = (await TeamScript.AgentsAsync(env)).Single(a => a.GetProperty("label").GetString() == "Worker 1").GetProperty("sessionId").GetString()!;
        await Assert.ThrowsAsync<SessionException>(() => env.Ctx.F.App.Services.GetRequiredService<ISessions>().SendAsync(first, "Do more.", MessageDelivery.Queue));
        Assert.Single(TeamScript.Turns(env, "worker-1"));
        env.Claude.Release("go");
        await WaitAsync(env, "testing/blocked");
    }

    [Fact]
    public async Task A_ticket_without_a_team_runs_as_before()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        await TeamScript.VerifyAsync(env, "login.txt");
        Script(env.Claude,
        [
            .. TeamScript.BeforeImplement,
            TeamScript.Finish(new Dictionary<string, string> { ["login.txt"] = "form" }),
            TeamScript.CodeReview(TeamScript.Approved),
        ]);

        await WorkflowTests.StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);
        var done = await WaitAsync(env, "done/idle");
        Assert.Equal(JsonValueKind.Null, done.GetProperty("teamRun").ValueKind);
        Assert.Empty(await TeamScript.AgentsAsync(env));
        Assert.Equal(["explain", "plan", "implement", "testing", "codeReview"], await QueryAsync<string>(env,
            "SELECT step FROM step_runs WHERE ticket_id = @ticketId AND phase IS NULL AND snapshot_commit IS NULL AND team_state_json IS NULL ORDER BY rowid"));
        Assert.Equal([null, null, null, null], await QueryAsync<string?>(env, "SELECT step_group FROM agent_sessions WHERE ticket_id = @ticketId ORDER BY rowid"));
    }
}
