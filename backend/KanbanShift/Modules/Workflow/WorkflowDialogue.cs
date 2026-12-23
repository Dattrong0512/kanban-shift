using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Data.Sqlite;

namespace KanbanShift.Modules.Workflow;

/// <summary>D11 review dialogue, storage side: open findings per step, producer responses, review questions and the user's answers.</summary>
internal sealed partial class WorkflowEngine
{
    private sealed record DialogueReviewRow(string Id, string Step_Run_Id, string Effective, string Findings_Json, string Followups_Json);

    private sealed record ResponseRow(string Finding_Responses_Json);

    private sealed record AnsweredRow(string Questions_Json, string Answers_Json);

    private sealed record QuestionRow(string Id, long Revision, string? Summary, string Gate_Problems_Json, string Questions_Json);

    private static string ReviewKind(Column step) => step is Column.Plan or Column.PlanReview ? "plan" : "code";

    private static Column ProducerOf(Column step) => step is Column.Plan or Column.PlanReview ? Column.Plan : Column.Implement;

    /// <summary>
    /// What a step of the dialogue starts with. Producers: the last review's open findings, unless a producing run already answered
    /// them. Reviews: the same findings with the producer's latest responses. Both: the user's decisions in this revision.
    /// </summary>
    private async Task<(List<FindingThreadDto> Open, List<UserDecision> Decisions)> ReadDialogueAsync(string ticketId, Column step, int revision)
    {
        if (step is not (Column.Plan or Column.PlanReview or Column.Implement or Column.CodeReview))
        {
            return ([], []);
        }

        var kind = ReviewKind(step);
        await using var c = await db.OpenReadAsync().ConfigureAwait(false);
        var decisions = new List<UserDecision>();
        var answered = await c.QueryAsync<AnsweredRow>(new CommandDefinition(
            """
            SELECT questions_json, answers_json FROM review_results
            WHERE ticket_id = @ticketId AND kind = @kind AND revision = @revision AND answers_json IS NOT NULL ORDER BY created_at, rowid
            """, new
            {
                ticketId,
                kind,
                revision,
            })).ConfigureAwait(false);
        foreach (var a in answered)
        {
            var questions = Parse<List<ReviewQuestionDto>>(a.Questions_Json);
            foreach (var answer in Parse<List<ReviewAnswerDto>>(a.Answers_Json))
            {
                var q = questions.FirstOrDefault(x => x.Id == answer.FindingId);
                decisions.Add(new UserDecision(answer.FindingId, q?.Text ?? "", answer.Answer));
            }
        }

        // Runs are ordered by insertion (rowid), not by clock: timestamps can tie. Only a review that judged something counts (invalid / stale ones did not); after a passed review nothing is open.
        var last = await c.QueryFirstOrDefaultAsync<DialogueReviewRow>(new CommandDefinition(
            """
            SELECT id, step_run_id, effective, findings_json, followups_json FROM review_results
            WHERE ticket_id = @ticketId AND kind = @kind AND revision = @revision AND effective IN ('passed', 'rejected')
            ORDER BY created_at DESC, rowid DESC LIMIT 1
            """, new
            {
                ticketId,
                kind,
                revision,
            })).ConfigureAwait(false);
        if (last is null || last.Effective == "passed")
        {
            return ([], decisions);
        }

        var open = ReviewDialogue.OpenSet(Parse<List<ReviewFindingDto>>(last.Findings_Json), Parse<List<FindingFollowupDto>>(last.Followups_Json));
        var responses = (await c.QueryAsync<ResponseRow>(new CommandDefinition(
            """
            SELECT finding_responses_json FROM step_runs
            WHERE ticket_id = @ticketId AND step = @producer AND revision = @revision AND status = 'succeeded'
              AND finding_responses_json IS NOT NULL
              AND rowid > (SELECT rowid FROM step_runs WHERE id = @reviewRun)
            ORDER BY rowid
            """, new
            {
                ticketId,
                producer = ColumnDb(ProducerOf(step)),
                revision,
                reviewRun = last.Step_Run_Id,
            })).ConfigureAwait(false)).Select(r => (IReadOnlyList<FindingResponseDto>)Parse<List<FindingResponseDto>>(r.Finding_Responses_Json)).ToList();
        var review = step is Column.PlanReview or Column.CodeReview;
        if (!review && responses.Count > 0)
        {
            return ([], decisions); // Already answered (e.g. Implement again after failed tests).
        }

        var merged = ReviewDialogue.Merge(responses);
        return ([.. open.Select(f => new FindingThreadDto(f, review ? merged.FirstOrDefault(r => string.Equals(r.Id, f.Id, StringComparison.OrdinalIgnoreCase)) : null))],
            decisions);
    }

