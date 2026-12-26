using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using KanbanShift.Modules.Workflow.TestRuns;

namespace KanbanShift.Modules.Workflow;

/// <summary>Read side: the workflow panel of a ticket.</summary>
internal sealed partial class WorkflowEngine
{
    private sealed record StepListRow(string Id, string Step, long Attempt, long Revision, long Ticket_Version, long? Plan_Version, string Status,
        string? Session_Id, string? Note, string? Outcome_Code, string? Outcome_Detail, long Started_At, long? Ended_At, string Open_Findings_Json,
        string? Finding_Responses_Json);

    private sealed record RequestRow(string Id, string Cause, string Note, long Started_At);

    private sealed record AcRow(long Ticket_Version, string Source, string Status, string Items_Json);

    private sealed record ExplainRow(string Id, string Step_Run_Id, long Ticket_Version, long Revision, string Summary, string Questions_Json,
        string Notes_Json, long Created_At);

    private sealed record PlanRow(string Id, long Version, long Ticket_Version, string Markdown, string Ac_Mapping_Json, string Hash, string Status,
        string Created_By, long Created_At, long? Approved_At);

    private sealed record TestRow(string Id, long Revision, string Status, string? Detail, string? Fingerprint_Start, string? Fingerprint_End,
        long Started_At, long? Ended_At, string? Cause, string? Cause_Detail, string? Cause_Source);

    private sealed record TestCommandRow(string Test_Result_Id, string Name, string Command, long Required, long? Exit_Code, long Timed_Out,
        long Duration_Ms, string Output, string? Tests_Json, string? Cause, string? Cause_Detail, string? Cause_Source);

    private sealed record ReviewRow(string Id, string Kind, long Revision, long Ticket_Version, long? Plan_Version, string? Ai_Verdict, string Effective,
        string? Summary, string Findings_Json, string Ac_Json, string Gate_Problems_Json, long Created_At, string Followups_Json, string Questions_Json,
        string? Answers_Json, string Step_Run_Id);

    public async Task<WorkflowDto?> GetAsync(string ticketId, CancellationToken ct = default)
    {
        var row = await ReadRowAsync(ticketId, ct).ConfigureAwait(false);
        if (row?.Reason == "ticketRemoved")
        {
            return null;
        }

        if (row is null)
        {
            var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false);
            if (ticket is null)
            {
                return null;
            }

            var fresh = WorkflowState.New;
            return new WorkflowDto(ticketId, ticket.ProjectId, fresh.Column, fresh.Substate, null, null, fresh.Revision, Budget(fresh), null, null, null,
                null, null, [], null, null, [], WorkflowDecider.AllowedActions(fresh))
            {
                Team = await GetProjectTeamAsync(ticket.ProjectId, ct).ConfigureAwait(false),
            };
        }

