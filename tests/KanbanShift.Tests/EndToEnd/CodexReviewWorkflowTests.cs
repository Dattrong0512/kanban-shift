using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Workflow;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

/// <summary>Regression tests for Codex Round 1 Batch A workflow integrity and lifecycle findings.</summary>
public sealed class CodexReviewWorkflowTests
{
    [Fact]
    public void F01_Decider_blocks_implement_and_done_without_confirmed_ac_and_approved_plan()
    {
        var noAc = new DecideContext(false, new RetryLimits(), false);
        var acOnly = new DecideContext(true, new RetryLimits(), false);
        var ready = new DecideContext(true, new RetryLimits(), true);

        var explainWaiting = WorkflowState.New with
        {
            Column = Column.Explain,
            Substate = Substate.AwaitingUser,
            Reason = WorkflowReasons.ConfirmAc,
        };
        Assert.DoesNotContain("changeCode", WorkflowDecider.AllowedActions(explainWaiting, false, false));
        var rejectNoAc = WorkflowDecider.Decide(explainWaiting, new ReworkCommand(false, "Skip ahead"), noAc);
        Assert.Equal("ac_required", rejectNoAc.Error);
        Assert.False(rejectNoAc.Changed);

        var planning = WorkflowState.New with
        {
            Column = Column.Plan,
            Substate = Substate.Running,
        };
        Assert.DoesNotContain("changeCode", WorkflowDecider.AllowedActions(planning, true, false));
        var rejectNoPlan = WorkflowDecider.Decide(planning, new ReworkCommand(false, "Skip plan"), acOnly);
        Assert.Equal("plan_required", rejectNoPlan.Error);
        Assert.False(rejectNoPlan.Changed);

        // Final Code Review / Done gate independently enforces confirmed AC and an approved plan.
        var reviewing = WorkflowState.New with
        {
            Column = Column.CodeReview,
            Substate = Substate.Running,
        };
        var blockedNoAc = WorkflowDecider.Decide(reviewing, new StepCompletedCommand(Column.CodeReview, 1, new StepOutcome(OutcomeKind.Passed)), noAc);
        Assert.Equal((Column.CodeReview, Substate.Blocked), (blockedNoAc.State.Column, blockedNoAc.State.Substate));
        var blockedNoPlan = WorkflowDecider.Decide(reviewing, new StepCompletedCommand(Column.CodeReview, 1, new StepOutcome(OutcomeKind.Passed)), acOnly);
        Assert.Equal((Column.CodeReview, Substate.Blocked), (blockedNoPlan.State.Column, blockedNoPlan.State.Substate));
        var done = WorkflowDecider.Decide(reviewing, new StepCompletedCommand(Column.CodeReview, 1, new StepOutcome(OutcomeKind.Passed)), ready);
        Assert.Equal((Column.Done, Substate.Idle), (done.State.Column, done.State.Substate));
        Assert.Contains("changeCode", WorkflowDecider.AllowedActions(done.State, true, true));

        // ReviewGate rejects empty acceptance criteria.
        var emptyReview = new StepContracts.ReviewOutput("approved", "Looks fine.", [], []);
        Assert.Contains(StepContracts.ReviewGate(emptyReview, []), p => p.Contains("acceptance criteria", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task F01_Change_code_is_rejected_during_confirm_ac_and_plan_until_plan_is_approved()
    {
        await using var env = await SessionsTests.SetupAsync();
        Script(env.Claude,
            new
            {
                match = "Current step: Explain.",
                structured = new
                {
                    summary = "Sign-in.",
                    acceptanceCriteria = new[] { "Sign in works", "Wrong password shows an error" },
                    questions = Array.Empty<string>(),
                },
            },
            new
            {
                match = "Current step: Plan.",
                delayMs = 30_000,
                structured = Plan,
            });

        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);
        var planning = await WaitAsync(env, "plan/running");
        Assert.Equal("Sign-in.", planning.GetProperty("explain").GetProperty("summary").GetString());
        Assert.DoesNotContain("changeCode", planning.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));

        var planRejected = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/changeCode", new
        {
            text = "Implement without approved plan",
        }, HttpStatusCode.Conflict);
        Assert.Equal("plan_required", planRejected.GetProperty("code").GetString());
        Assert.Equal("plan/running", State(await GetAsync(env)));
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/cancel");
    }