    /// <summary>Highest F-n id given to any finding of this ticket so far. Step runs still name findings of deleted plan reviews (D16).</summary>
    private async Task<int> LastFindingNumberAsync(string ticketId)
    {
        await using var c = await db.OpenReadAsync().ConfigureAwait(false);
        var all = await c.QueryAsync<string>(new CommandDefinition("SELECT findings_json FROM review_results WHERE ticket_id = @ticketId", new
        {
            ticketId,
        })).ConfigureAwait(false);
        var threads = await c.QueryAsync<string>(new CommandDefinition(
            "SELECT open_findings_json FROM step_runs WHERE ticket_id = @ticketId AND open_findings_json <> '[]'", new
            {
                ticketId,
            })).ConfigureAwait(false);
        return ReviewDialogue.LastNumber(all.SelectMany(j => Parse<List<ReviewFindingDto>>(j)).Select(f => f.Id)
            .Concat(threads.SelectMany(Threads).Select(t => t.Finding.Id)));
    }

    private Task<int> SaveResponsesAsync(string runId, IReadOnlyList<FindingResponseDto> responses) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition("UPDATE step_runs SET finding_responses_json = @json WHERE id = @runId", new
        {
            runId,
            json = StepContracts.Json(responses),
        }, tx)));

    /// <summary>
    /// D11: the user answers the open review questions; the producing step runs again with the feedback and the decisions. With
    /// <see cref="AnswerReviewRequest.Implement"/> the revised plan may also go straight to code once its review passes. The answer counts only
    /// for what the user was looking at; sending the same one twice changes nothing the second time.
    /// </summary>
    public async Task<WorkflowDto> AnswerAsync(string ticketId, AnswerReviewRequest request, CancellationToken ct = default)
    {
        if (request is { Implement: true, Target: null })
        {
            throw new WorkflowException("invalid_answer", "Say which plan and review the answers are for before allowing the implementation.");
        }

        try
        {
            await SubmitAnswerAsync(ticketId, request, ct).ConfigureAwait(false);
        }
        catch (WorkflowException) when (request.Implement)
        {
            if (!await AlreadyAnsweredAsync(ticketId, request, ct).ConfigureAwait(false))
            {
                throw;
            }
        }

        return (await GetAsync(ticketId, ct).ConfigureAwait(false))!;
    }

    private async Task SubmitAnswerAsync(string ticketId, AnswerReviewRequest request, CancellationToken ct)
    {
        var row = await ReadRowAsync(ticketId, ct).ConfigureAwait(false) ?? throw new WorkflowException("not_started", "This ticket has not been started.");
        QuestionRow? pending;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            pending = await c.QueryFirstOrDefaultAsync<QuestionRow>(new CommandDefinition(
                """
                SELECT id, revision, summary, gate_problems_json, questions_json FROM review_results
                WHERE ticket_id = @ticketId AND questions_json <> '[]' AND answers_json IS NULL ORDER BY created_at DESC, rowid DESC LIMIT 1
                """, new
                {
                    ticketId,
                }, cancellationToken: ct)).ConfigureAwait(false);
        }

        var target = request.Target;
        if (target is not null && (target.ReviewId != pending?.Id || target.Revision != row.Revision))
        {
            throw new WorkflowException("stale_answer", WorkflowDecider.StaleAnswer);
        }

        if (pending is null || pending.Revision != row.Revision)
        {
            throw new WorkflowException("not_awaiting_answer", "This ticket is not waiting for answers to review questions.");
        }

        var valid = ReviewDialogue.ValidateAnswers(Parse<List<ReviewQuestionDto>>(pending.Questions_Json), request.Answers);
        var note = StepContracts.Feedback(pending.Summary ?? "", Parse<List<string>>(pending.Gate_Problems_Json));
        var command = new AnswerCommand(note, request.Implement ? target?.TicketVersion : null);
        await ExecuteAsync(ticketId, command, request.Implement ? "answerImplement" : "answer", "user", async (c, tx, current) =>
        {
            // Checked again under the write lock: the ticket, the plan or another tab may have moved on in the meantime.
            if (target is not null && (current.Revision != target.Revision || !await IsCurrentTargetAsync(c, tx, ticketId, target, ct).ConfigureAwait(false)))
            {
                throw new WorkflowException("stale_answer", WorkflowDecider.StaleAnswer);
            }

            var saved = await c.ExecuteAsync(new CommandDefinition(
                "UPDATE review_results SET answers_json = @json WHERE id = @id AND answers_json IS NULL", new
                {
                    id = pending.Id,
                    json = StepContracts.Json(valid),
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            if (saved != 1)
            {
                throw new WorkflowException("not_awaiting_answer", "These review questions are already answered.");
            }
        }, ct).ConfigureAwait(false);
    }

    /// <summary>The review judged the plan the user saw, for the ticket version the user saw, and that plan is still the latest one.</summary>
    private static async Task<bool> IsCurrentTargetAsync(SqliteConnection c, SqliteTransaction tx, string ticketId, AnswerTargetDto target, CancellationToken ct) =>
        await c.ExecuteScalarAsync<long>(new CommandDefinition(
            """
            SELECT COUNT(*) FROM review_results r
            WHERE r.id = @ReviewId AND r.ticket_id = @ticketId AND r.ticket_version = @TicketVersion AND r.plan_version = @PlanVersion
                AND (r.kind = 'code' OR r.plan_version = (SELECT MAX(version) FROM plans WHERE ticket_id = @ticketId AND status <> 'superseded'))
            """, new
            {
                ticketId,
                target.ReviewId,
                target.TicketVersion,
                target.PlanVersion,
            }, tx, cancellationToken: ct)).ConfigureAwait(false) == 1;

    /// <summary>A repeated submit (double click, retried request): these answers already started the plan with permission to implement.</summary>
    private async Task<bool> AlreadyAnsweredAsync(string ticketId, AnswerReviewRequest request, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var answered = await c.QueryFirstOrDefaultAsync<AnsweredRow>(new CommandDefinition(
            """
            SELECT questions_json, answers_json FROM review_results r
            WHERE r.id = @ReviewId AND r.ticket_id = @ticketId AND r.revision = @Revision AND r.ticket_version = @TicketVersion
                AND r.plan_version = @PlanVersion AND r.answers_json IS NOT NULL
                AND EXISTS(SELECT 1 FROM workflow_transitions t WHERE t.ticket_id = r.ticket_id AND t.revision = r.revision AND t.cause = 'answerImplement')
            """, new
            {
                ticketId,
                request.Target!.ReviewId,
                request.Target.Revision,
                request.Target.TicketVersion,
                request.Target.PlanVersion,
            }, cancellationToken: ct)).ConfigureAwait(false);
        if (answered is null)
        {
            return false;
        }

        try
        {
            return StepContracts.Json(ReviewDialogue.ValidateAnswers(Parse<List<ReviewQuestionDto>>(answered.Questions_Json), request.Answers)) == answered.Answers_Json;
        }
        catch (WorkflowException)
        {
            return false;
        }
    }

    private static List<FindingThreadDto> Threads(string json) => JsonSerializer.Deserialize<List<FindingThreadDto>>(json, EventEnvelope.Json) ?? [];
}
