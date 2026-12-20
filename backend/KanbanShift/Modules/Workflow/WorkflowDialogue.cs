using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Modules.Workflow.Contracts;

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

    /// <summary>Highest F-n id given to any finding of this ticket so far.</summary>
    private async Task<int> LastFindingNumberAsync(string ticketId)
    {
        await using var c = await db.OpenReadAsync().ConfigureAwait(false);
        var all = await c.QueryAsync<string>(new CommandDefinition("SELECT findings_json FROM review_results WHERE ticket_id = @ticketId", new
        {
            ticketId,
        })).ConfigureAwait(false);
        return ReviewDialogue.LastNumber(all.SelectMany(j => Parse<List<ReviewFindingDto>>(j)).Select(f => f.Id));
    }

    private Task<int> SaveResponsesAsync(string runId, IReadOnlyList<FindingResponseDto> responses) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition("UPDATE step_runs SET finding_responses_json = @json WHERE id = @runId", new
        {
            runId,
            json = StepContracts.Json(responses),
        }, tx)));

    /// <summary>D11: the user answers the open review questions; the producing step runs again with the feedback and the decisions.</summary>
    public async Task<WorkflowDto> AnswerAsync(string ticketId, IReadOnlyList<ReviewAnswerDto>? answers, CancellationToken ct = default)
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

        if (pending is null || pending.Revision != row.Revision)
        {
            throw new WorkflowException("not_awaiting_answer", "This ticket is not waiting for answers to review questions.");
        }

        var valid = ReviewDialogue.ValidateAnswers(Parse<List<ReviewQuestionDto>>(pending.Questions_Json), answers);
        var note = StepContracts.Feedback(pending.Summary ?? "", Parse<List<string>>(pending.Gate_Problems_Json));
        await ExecuteAsync(ticketId, new AnswerCommand(note), "answer", "user", (c, tx, _) => c.ExecuteAsync(new CommandDefinition(
            "UPDATE review_results SET answers_json = @json WHERE id = @id AND answers_json IS NULL", new
            {
                id = pending.Id,
                json = StepContracts.Json(valid),
            }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
        return (await GetAsync(ticketId, ct).ConfigureAwait(false))!;
    }

    private static List<FindingThreadDto> Threads(string json) => JsonSerializer.Deserialize<List<FindingThreadDto>>(json, EventEnvelope.Json) ?? [];
}