        var state = row.State;
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        // Only the latest run of each step is shown. Older runs stay stored: attempt counts, the review dialogue, session resume, the
        // user's requests and (by foreign key) test and review evidence read them.
        var stepRows = (await c.QueryAsync<StepListRow>(new CommandDefinition(
                """
                SELECT id, step, attempt, revision, ticket_version, plan_version, status, session_id, note, outcome_code, outcome_detail, started_at, ended_at,
                    open_findings_json, finding_responses_json
                FROM step_runs WHERE rowid IN (SELECT MAX(rowid) FROM step_runs WHERE ticket_id = @ticketId AND step <> 'planReview' GROUP BY step)
                ORDER BY started_at DESC, rowid DESC
                """, new
                {
                    ticketId,
                }, cancellationToken: ct)).ConfigureAwait(false)).ToList();
        // The first run after a user's request carries the user's own text in its note.
        // Read after the steps: a step that starts between the two reads must not show up without its request.
        var requests = (await c.QueryAsync<RequestRow>(new CommandDefinition(
                """
                SELECT s.id, t.cause, s.note, s.started_at FROM step_runs s
                JOIN workflow_transitions t ON t.ticket_id = s.ticket_id AND t.revision = s.revision AND t.to_col = s.step
                WHERE s.ticket_id = @ticketId AND s.attempt = 1 AND s.note IS NOT NULL AND t.actor = 'user'
                    AND s.step <> 'planReview' AND t.cause IN ('changeCode', 'changeScope', 'drag')
                ORDER BY s.rowid DESC LIMIT 30
                """, new
                {
                    ticketId,
                }, cancellationToken: ct)).ConfigureAwait(false))
            .DistinctBy(r => r.Id)
            .Select(r => new UserRequestDto(r.Id, r.Cause, r.Note, r.Started_At))
            .ToList();
        // After a rework, runs of the later steps belong to an older revision and say nothing about the current state.
        var steps = stepRows
            .Where(s => s.Revision == state.Revision || ColumnOf(s.Step) < state.Column)
            .Select(s => new StepRunDto(s.Id, ColumnOf(s.Step), (int)s.Attempt, (int)s.Revision, (int)s.Ticket_Version, (int?)s.Plan_Version, s.Status,
                s.Session_Id, s.Note, s.Outcome_Code, s.Outcome_Detail, s.Started_At, s.Ended_At)
            {
                OpenFindings = Threads(s.Open_Findings_Json),
                FindingResponses = s.Finding_Responses_Json is null ? [] : Parse<List<FindingResponseDto>>(s.Finding_Responses_Json),
            })
            .ToList();
        var reviews = (await c.QueryAsync<ReviewRow>(new CommandDefinition(
                """
                SELECT id, kind, revision, ticket_version, plan_version, ai_verdict, effective, summary, findings_json, ac_json, gate_problems_json, created_at,
                    followups_json, questions_json, answers_json, step_run_id
                FROM review_results WHERE ticket_id = @ticketId ORDER BY created_at DESC, rowid DESC LIMIT 10
                """, new
                {
                    ticketId,
                }, cancellationToken: ct)).ConfigureAwait(false))
            .Select(r => new ReviewResultDto(r.Id, r.Kind, (int)r.Revision, (int)r.Ticket_Version, (int?)r.Plan_Version, r.Ai_Verdict, r.Effective,
                r.Summary, Parse<List<ReviewFindingDto>>(r.Findings_Json), Parse<List<ReviewAcResultDto>>(r.Ac_Json),
                Parse<List<string>>(r.Gate_Problems_Json), r.Created_At)
            {
                Followups = Parse<List<FindingFollowupDto>>(r.Followups_Json),
                Questions = Parse<List<ReviewQuestionDto>>(r.Questions_Json),
                Answers = r.Answers_Json is null ? null : Parse<List<ReviewAnswerDto>>(r.Answers_Json),
                StepRunId = r.Step_Run_Id,
            })
            .ToList();
        if (reviews.Count > 0)
        {
            var marks = (await c.QueryAsync<(string ReviewId, string FindingId)>(new CommandDefinition(
                "SELECT review_id, finding_id FROM finding_marks WHERE review_id IN @ids", new
                {
                    ids = reviews.Select(r => r.Id).ToArray(),
                }, cancellationToken: ct)).ConfigureAwait(false)).ToLookup(m => m.ReviewId, m => m.FindingId);
            reviews = [.. reviews.Select(r => r with { Resolved = [.. marks[r.Id]] })];
        }

