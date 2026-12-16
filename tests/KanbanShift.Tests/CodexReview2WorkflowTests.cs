using System.Net;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Workflow;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

/// <summary>Regression tests for Codex Round 2 Batch R2-A workflow, review gate, verification, and watcher findings.</summary>
public sealed class CodexReview2WorkflowTests
{
    private static object ExplainStep => new
    {
        match = "Current step: Explain.",
        structured = new
        {
            summary = "Sign in.",
            acceptanceCriteria = Array.Empty<string>(),
            questions = Array.Empty<string>(),
        },
    };

    private static object PlanStep => new
    {
        match = "Current step: Plan.",
        structured = Plan,
    };

    private static object PlanReviewStep => new
    {
        match = "Current step: PlanReview.",
        structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")),
    };

    private static object ImplementStep => new
    {
        match = "Current step: Implement.",
        structured = new
        {
            summary = "Done.",
            filesChanged = Array.Empty<string>(),
        },
    };

    private static object CodeReviewStep => new
    {
        match = "Current step: CodeReview.",
        structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")),
    };

    [Fact]
    public async Task R2_01_Mutating_verification_commands_between_review_pass_and_commit_blocks_done()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification", new
        {
            name = "check",
            command = "echo ok",
            timeoutSeconds = 30,
            required = true,
        });
        Script(env.Claude,
            ExplainStep,
            PlanStep,
            PlanReviewStep,
            ImplementStep,
            new
            {
                match = "Current step: CodeReview.",
                delayMs = 30_000,
                structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")),
            });

        await StartAsync(env);
        await WaitAsync(env, "codeReview/running");
        var runId = await WaitForRunningStepIdAsync(env, "codeReview");

        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        string? fp;
        long planVersion;
        await using (var c = await db.OpenReadAsync())
        {
            fp = await c.ExecuteScalarAsync<string?>(
                "SELECT fingerprint_end FROM test_results WHERE ticket_id = @ticketId ORDER BY started_at DESC, rowid DESC LIMIT 1",
                new { ticketId = env.Tickets[0] });
            planVersion = await c.ExecuteScalarAsync<long>(
                "SELECT version FROM plans WHERE ticket_id = @ticketId AND status = 'approved' ORDER BY version DESC LIMIT 1",
                new { ticketId = env.Tickets[0] });
        }

        Assert.NotNull(fp);

        // Simulate the exact post-JudgeReviewAsync state: review_results has already been recorded as passed.
        await db.WriteAsync((c, tx) => c.ExecuteAsync(
            """
            INSERT INTO review_results(id, step_run_id, ticket_id, kind, revision, ticket_version, plan_version, fingerprint_start, fingerprint_end,
                ai_verdict, effective, summary, findings_json, ac_json, gate_problems_json, raw_json, followups_json, questions_json, created_at)
            VALUES (@id, @runId, @ticketId, 'code', 1, 1, @planVersion, @fp, @fp, 'approved', 'passed', 'Looks good.',
                '[]', '[]', '[]', '{}', '[]', '[]', @now)
            """, new
            {
                id = Ulid.NewUlid(),
                runId,
                ticketId = env.Tickets[0],
                planVersion,
                fp,
                now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            }, tx));

        // Mutate approved verification commands AFTER JudgeReviewAsync passed and BEFORE final Done commit.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification", new
        {
            name = "extra",
            command = "echo extra",
            timeoutSeconds = 30,
            required = true,
        });

        var engine = env.Ctx.F.App.Services.GetRequiredService<WorkflowEngine>();
        await engine.CompleteAsync(env.Tickets[0], Column.CodeReview, 1, runId, new StepOutcome(OutcomeKind.Passed, null, "Looks good."));

        var after = await GetAsync(env);
        Assert.Equal("codeReview/blocked", State(after));
        Assert.Equal(WorkflowReasons.TestEvidenceStale, after.GetProperty("reason").GetString());
        Assert.Equal("stale", after.GetProperty("reviews")[0].GetProperty("effective").GetString());
        Assert.Equal("blocked", after.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("id").GetString() == runId).GetProperty("status").GetString());
    }

    [Fact]
    public async Task R2_01_Mutating_verification_commands_between_revert_precheck_and_commit_prevents_restoring_done()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification", new
        {
            name = "check",
            command = "echo ok",
            timeoutSeconds = 30,
            required = true,
        });
        Script(env.Claude, ExplainStep, PlanStep, PlanReviewStep, ImplementStep, CodeReviewStep);

        await StartAsync(env);
        var done = await WaitAsync(env, "done/idle");
        var workspace = done.GetProperty("workspacePath").GetString()!;
        var engine = env.Ctx.F.App.Services.GetRequiredService<WorkflowEngine>();

        var editPath = Path.Combine(workspace, "manual.txt");
        await File.WriteAllTextAsync(editPath, "manual edit");
        await engine.CheckManualChangesAsync(env.Tickets[0]);
        var manual = await GetAsync(env);
        Assert.Equal("testing/awaitingUser", State(manual));
        Assert.Equal("stale", manual.GetProperty("tests")[0].GetProperty("status").GetString());

        // Revert the manual edit so workspace content matches the previously verified fingerprint again.
        File.Delete(editPath);

        // Hold SQLite's writer gate while CheckManualChangesAsync runs its read-only pre-check (seeing the old config hash),
        // then commit a newly approved verification command right before CheckRevertAsync's write transaction runs.
        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        var writerHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commitMutation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerHoldTask = db.WriteAsync(async (c, tx) =>
        {
            writerHeld.SetResult();
            await commitMutation.Task.ConfigureAwait(false);
            await c.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO verification_commands(id, project_id, name, command, cwd, timeout_s, required, sort, source, status, created_at, approved_at)
                VALUES (@id, @projectId, 'added-during-revert', 'echo extra', '', 30, 1, 99, 'user', 'approved', @now, @now)
                """, new
                {
                    id = Ulid.NewUlid(),
                    projectId = env.ProjectId,
                    now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                }, tx)).ConfigureAwait(false);
        });

        await writerHeld.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var revertTask = engine.CheckManualChangesAsync(env.Tickets[0]);

        // Allow CheckRevertAsync to finish its read-only pre-checks and fingerprint, then park on the writer gate.
        await Task.Delay(500);
        Assert.False(revertTask.IsCompleted);

        commitMutation.SetResult();
        await writerHoldTask.WaitAsync(TimeSpan.FromSeconds(5));
        await revertTask.WaitAsync(TimeSpan.FromSeconds(10));

        var after = await GetAsync(env);
        Assert.Equal("testing/awaitingUser", State(after));
        Assert.Equal("manualChanges", after.GetProperty("reason").GetString());
        Assert.Equal("stale", after.GetProperty("tests")[0].GetProperty("status").GetString());
        Assert.Equal("stale", after.GetProperty("reviews")[0].GetProperty("effective").GetString());
    }

    private static async Task<string> WaitForRunningStepIdAsync(SessionsTests.Env env, string step, string? excludingId = null, int ticket = 0)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        JsonElement w = default;
        while (DateTime.UtcNow < deadline)
        {
            w = await GetAsync(env, ticket);
            foreach (var s in w.GetProperty("steps").EnumerateArray())
            {
                var id = s.GetProperty("id").GetString();
                if (s.GetProperty("step").GetString() == step && s.GetProperty("status").GetString() == "running" && id is not null && id != excludingId)
                {
                    return id;
                }
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"No running {step} step appeared. Last: {w.GetRawText()}");
    }
}