    [Fact]
    public async Task F01_Legacy_confirm_ac_ticket_can_continue_without_ac_deliberately()
    {
        await using var env = await SessionsTests.SetupAsync();
        Script(env.Claude,
            new
            {
                match = "Current step: Explain.",
                delayMs = 30_000,
                structured = new
                {
                    summary = "Sign-in.",
                    acceptanceCriteria = Array.Empty<string>(),
                    questions = Array.Empty<string>(),
                },
            },
            new
            {
                match = "Current step: Plan.",
                delayMs = 30_000,
                structured = Plan,
            });

        await StartAsync(env);
        await WaitAsync(env, "explain/running");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/cancel");
        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "UPDATE ticket_workflow SET col = 'explain', substate = 'awaitingUser', reason = 'confirmAc' WHERE ticket_id = @id",
            new { id = env.Tickets[0] }, tx)));
        var confirmed = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/confirm-ac", new
        {
            items = Array.Empty<string>(),
        });
        Assert.Equal("plan/running", State(confirmed));
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/cancel");
    }

    [Fact]
    public async Task F02_Manual_revert_does_not_restore_done_after_verification_config_change_or_failed_test()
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
            new { match = "Current step: Explain.", structured = new { summary = "Sign in.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = Plan },
            new { match = "Current step: PlanReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new { match = "Current step: Implement.", structured = new { summary = "Done.", filesChanged = Array.Empty<string>() } },
            new { match = "Current step: CodeReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) });

        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);
        var done = await WaitAsync(env, "done/idle");
        var workspace = done.GetProperty("workspacePath").GetString()!;
        var engine = env.Ctx.F.App.Services.GetRequiredService<WorkflowEngine>();

        // Edit workspace after Done -> testing/awaitingUser (manualChanges), evidence stale.
        var editPath = Path.Combine(workspace, "manual.txt");
        await File.WriteAllTextAsync(editPath, "manual edit");
        await engine.CheckManualChangesAsync(env.Tickets[0]);
        var manual = await GetAsync(env);
        Assert.Equal("testing/awaitingUser", State(manual));
        Assert.Equal("manualChanges", manual.GetProperty("reason").GetString());
        Assert.Equal("stale", manual.GetProperty("tests")[0].GetProperty("status").GetString());
        Assert.Equal("stale", manual.GetProperty("reviews")[0].GetProperty("effective").GetString());

        // Change approved verification commands, then revert the file: must NOT restore Done.
        var extra = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification", new
        {
            name = "extra",
            command = "echo extra",
            timeoutSeconds = 30,
            required = true,
        });
        File.Delete(editPath);
        await engine.CheckManualChangesAsync(env.Tickets[0]);
        var afterConfigChange = await GetAsync(env);
        Assert.Equal("testing/awaitingUser", State(afterConfigChange));
        Assert.Equal("stale", afterConfigChange.GetProperty("tests")[0].GetProperty("status").GetString());
        Assert.Equal("stale", afterConfigChange.GetProperty("reviews")[0].GetProperty("effective").GetString());

        // Restore original verification config, but mark latest test as failed: revert must still NOT restore Done.
        await env.Ctx.JsonAsync(HttpMethod.Delete, $"/api/verification-commands/{extra.GetProperty("id").GetString()}", expected: HttpStatusCode.NoContent);
        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        var testId = afterConfigChange.GetProperty("tests")[0].GetProperty("id").GetString()!;
        await db.WriteAsync((c, tx) => c.ExecuteAsync("UPDATE test_results SET status = 'failed' WHERE id = @id", new { id = testId }, tx));
        await engine.CheckManualChangesAsync(env.Tickets[0]);
        var afterFailedTest = await GetAsync(env);
        Assert.Equal("testing/awaitingUser", State(afterFailedTest));
        Assert.Equal("failed", afterFailedTest.GetProperty("tests")[0].GetProperty("status").GetString());
        Assert.Equal("stale", afterFailedTest.GetProperty("reviews")[0].GetProperty("effective").GetString());

        // When the matching stale passing test and config are intact, revert cleanly restores Done.
        await db.WriteAsync((c, tx) => c.ExecuteAsync("UPDATE test_results SET status = 'stale' WHERE id = @id", new { id = testId }, tx));
        await engine.CheckManualChangesAsync(env.Tickets[0]);
        var restored = await GetAsync(env);
        Assert.Equal("done/idle", State(restored));
        Assert.Equal("passed", restored.GetProperty("tests")[0].GetProperty("status").GetString());
        Assert.Equal("passed", restored.GetProperty("reviews")[0].GetProperty("effective").GetString());
    }

    [Fact]
    public async Task F03_Mutating_failing_verification_command_reports_stale_and_spends_no_retry_budget()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification", new
        {
            name = "mutating-fail",
            command = "echo mutated > mutated.txt & exit /b 1",
            timeoutSeconds = 30,
            required = true,
        });
        Script(env.Claude,
            new
            {
                match = "Current step: Explain.",
                structured = new
                {
                    summary = "Sign in.",
                    acceptanceCriteria = Array.Empty<string>(),
                    questions = Array.Empty<string>(),
                },
            },
            new
            {
                match = "Current step: Plan.",
                structured = Plan,
            },
            new
            {
                match = "Current step: PlanReview.",
                structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")),
            },
            new
            {
                match = "Current step: Implement.",
                structured = new
                {
                    summary = "Done.",
                    filesChanged = Array.Empty<string>(),
                },
            });

        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);
        var blocked = await WaitAsync(env, "testing/blocked");
        Assert.Equal("verificationStale", blocked.GetProperty("reason").GetString());
        Assert.Equal("stale", blocked.GetProperty("tests")[0].GetProperty("status").GetString());
        Assert.Equal(0, blocked.GetProperty("budget").GetProperty("testingUsed").GetInt32());
        Assert.Equal(0, blocked.GetProperty("budget").GetProperty("implementationUsed").GetInt32());
        Assert.Equal(1, blocked.GetProperty("steps").EnumerateArray().Count(s => s.GetProperty("step").GetString() == "implement"));
    }

    [Fact]
    public void F04_Decider_ignores_completion_for_mismatched_run_id()
    {
        var running = WorkflowState.New with
        {
            Column = Column.Implement,
            Substate = Substate.Running,
            Revision = 1,
        };
        var activeRunContext = new DecideContext(true, new RetryLimits(), true, ActiveRunId: "run-2");

        var stale = WorkflowDecider.Decide(running, new StepCompletedCommand(Column.Implement, 1, new StepOutcome(OutcomeKind.Passed), "run-1"), activeRunContext);
        Assert.False(stale.Changed);
        Assert.Empty(stale.Effects);
        Assert.Same(running, stale.State);

        var current = WorkflowDecider.Decide(running, new StepCompletedCommand(Column.Implement, 1, new StepOutcome(OutcomeKind.Passed), "run-2"), activeRunContext);
        Assert.True(current.Changed);
        Assert.Equal(Column.Testing, current.State.Column);
    }

    [Fact]
    public async Task F04_Late_completion_of_cancelled_run_does_not_affect_retry_run_in_same_revision()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude,
            new
            {
                match = "Current step: Explain.",
                delayMs = 30_000,
                structured = new
                {
                    summary = "Sign in.",
                    acceptanceCriteria = Array.Empty<string>(),
                    questions = Array.Empty<string>(),
                },
            });

        await StartAsync(env);
        var run1 = await WaitForRunningStepIdAsync(env, "explain");
        var cancelled = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/cancel");
        Assert.Equal("explain/interrupted", State(cancelled));
        Assert.Equal(1, cancelled.GetProperty("revision").GetInt32());

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/retry");
        var run2 = await WaitForRunningStepIdAsync(env, "explain", excludingId: run1);
        Assert.NotEqual(run1, run2);

        // Fire late completions for the cancelled run ID on the same revision and column.
        var engine = env.Ctx.F.App.Services.GetRequiredService<WorkflowEngine>();
        await engine.CompleteAsync(env.Tickets[0], Column.Explain, 1, run1, new StepOutcome(OutcomeKind.Passed, null, "Stale success."));
        await engine.CompleteAsync(env.Tickets[0], Column.Explain, 1, run1, new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.StepFailed, "Stale failure."));

        var after = await GetAsync(env);
        Assert.Equal("explain/running", State(after));
        Assert.Equal(1, after.GetProperty("revision").GetInt32());
        var steps = after.GetProperty("steps").EnumerateArray().ToList();
        Assert.Equal("running", steps.Single(s => s.GetProperty("id").GetString() == run2).GetProperty("status").GetString());
        Assert.Equal("cancelled", steps.Single(s => s.GetProperty("id").GetString() == run1).GetProperty("status").GetString());

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/cancel");
    }

    [Fact]
    public async Task F05_External_branch_switch_on_local_branch_blocks_agent_step_and_verification()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude,
            new
            {
                match = "Current step: Explain.",
                delayMs = 30_000,
                structured = new
                {
                    summary = "Sign in.",
                    acceptanceCriteria = Array.Empty<string>(),
                    questions = Array.Empty<string>(),
                },
            });

        var started = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/start", new
        {
            workspaceMode = "localBranch",
            reuseExisting = false,
            codeProvider = "claudeCode",
        });
        var ticketBranch = started.GetProperty("branch").GetString()!;
        await WaitForRunningStepIdAsync(env, "explain");
        var spawnDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < spawnDeadline && !env.Claude.Log().Any(e => e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "--json-schema")))
        {
            await Task.Delay(50);
        }

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/cancel");
        await WaitAsync(env, "explain/interrupted");

        // Switch the shared local checkout to main: the next agent step must block without spawning the CLI.
        var spawnsBefore = env.Claude.Log().Count(e => e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "--json-schema"));
        await env.Repo.GitAsync("switch", "-q", "main");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/retry");
        var blockedExplain = await WaitAsync(env, "explain/blocked");
        Assert.Equal("branch_changed", blockedExplain.GetProperty("reason").GetString());
        Assert.Single(blockedExplain.GetProperty("steps").EnumerateArray());
        Assert.Equal(spawnsBefore, env.Claude.Log().Count(e => e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "--json-schema")));

        // Switching back to the ticket branch lets the workflow progress to Testing.
        await env.Repo.GitAsync("switch", "-q", ticketBranch);
        Script(env.Claude,
            new
            {
                match = "Current step: Explain.",
                structured = new
                {
                    summary = "Sign in.",
                    acceptanceCriteria = Array.Empty<string>(),
                    questions = Array.Empty<string>(),
                },
            },
            new
            {
                match = "Current step: Plan.",
                structured = Plan,
            },
            new
            {
                match = "Current step: PlanReview.",
                structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")),
            },
            new
            {
                match = "Current step: Implement.",
                structured = new
                {
                    summary = "Done.",
                    filesChanged = Array.Empty<string>(),
                },
            },
            new
            {
                match = "Current step: CodeReview.",
                structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")),
            });
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/retry");
        await MoveToPlanAfterExplainAsync(env);
        var testingBlocked = await WaitAsync(env, "testing/blocked");
        Assert.Equal("noVerificationCommands", testingBlocked.GetProperty("reason").GetString());

        // Add an approved verification command, then switch to main again: verification must block without running commands.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification", new
        {
            name = "check",
            command = "echo ok",
            timeoutSeconds = 30,
            required = true,
        });
        await env.Repo.GitAsync("switch", "-q", "main");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/retry");
        var blockedTest = await WaitAsync(env, "testing/blocked");
        Assert.Equal("branch_changed", blockedTest.GetProperty("reason").GetString());
        Assert.Empty(blockedTest.GetProperty("tests").EnumerateArray());

        // Returning to the ticket branch allows verification and final review to finish cleanly.
        await env.Repo.GitAsync("switch", "-q", ticketBranch);
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/retry");
        var done = await WaitAsync(env, "done/idle");
        Assert.Equal("passed", done.GetProperty("tests")[0].GetProperty("status").GetString());
    }

    [Fact]
    public async Task F06_ManualChangeWatcher_reconciles_offline_edits_and_offline_commits_on_startup()
    {
        await using var env = await SessionsTests.SetupAsync(tickets: 2, description: WithAc);
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification", new
        {
            name = "check",
            command = "if not exist login.txt exit /b 1",
            timeoutSeconds = 30,
            required = true,
        });
        Script(env.Claude,
            new
            {
                match = "Current step: Explain.",
                structured = new
                {
                    summary = "Sign in.",
                    acceptanceCriteria = Array.Empty<string>(),
                    questions = Array.Empty<string>(),
                },
            },
            new
            {
                match = "Current step: Plan.",
                structured = Plan,
            },
            new
            {
                match = "Current step: PlanReview.",
                structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")),
            },
            new
            {
                match = "Current step: Implement.",
                structured = new
                {
                    summary = "Added login.",
                    filesChanged = new[] { "login.txt" },
                },
                writeFiles = new Dictionary<string, string>
                {
                    ["login.txt"] = "v1",
                },
            },
            new
            {
                match = "Current step: CodeReview.",
                structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")),
            });

        await StartAsync(env, ticket: 0);
        await MoveToPlanAfterExplainAsync(env, ticket: 0);
        var done0 = await WaitAsync(env, "done/idle", ticket: 0);
        await StartAsync(env, ticket: 1);
        await MoveToPlanAfterExplainAsync(env, ticket: 1);
        var done1 = await WaitAsync(env, "done/idle", ticket: 1);

        var wt0 = done0.GetProperty("workspacePath").GetString()!;
        var wt1 = done1.GetProperty("workspacePath").GetString()!;
        await WaitForDeliveryStatusAsync(env, env.Tickets[0], "uncommitted");
        await WaitForDeliveryStatusAsync(env, env.Tickets[1], "uncommitted");

        // Stop watcher to simulate KanbanShift being closed during offline file edits and offline Git commits.
        var watcher = env.Ctx.F.App.Services.GetRequiredService<ManualChangeWatcher>();
        await watcher.StopAsync(CancellationToken.None);

        await File.WriteAllTextAsync(Path.Combine(wt0, "login.txt"), "edited offline");
        await GitTestRepo.RunAsync(wt1, "add", "login.txt");
        await GitTestRepo.RunAsync(wt1, "commit", "-m", "PROJ-2: offline commit");

        await watcher.StartAsync(CancellationToken.None);

        // Ticket 0 must reopen to Testing (AwaitingUser/manualChanges) with invalidated evidence.
        var reopened = await WaitAsync(env, "testing/awaitingUser", ticket: 0);
        Assert.Equal("manualChanges", reopened.GetProperty("reason").GetString());
        Assert.Equal("stale", reopened.GetProperty("tests")[0].GetProperty("status").GetString());
        Assert.Equal("stale", reopened.GetProperty("reviews")[0].GetProperty("effective").GetString());

        // Ticket 1 had only an offline commit (same working tree content): stays Done and updates its delivery badge.
        await WaitForDeliveryStatusAsync(env, env.Tickets[1], "committed");
        Assert.Equal("done/idle", State(await GetAsync(env, ticket: 1)));
    }

    [Fact]
    public async Task F07_Removing_local_branch_ticket_stops_execution_and_releases_repository_lock()
    {
        await using var env = await SessionsTests.SetupAsync(tickets: 2, description: WithAc);
        Script(env.Claude,
            new
            {
                match = "Current step: Explain.",
                delayMs = 30_000,
                structured = new
                {
                    summary = "Sign in.",
                    acceptanceCriteria = Array.Empty<string>(),
                    questions = Array.Empty<string>(),
                },
            });

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/start", new
        {
            workspaceMode = "localBranch",
            reuseExisting = false,
            codeProvider = "claudeCode",
        });

        // Wait until the step run is linked to an active session.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        string? sessionId = null;
        while (DateTime.UtcNow < deadline)
        {
            var wf = await GetAsync(env, ticket: 0);
            var steps = wf.GetProperty("steps").EnumerateArray().ToList();
            if (steps.Count > 0 && steps[0].GetProperty("sessionId").ValueKind == JsonValueKind.String)
            {
                sessionId = steps[0].GetProperty("sessionId").GetString();
                break;
            }

            await Task.Delay(100);
        }

        Assert.NotNull(sessionId);

        // Ticket 1 cannot use Local Branch while ticket 0 is active.
        var busy = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[1]}/workflow/start", new
        {
            workspaceMode = "localBranch",
            reuseExisting = false,
            codeProvider = "claudeCode",
        }, HttpStatusCode.Conflict);
        Assert.Equal("local_branch_busy", busy.GetProperty("code").GetString());

        // Remove ticket 0: active session and step must stop, and the Local Branch lock must be released immediately.
        await env.Ctx.JsonAsync(HttpMethod.Delete, $"/api/tickets/{env.Tickets[0]}", expected: HttpStatusCode.NoContent);

        var sessionDetail = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{sessionId}");
        Assert.Equal("cancelled", sessionDetail.GetProperty("session").GetProperty("status").GetString());

        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        await using (var c = await db.OpenReadAsync())
        {
            var runningSteps = await c.ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM step_runs WHERE ticket_id = @ticketId AND status = 'running'", new
                {
                    ticketId = env.Tickets[0],
                });
            Assert.Equal(0, runningSteps);
        }

        var watcher = env.Ctx.F.App.Services.GetRequiredService<ManualChangeWatcher>();
        Assert.False(watcher.IsWatching(env.Tickets[0]));

        // Ticket 1 can now start in Local Branch mode cleanly without local_branch_busy.
        var started1 = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[1]}/workflow/start", new
        {
            workspaceMode = "localBranch",
            reuseExisting = false,
            codeProvider = "claudeCode",
        });
        Assert.Equal("explain/running", State(started1));
        Assert.Equal("localBranch", started1.GetProperty("workspaceMode").GetString());

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[1]}/workflow/cancel");
    }

    [Fact]
    public void F10_ParseImplement_requires_summary_and_filesChanged()
    {
        Assert.Null(StepContracts.ParseImplement(null));
        Assert.Null(StepContracts.ParseImplement(JsonNode.Parse("{}")));
        Assert.Null(StepContracts.ParseImplement(JsonNode.Parse("""{"summary":"Done"}""")));
        Assert.Null(StepContracts.ParseImplement(JsonNode.Parse("""{"summary":"Done","filesChanged":"a.cs"}""")));
        Assert.Null(StepContracts.ParseImplement(JsonNode.Parse("""{"summary":"Done","filesChanged":[123]}""")));
        Assert.Null(StepContracts.ParseImplement(JsonNode.Parse("""{"summary":123,"filesChanged":[]}""")));

        var parsed = StepContracts.ParseImplement(JsonNode.Parse("""{"summary":"Implemented login","filesChanged":["Login.cs"]}"""));
        Assert.NotNull(parsed);
        Assert.Equal("Implemented login", parsed.Summary);
        Assert.Equal(["Login.cs"], parsed.FilesChanged);
    }

    [Fact]
    public async Task F10_Implement_missing_or_empty_structured_output_retries_and_blocks_while_valid_passes()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        object[] baseSteps =
        [
            new
            {
                match = "Current step: Explain.",
                structured = new
                {
                    summary = "Sign in.",
                    acceptanceCriteria = Array.Empty<string>(),
                    questions = Array.Empty<string>(),
                },
            },
            new
            {
                match = "Current step: Plan.",
                structured = Plan,
            },
            new
            {
                match = "Current step: PlanReview.",
                structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")),
            },
        ];

        // Empty JSON object triggers invalid-output retry then blocks.
        Script(env.Claude, [.. baseSteps, new { match = "Current step: Implement.", structured = new { } }]);
        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);
        var blockedEmpty = await WaitAsync(env, "implement/blocked");
        Assert.Equal("invalidStructuredOutput", blockedEmpty.GetProperty("reason").GetString());
        Assert.Equal(2, blockedEmpty.GetProperty("steps").EnumerateArray().Count(s => s.GetProperty("step").GetString() == "implement"
            && s.GetProperty("status").GetString() == "failed"));

        // Null structured output (no structured response) also triggers invalid-output retry then blocks.
        Script(env.Claude, baseSteps);
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/retry");
        var blockedNull = await WaitAsync(env, "implement/blocked");
        Assert.Equal("invalidStructuredOutput", blockedNull.GetProperty("reason").GetString());
        Assert.Equal(4, blockedNull.GetProperty("steps").EnumerateArray().Count(s => s.GetProperty("step").GetString() == "implement"
            && s.GetProperty("status").GetString() == "failed"));

        // Valid { summary, filesChanged } passes and advances to Testing.
        Script(env.Claude, [.. baseSteps, new { match = "Current step: Implement.", structured = new { summary = "Implemented.", filesChanged = new[] { "login.cs" } } }]);
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/retry");
        var testing = await WaitAsync(env, "testing/blocked");
        Assert.Equal("noVerificationCommands", testing.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task F27_Completed_background_tasks_are_evicted_while_in_flight_tasks_are_awaited_on_shutdown()
    {
        await using var host = await HostFixture.StartAsync();
        var engine = host.App.Services.GetRequiredService<WorkflowEngine>();

        engine.Track(Task.CompletedTask);
        Assert.Equal(0, engine.TrackedBackgroundTaskCount);

        var completedSources = Enumerable.Range(0, 10)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToList();
        foreach (var tcs in completedSources)
        {
            engine.Track(tcs.Task);
        }

        Assert.Equal(10, engine.TrackedBackgroundTaskCount);
        foreach (var tcs in completedSources)
        {
            tcs.SetResult();
        }

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline && engine.TrackedBackgroundTaskCount > 0)
        {
            await Task.Delay(20);
        }

        Assert.Equal(0, engine.TrackedBackgroundTaskCount);

        var inFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Track(inFlight.Task);
        Assert.Equal(1, engine.TrackedBackgroundTaskCount);

        var stopTask = engine.StopAsync(CancellationToken.None);
        await Task.Delay(100);
        Assert.False(stopTask.IsCompleted);

        inFlight.SetResult();
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, engine.TrackedBackgroundTaskCount);
    }

    private static async Task WaitForDeliveryStatusAsync(SessionsTests.Env env, string ticketId, string expected)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        string? last = null;
        while (DateTime.UtcNow < deadline)
        {
            var cards = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/workflows");
            var card = cards.EnumerateArray().FirstOrDefault(c => c.GetProperty("ticketId").GetString() == ticketId);
            if (card.ValueKind == JsonValueKind.Object && card.TryGetProperty("delivery", out var d) && d.ValueKind == JsonValueKind.String)
            {
                last = d.GetString();
                if (last == expected)
                {
                    return;
                }
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"Delivery status for {ticketId} never became {expected}. Last: {last}");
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