        var tests = await ReadTestsAsync(c, ticketId, ct).ConfigureAwait(false);
        var explain = await ReadExplainAsync(ticketId, ct).ConfigureAwait(false);
        var currentTicket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false);
        var ac = await ReadAcAsync(ticketId, confirmedOnly: false, ticketVersion: currentTicket?.Version, ct: ct).ConfigureAwait(false);
        var plan = await ReadPlanAsync(ticketId, null, ct).ConfigureAwait(false);
        var hasConfirmedAc = ac is { Status: "confirmed", Items.Count: > 0 }
                             && (currentTicket is null || ac.TicketVersion == currentTicket.Version);
        var hasScope = hasConfirmedAc || AllowsZeroAc(currentTicket);
        var hasApprovedPlan = plan is { Status: "approved" }
                              && (currentTicket is null || plan.TicketVersion == currentTicket.Version);
        var userApprovedAt = hasApprovedPlan ? await UserApprovedPlanAtAsync(c, null, ticketId, ct).ConfigureAwait(false) : null;
        plan = plan is null ? null : plan with { UserApprovedAt = userApprovedAt };
        var requirePlanApproval = (await GetWorkflowSettingsAsync(row.Project_Id, ct).ConfigureAwait(false)).RequirePlanApproval;
        var hasPassedExplain = state.Column == Column.Explain
            && await HasPassedExplainAsync(c, null, ticketId, currentTicket?.Version, state.Revision, ct).ConfigureAwait(false);
        var waiting = await c.QueryFirstOrDefaultAsync<(string? Waiting, string? Detail)>(new CommandDefinition(
            "SELECT waiting, waiting_detail FROM ticket_workflow WHERE ticket_id = @ticketId", new
            {
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return new WorkflowDto(row.Ticket_Id, row.Project_Id, state.Column, state.Substate, state.Reason, state.Detail, state.Revision, Budget(state),
            row.Workspace_Path, row.Workspace_Mode switch
            {
                "worktree" => WorkspaceMode.Worktree,
                "localBranch" => WorkspaceMode.LocalBranch,
                _ => null,
            }, row.Branch, KindOf(row.Code_Provider), KindOf(row.Review_Provider), steps, ac, plan, reviews,
            WorkflowDecider.AllowedActions(state, hasScope, hasApprovedPlan, hasPassedExplain, requirePlanApproval, userApprovedAt is not null))
        {
            Requests = requests,
            Tests = tests,
            Explain = explain,
            SkippedSteps = state.Skipped.Columns(),
            SignInRestored = state.Reason == WorkflowReasons.AuthExpired && state.Detail == SignedInRetryDetail,
            Waiting = waiting.Waiting,
            WaitingDetail = waiting.Detail,
            ImplementAfterReview = state.Implement?.Source,
            PendingTicketVersion = state.PendingTicketVersion,
            BaseBranch = row.Base_Branch,
            BaseSha = row.Base_Sha,
            CodeModel = row.Code_Model,
            CodeEffort = row.Code_Effort,
            ReviewModel = row.Review_Model,
            ReviewEffort = row.Review_Effort,
            Team = IsPersistedConfigured(row) ? row.Team : await GetProjectTeamAsync(row.Project_Id, ct).ConfigureAwait(false),
            Lead = await ReadLeadAsync(c, row, ct).ConfigureAwait(false),
            TeamRun = await ReadTeamRunAsync(c, ticketId, state.Revision, ct).ConfigureAwait(false),
        };
    }

    private static async Task<List<TestResultDto>> ReadTestsAsync(Microsoft.Data.Sqlite.SqliteConnection c, string ticketId, CancellationToken ct)
    {
        var results = (await c.QueryAsync<TestRow>(new CommandDefinition(
            """
            SELECT id, revision, status, detail, fingerprint_start, fingerprint_end, started_at, ended_at, cause, cause_detail, cause_source
            FROM test_results WHERE ticket_id = @ticketId ORDER BY started_at DESC, rowid DESC LIMIT 5
            """, new
            {
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false)).ToList();
        if (results.Count == 0)
        {
            return [];
        }

        var commands = (await c.QueryAsync<TestCommandRow>(new CommandDefinition(
            """
            SELECT test_result_id, name, command, required, exit_code, timed_out, duration_ms, output, tests_json,
                cause, cause_detail, cause_source
            FROM test_command_results WHERE test_result_id IN @ids ORDER BY sort
            """, new
            {
                ids = results.Select(r => r.Id).ToArray(),
            }, cancellationToken: ct)).ConfigureAwait(false)).ToLookup(r => r.Test_Result_Id);
        // Newest first, so the newest run has the highest number.
        var total = await c.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM test_results WHERE ticket_id = @ticketId", new
        {
            ticketId,
        }, cancellationToken: ct)).ConfigureAwait(false);
        // Every workflow change sends this payload, so only the latest finished run brings tests, and not all of them.
        var latest = results.FirstOrDefault(r => r.Status != "running")?.Id;
        var cases = latest is null ? [] : await TestReportQueries.PayloadCasesAsync(c, latest, ct).ConfigureAwait(false);
        var evidence = latest is null ? [] : await TestReportQueries.RunEvidenceAsync(c, latest, ct).ConfigureAwait(false);
        return [.. results.Select((r, index) => new TestResultDto(r.Id, (int)r.Revision, r.Status, r.Detail, r.Fingerprint_Start, r.Fingerprint_End, r.Started_At,
            r.Ended_At, [.. commands[r.Id].Select(x => new TestCommandResultDto(x.Name, x.Command, x.Required == 1, (int?)x.Exit_Code, x.Timed_Out == 1,
                x.Duration_Ms, x.Output)
            {
                Tests = TestReportQueries.Summary(x.Tests_Json),
                Cause = x.Cause,
                CauseDetail = x.Cause_Detail,
                CauseSource = x.Cause_Source,
            })])
        {
            RunNumber = total - index,
            Cases = r.Id == latest ? cases : [],
            Evidence = r.Id == latest ? evidence : [],
            Cause = r.Cause,
            CauseDetail = r.Cause_Detail,
            CauseSource = r.Cause_Source,
        })];
    }

    private sealed record CardRow(string Ticket_Id, string Col, string Substate, string? Reason, long Revision, string? Branch, string? Code_Provider,
        string? Code_Model, string? Code_Effort, string? Review_Provider, string? Review_Model, string? Review_Effort, string? Last_Test,
        string? Last_Review, long Updated_At, string? Delivery, string? Waiting, string? Waiting_Detail, string? Detail,
        string? Workspace_Mode, long Skipped_Steps);

    public async Task<IReadOnlyList<WorkflowCardDto>> ListCardsAsync(string projectId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<CardRow>(new CommandDefinition(
            """
            SELECT w.ticket_id, w.col, w.substate, w.reason, w.revision, w.branch, w.code_provider, w.code_model, w.code_effort,
                w.review_provider, w.review_model, w.review_effort,
                (SELECT t.status FROM test_results t WHERE t.ticket_id = w.ticket_id ORDER BY t.started_at DESC, t.rowid DESC LIMIT 1) AS last_test,
                (SELECT r.effective FROM review_results r WHERE r.ticket_id = w.ticket_id AND r.kind = 'code'
                 ORDER BY r.created_at DESC, r.rowid DESC LIMIT 1) AS last_review,
                w.updated_at, w.delivery, w.waiting, w.waiting_detail, w.detail, w.workspace_mode, w.skipped_steps
            FROM ticket_workflow w WHERE w.project_id = @projectId AND COALESCE(w.reason, '') <> 'ticketRemoved'
            """, new
            {
                projectId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return [.. rows.Select(r => new WorkflowCardDto(r.Ticket_Id, ColumnOf(r.Col), SubstateOf(r.Substate), r.Reason, (int)r.Revision, r.Branch,
            KindOf(r.Code_Provider), r.Last_Test, r.Last_Review, r.Updated_At)
        {
            WorkspaceMode = r.Workspace_Mode,
            SkippedSteps = ((SkippedSteps)r.Skipped_Steps).Columns(),
            Delivery = r.Delivery,
            SignInRestored = r.Reason == WorkflowReasons.AuthExpired && r.Detail == SignedInRetryDetail,
            Waiting = r.Waiting,
            WaitingDetail = r.Waiting_Detail,
            CodeModel = r.Code_Model,
            CodeEffort = r.Code_Effort,
            ReviewProvider = KindOf(r.Review_Provider),
            ReviewModel = r.Review_Model,
            ReviewEffort = r.Review_Effort,
        })];
    }

    private RetryBudgetDto Budget(WorkflowState s) =>
        new(s.Used.Testing, s.Used.CodeReview, s.Used.Implementation, options.Limits);

    /// <summary>The AC of the requested (or latest) ticket version (confirmed, or proposed when <paramref name="confirmedOnly"/> is false).</summary>
    internal async Task<WorkflowAcDto?> ReadAcAsync(string ticketId, bool confirmedOnly, int? ticketVersion = null, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var versionClause = ticketVersion is not null
            ? "AND ticket_version = @ticketVersion"
            : "AND ticket_version = (SELECT MAX(ticket_version) FROM workflow_ac WHERE ticket_id = @ticketId)";
        var row = await c.QueryFirstOrDefaultAsync<AcRow>(new CommandDefinition(
            $"""
             SELECT ticket_version, source, status, items_json FROM workflow_ac WHERE ticket_id = @ticketId
             {versionClause}
             {(confirmedOnly ? "AND status = 'confirmed'" : "")} ORDER BY ticket_version DESC LIMIT 1
             """, new
            {
                ticketId,
                ticketVersion,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return row is null ? null : new WorkflowAcDto((int)row.Ticket_Version, row.Source, row.Status, Parse<List<AcItemDto>>(row.Items_Json));
    }

    internal async Task<ExplainResultDto?> ReadExplainAsync(string ticketId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var row = await c.QueryFirstOrDefaultAsync<ExplainRow>(new CommandDefinition(
            """
            SELECT id, step_run_id, ticket_version, revision, summary, questions_json, notes_json, created_at
            FROM explain_results WHERE ticket_id = @ticketId ORDER BY created_at DESC, rowid DESC LIMIT 1
            """, new
            {
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return row is null
            ? null
            : new ExplainResultDto(row.Id, row.Step_Run_Id, (int)row.Ticket_Version, (int)row.Revision, row.Summary,
                Parse<List<string>>(row.Questions_Json), Parse<List<string>>(row.Notes_Json), row.Created_At);
    }

    /// <summary>Latest plan with the given status (or the latest non-superseded one when null).</summary>
    internal async Task<PlanDto?> ReadPlanAsync(string ticketId, string? status, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var row = await c.QueryFirstOrDefaultAsync<PlanRow>(new CommandDefinition(
            $"""
             SELECT id, version, ticket_version, markdown, ac_mapping_json, hash, status, created_by, created_at, approved_at FROM plans
             WHERE ticket_id = @ticketId AND {(status is null ? "status <> 'superseded'" : "status = @status")} ORDER BY version DESC LIMIT 1
             """, new
            {
                ticketId,
                status,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return row is null
            ? null
            : new PlanDto(row.Id, (int)row.Version, (int)row.Ticket_Version, row.Markdown, Parse<List<PlanAcMappingDto>>(row.Ac_Mapping_Json), row.Hash,
                row.Status, row.Created_By, row.Created_At, row.Approved_At);
    }

    private static T Parse<T>(string json) => JsonSerializer.Deserialize<T>(json, EventEnvelope.Json)!;
}
