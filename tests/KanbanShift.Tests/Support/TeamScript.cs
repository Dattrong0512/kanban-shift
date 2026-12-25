using System.Net;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Sessions;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

/// <summary>
/// D38: tickets with an agent team, played by the fake CLIs. Each CLI needs the responses of the agents it plays. A worker's brief names the tasks
/// of the other workers, so a response is matched by the role in the brief and never by a title or a path.
/// </summary>
internal static class TeamScript
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(90);

    /// <summary>Every agent of the largest team can work at the same time.</summary>
    internal static SessionOptions NoLimits() => new()
    {
        MaxConcurrent = 8,
        MaxPerSubscriptionProvider = 5,
    };

    // ------------------------------------------------------------------ the team

    internal static object Agent(string provider = "claudeCode", string? model = null, string? effort = null) => new
    {
        provider,
        model,
        effort,
    };

    /// <summary>Workers called "Worker 1", "Worker 2" and so on, one for each provider.</summary>
    internal static object[] Workers(params string[] providers) =>
        [.. providers.Select((provider, i) => new { label = "Worker " + (i + 1), agent = Agent(provider) })];

    internal static object Reviewer(string focus, string provider = "claudeCode", string? model = null) => new
    {
        focus,
        agent = Agent(provider, model),
    };

    internal static object Team(object[]? workers = null, object[]? extraReviewers = null, string? reviewFocus = null, object? planner = null,
        object? formal = null, object? evidence = null) => new
        {
            planner,
            workers = workers ?? [],
            reviewFocus,
            extraReviewers = extraReviewers ?? [],
            formal,
            evidence,
        };

    // ------------------------------------------------------------------ what the agents answer

    /// <summary>The Lead divides the plan.</summary>
    internal static object Split(params object[] tasks) => new
    {
        match = "Current step: Implement (split).",
        name = "split",
        structured = new
        {
            summary = "Separate parts.",
            tasks,
        },
    };

    /// <summary>A task of the split. Its paths are the only place the worker should change.</summary>
    internal static object Part(int worker, params string[] paths) => new
    {
        worker,
        title = "Part " + worker,
        instructions = $"Do part {worker} of the plan.",
        criterionIds = new[] { "AC-1" },
        paths,
    };

    /// <summary>A worker that writes one file. Its turns are reported as "worker-1", "worker-2" and so on (<see cref="FakeAgent.Scripted"/>).</summary>
    internal static object Worker(int worker, string file, string text, int? times = null, string? waitFor = null, string? fail = null) =>
        Worker(worker, new Dictionary<string, string> { [file] = text }, times, waitFor, fail);

    internal static object Worker(int worker, Dictionary<string, string> files, int? times = null, string? waitFor = null, string? fail = null) => new
    {
        match = $"Current step: Implement (worker {worker}).",
        name = "worker-" + worker,
        times,
        waitFor,
        fail,
        structured = new
        {
            summary = $"Part {worker} is done.",
            filesChanged = files.Keys.ToArray(),
            notes = "",
        },
        writeFiles = files,
    };

    /// <summary>The Lead completes the work. It also plays every Implement step without a team.</summary>
    internal static object Finish(Dictionary<string, string>? files = null, int? times = null, string? waitFor = null) => new
    {
        match = "Current step: Implement.",
        name = "finish",
        times,
        waitFor,
        structured = new
        {
            summary = "All parts are done.",
            filesChanged = files?.Keys.ToArray() ?? [],
            findingResponses = WorkflowTests.Responses,
        },
        writeFiles = files,
    };

    /// <summary>The review of the reviewer with this focus, or of every reviewer.</summary>
    internal static object CodeReview(object answer, string? focus = null, int? times = null, string? waitFor = null, string? fail = null) => new
    {
        match = focus is null ? "Current step: CodeReview." : "Look mainly at " + focus,
        name = focus is null ? "review" : "review " + focus,
        times,
        waitFor,
        fail,
        structured = answer,
    };

    /// <summary>A review without findings, for the ticket text <see cref="WorkflowTests.WithAc"/>.</summary>
    internal static readonly object Approved = WorkflowTests.Review("approved", ("AC-1", "met"), ("AC-2", "met"));

    /// <summary>What the steps before Implement answer.</summary>
    internal static readonly object[] BeforeImplement =
    [
        new { match = "Current step: Explain.", structured = new { summary = "Sign-in form.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
        new { match = "Current step: Plan.", structured = WorkflowTests.Plan },
        new { match = "Current step: PlanReview.", structured = Approved },
    ];

    // ------------------------------------------------------------------ the ticket

    /// <summary>The project's test command. It passes when all these files exist.</summary>
    internal static Task<JsonElement> VerifyAsync(SessionsTests.Env env, params string[] files) =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification", new
        {
            name = "check",
            command = string.Join(" & ", files.Select(f => $"(if not exist {f.Replace('/', '\\')} exit /b 1)")),
            timeoutSeconds = 30,
            required = true,
        });

    /// <summary>Starts the ticket in <paramref name="column"/>. "implement" skips Explain, Plan and Plan Review, which no team changes.</summary>
    internal static Task<JsonElement> StartAsync(SessionsTests.Env env, object? team, string column = "implement", int ticket = 0,
        HttpStatusCode expected = HttpStatusCode.OK, string codeProvider = "claudeCode") =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[ticket]}/workflow/start", new
        {
            workspaceMode = "worktree",
            reuseExisting = false,
            codeProvider,
            targetColumn = column,
            skip = true,
            team,
        }, expected);

    /// <summary>Waits until the ticket's team run is in this phase and, if given, exactly this many of its agents work.</summary>
    internal static async Task<JsonElement> WaitForPhaseAsync(SessionsTests.Env env, string phase, int? running = null, int ticket = 0)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        JsonElement w = default;
        while (DateTime.UtcNow < deadline)
        {
            w = await WorkflowTests.GetAsync(env, ticket);
            if (w.GetProperty("teamRun") is { ValueKind: JsonValueKind.Object } run && run.GetProperty("phase").GetString() == phase
                && (running is null || run.GetProperty("agents").EnumerateArray().Count(a => a.GetProperty("status").GetString() == "running") == running))
            {
                return w;
            }

            if (WorkflowTests.NeedsPlanApproval(w))
            {
                await WorkflowTests.ApprovePlanAsync(env, ticket);
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"The team never reached {phase}. Last: {w.GetRawText()}");
    }

    /// <summary>The folders of all turns that were scripted with this name, for example "worker-1", of Claude Code first and then of Codex.</summary>
    internal static IReadOnlyList<string> Turns(SessionsTests.Env env, string name) => [.. env.Claude.Scripted(name), .. env.Codex.Scripted(name)];

    /// <summary>Waits until a turn with each of these names has started. Turns with "waitFor" are then still open, so they run at the same time.</summary>
    internal static async Task WaitForTurnsAsync(SessionsTests.Env env, params string[] names)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        while (names.Where(n => Turns(env, n).Count == 0).ToList() is { Count: > 0 } missing)
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"These turns never started: {string.Join(", ", missing)}. Last: {(await WorkflowTests.GetAsync(env)).GetRawText()}");
            }

            await Task.Delay(100);
        }
    }

    /// <summary>Waits until the newest attempt of each of these agents has this status.</summary>
    internal static async Task WaitForAgentsAsync(SessionsTests.Env env, params (string Label, string Status)[] expected)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        while (true)
        {
            var agents = await AgentsAsync(env);
            if (expected.All(e => agents.LastOrDefault(a => a.GetProperty("label").GetString() == e.Label) is { ValueKind: JsonValueKind.Object } agent
                && agent.GetProperty("status").GetString() == e.Status))
            {
                return;
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"The agents never became {string.Join(", ", expected)}. Last: {string.Join(", ", agents)}");
            }

            await Task.Delay(100);
        }
    }

    /// <summary>What no team may ever change in the ticket's folder: the commit, the branch and the index.</summary>
    internal static async Task<string> GitStateAsync(string workspace) => string.Join('\n',
        await GitTestRepo.RunAsync(workspace, "rev-parse", "HEAD"),
        await GitTestRepo.RunAsync(workspace, "symbolic-ref", "HEAD"),
        await GitTestRepo.RunAsync(workspace, "ls-files", "--stage"));

    /// <summary>Every attempt of every agent of the ticket, oldest first.</summary>
    internal static async Task<IReadOnlyList<JsonElement>> AgentsAsync(SessionsTests.Env env, int ticket = 0)
    {
        await using var c = await env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>().OpenReadAsync();
        var rows = await c.QueryAsync<string>(
            """
            SELECT json_object('id', id, 'stepRunId', step_run_id, 'role', role, 'position', position, 'attempt', attempt, 'label', label,
                'status', status, 'sessionId', session_id, 'worktreePath', worktree_path, 'resultCommit', result_commit, 'detail', detail)
            FROM step_agents WHERE ticket_id = @ticketId ORDER BY rowid
            """, new { ticketId = env.Tickets[ticket] });
        return [.. rows.Select(json => JsonElement.Parse(json))];
    }

    /// <summary>
    /// Nothing of a team is left: no agent process, no lease, no hidden ref, and no worktree but the one of the ticket. Programs and folders need a
    /// moment to close, so this waits a little.
    /// </summary>
    internal static async Task AssertNothingLeftAsync(SessionsTests.Env env, int ticket = 0)
    {
        var workspace = (await WorkflowTests.GetAsync(env, ticket)).GetProperty("workspacePath").GetString()!;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        List<string> left;
        do
        {
            left = await LeftoversAsync(env, workspace);
            if (left.Count == 0)
            {
                return;
            }

            await Task.Delay(200);
        }
        while (DateTime.UtcNow < deadline);

        Assert.Fail("A team run left something behind: " + string.Join("; ", left));
    }

    private static async Task<List<string>> LeftoversAsync(SessionsTests.Env env, string workspace)
    {
        var left = new List<string>();
        await using (var c = await env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>().OpenReadAsync())
        {
            var processes = await c.QueryAsync<(long Pid, long Started, string Status)>(
                "SELECT pid, process_start_time, status FROM processes WHERE session_id IS NOT NULL");
            left.AddRange(processes.Where(p => p.Status == "running" || ProcessInfo.CreationTimeUtcTicks((int)p.Pid) == p.Started)
                .Select(p => "process " + p.Pid));
            left.AddRange((await c.QueryAsync<string>("SELECT holder_kind || ' ' || holder_id FROM workspace_leases")).Select(l => "lease of " + l));
            left.AddRange((await c.QueryAsync<string>("SELECT label FROM step_agents WHERE status = 'running'")).Select(a => "running agent " + a));
        }

        left.AddRange(Lines(await env.Repo.GitAsync("for-each-ref", "--format=%(refname)", "refs/kanbanshift")).Select(r => "ref " + r));
        left.AddRange(Lines(await env.Repo.GitAsync("worktree", "list", "--porcelain"))
            .Where(l => l.StartsWith("worktree ", StringComparison.Ordinal))
            .Select(l => Path.GetFullPath(l["worktree ".Length..]))
            .Where(p => !Same(p, env.Repo.Path) && !Same(p, workspace))
            .Select(p => "worktree " + p));
        if (Directory.Exists(env.Repo.Path + ".worktrees"))
        {
            left.AddRange(Directory.GetFileSystemEntries(env.Repo.Path + ".worktrees").Where(p => !Same(p, workspace)).Select(p => "folder " + p));
        }

        return left;
    }

    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool Same(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);
}
