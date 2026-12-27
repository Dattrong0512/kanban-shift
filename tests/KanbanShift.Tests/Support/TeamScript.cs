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

    internal static readonly object SingleAgent = new { mode = "single", selection = "auto", maxWorkers = 2, workers = Array.Empty<object>() };

    /// <summary>The Lead chooses the workers.</summary>
    internal static object Auto(int maxWorkers = 2) => new { mode = "multi", selection = "auto", maxWorkers, workers = Array.Empty<object>() };

    /// <summary>One worker for each provider.</summary>
    internal static object Manual(params string[] providers) => new { mode = "multi", selection = "manual", maxWorkers = 2, workers = providers.Select(p => Agent(p)).ToArray() };

    internal static object Team(object? implementation = null, object? codeReview = null) => new
    {
        implementation = implementation ?? SingleAgent,
        codeReview = codeReview ?? SingleAgent,
    };

    // ------------------------------------------------------------------ what the agents answer

    /// <summary>The Lead divides the plan.</summary>
    internal static object Split(params object[] tasks) => SplitOnce(null, tasks);

    internal static object SplitOnce(int? times, params object[] tasks) => new
    {
        match = "Current step: Implement (split).",
        name = "split",
        times,
        structured = new
        {
            summary = "Separate parts.",
            tasks,
        },
    };

    /// <summary>The Lead reviewer divides the scope.</summary>
    internal static object ReviewSplit(params object[] tasks) => new
    {
        match = "Current step: CodeReview (split).",
        name = "review-split",
        structured = new
        {
            summary = "Two scopes.",
            tasks,
        },
    };

    /// <summary>A task for a worker of the user's list. Its paths are the only place the worker should change.</summary>
    internal static object Part(int worker, params string[] paths) => Part(worker, paths, needs: []);

    internal static object Part(int worker, string[] paths, params int[] needs) => TaskOf(worker, paths, needs, worker, null);

    /// <summary>A task with the agent that the Lead chose ("auto").</summary>
    internal static object ChosenPart(int number, string provider, string[] paths, params int[] needs) => TaskOf(number, paths, needs, null, provider);

    private static object TaskOf(int number, string[] paths, int[] needs, int? worker, string? provider) => new
    {
        id = "T" + number,
        title = "Part " + number,
        instructions = $"Do part {number} of the plan.",
        criterionIds = new[] { "AC-" + Math.Min(number, 2) },
        paths,
        dependsOn = needs.Select(n => "T" + n).ToArray(),
        worker,
        provider,
        model = (string?)null,
        effort = (string?)null,
    };

    private static readonly object NoHandoff = new
    {
        completed = Array.Empty<string>(),
        decisions = Array.Empty<object>(),
        interfaceChanges = Array.Empty<object>(),
        constraints = Array.Empty<string>(),
        unresolved = Array.Empty<string>(),
        nextActions = Array.Empty<string>(),
        evidence = Array.Empty<object>(),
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
            status = "done",
            summary = $"Part {worker} is done.",
            filesChanged = files.Keys.ToArray(),
            notes = "",
            question = (string?)null,
            handoff = NoHandoff,
        },
        writeFiles = files,
    };

    /// <summary>A worker that asks before it goes on.</summary>
    internal static object Asks(int worker, string question, int? times = 1) => new
    {
        match = $"Current step: Implement (worker {worker}).",
        name = "asks-" + worker,
        times,
        structured = new
        {
            status = "needs_clarification",
            summary = "One thing is open.",
            filesChanged = Array.Empty<string>(),
            notes = "",
            question,
            handoff = NoHandoff,
        },
    };

    internal static object Clarify(string topic, string answer, bool assumption = false) => new
    {
        match = "Current step: Implement (clarify).",
        name = "clarify",
        structured = new { topic, answer, assumption },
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

    /// <summary>One reviewer of the team, or with null the last turn of the Lead reviewer, which is also the only turn of a single reviewer.</summary>
    internal static object CodeReview(object answer, int? reviewer = null, int? times = null, string? waitFor = null, string? fail = null) => new
    {
        match = reviewer is null ? "Current step: CodeReview." : $"Current step: CodeReview (reviewer {reviewer}).",
        name = reviewer is null ? "review" : "reviewer-" + reviewer,
        times,
        waitFor,
        fail,
        structured = answer,
    };

    /// <summary>What one reviewer says about its criterion.</summary>
    internal static object PartReview(string criterion, string status = "met", params object[] findings) => new
    {
        verdict = findings.Length == 0 ? "approved" : "changes_requested",
        summary = $"Read the code of {criterion}.",
        findings,
        acceptanceCriteria = new[] { new { criterionId = criterion, status, evidence = "login.txt:1" } },
        previousFindings = Array.Empty<object>(),
    };

    internal static object Finding(string id, string severity, string title) => new { id, severity, title, detail = title + " in detail.", file = "one/a.txt", line = 1 };

    /// <summary>The final review of the Lead reviewer, with its decision about the findings of the others.</summary>
    internal static object FinalReview(string verdict, object[] findings, object[] replies, string second = "met") => new
    {
        verdict,
        summary = "All parts together.",
        findings,
        acceptanceCriteria = new[]
        {
            new { criterionId = "AC-1", status = "met", evidence = "one/a.txt:1" },
            new { criterionId = "AC-2", status = second, evidence = "two/b.txt:1" },
        },
        previousFindings = verdict == "approved" ? new[] { "F-1", "F-2", "F-3" }.Select(id => new { id, status = "resolved", note = "Handled now." }).ToArray() : [],
        reviewerFindings = replies,
    };

    internal static object Reply(string id, string status, string? findingId = null, string note = "Checked.") => new { id, status, findingId, note };

    /// <summary>A review without findings, for the ticket text <see cref="WorkflowTests.WithAc"/>.</summary>
    internal static readonly object Approved = WorkflowTests.Review("approved", ("AC-1", "met"), ("AC-2", "met"));

    /// <summary>What the steps before Implement answer.</summary>
    internal static readonly object[] BeforeImplement =
    [
        new { match = "Current step: Explain.", structured = new { summary = "Sign-in form.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
        new { match = "Current step: Plan.", structured = WorkflowTests.Plan },
    ];

    // ------------------------------------------------------------------ the ticket

    /// <summary>The project's test command. It passes when all these files exist.</summary>
    internal static Task<JsonElement> VerifyAsync(SessionsTests.Env env, params string[] files) =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification", new
        {
            name = "check",
            command = TestOs.IsWindows
                ? string.Join(" & ", files.Select(f => $"(if not exist {f.Replace('/', '\\')} exit /b 1)"))
                : string.Join(" && ", files.Select(f => $"test -e {f}")),
            timeoutSeconds = 30,
            required = true,
        });

    /// <summary>Starts the ticket in <paramref name="column"/>. "implement" skips Explain and Plan, which no team changes.</summary>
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

    /// <summary>Waits for the current workers' sessions, regardless of which workers reached the queue first.</summary>
    internal static async Task WaitForWorkerSessionsAsync(SessionsTests.Env env, string[] expected)
    {
        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        var deadline = DateTime.UtcNow + WaitLimit;
        var ct = TestContext.Current.CancellationToken;
        string[] statuses;
        do
        {
            await using (var c = await db.OpenReadAsync(ct))
            {
                statuses = [.. await c.QueryAsync<string>(
                    """
                    SELECT s.status FROM agent_sessions s JOIN step_agents a ON a.session_id = s.id
                    JOIN step_runs r ON r.id = a.step_run_id
                    WHERE a.ticket_id = @ticketId AND a.role = 'worker' AND r.status = 'running'
                    ORDER BY s.status
                    """, new { ticketId = env.Tickets[0] })];
            }

            if (statuses.SequenceEqual(expected))
            {
                return;
            }

            await Task.Delay(100, ct);
        }
        while (DateTime.UtcNow < deadline);

        Assert.Equal(expected, statuses);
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

        left.AddRange(Lines(await env.Repo.GitAsync("for-each-ref", "--format=%(refname)", "refs/kanbanshift"))
            // D41: checkpoints stay on purpose.
            .Where(r => !r.StartsWith("refs/kanbanshift/checkpoints/", StringComparison.Ordinal)).Select(r => "ref " + r));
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
