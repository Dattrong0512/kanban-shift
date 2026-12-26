using Dapper;
using KanbanShift.Modules.Automation.Contracts;
using KanbanShift.Modules.FormalVerification.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Workflow;

/// <summary>
/// D37: the last gate before Done. The review has passed and stays valid while Z3 checks the rules, so nobody reviews twice. The verification
/// starts only then: it would be wasted on code that the review sends back.
/// </summary>
internal sealed partial class WorkflowEngine
{
    private IFormalVerification? Formal => options.FormalRequired ? services?.GetService<IFormalVerification>() : null;

    /// <summary>Why the ticket cannot be Done yet, or null when the formal verification allows it.</summary>
    private async Task<StepOutcome?> FormalProblemAsync(string ticketId)
    {
        if (Formal is not { } formal)
        {
            return null;
        }

        try
        {
            var verdict = await formal.JudgeAsync(ticketId).ConfigureAwait(false);
            return verdict.AllowsDone
                ? null
                : new StepOutcome(OutcomeKind.NeedsProof, verdict.State is FormalStates.Missing or FormalStates.Running
                    ? WorkflowReasons.FormalRunning
                    : WorkflowReasons.FormalDecision, verdict.State == FormalStates.Missing ? "Z3 checks the rules of this ticket." : verdict.Detail);
        }
        catch (FormalVerificationException ex)
        {
            return new StepOutcome(OutcomeKind.NeedsProof, WorkflowReasons.FormalDecision, ex.Message);
        }
    }

    /// <summary>Called in the background after the review; it must not throw.</summary>
    private async Task StartFormalAsync(string ticketId)
    {
        try
        {
            await Formal!.EnsureStartedAsync(ticketId).ConfigureAwait(false);
            await CheckFormalAsync(ticketId).ConfigureAwait(false);
        }
        catch (FormalVerificationException ex) when (ex.Code == "formal_running")
        {
            // It reports its result itself.
        }
        catch (FormalVerificationException ex)
        {
            await SettleFormalAsync(ticketId, new StepOutcome(OutcomeKind.NeedsProof, WorkflowReasons.FormalDecision, ex.Message)).ConfigureAwait(false);
        }
    }

    /// <summary>A verification started or ended, or the app starts again. Called in the background; it must not throw.</summary>
    internal async Task CheckFormalAsync(string ticketId)
    {
        if (Formal is not { } formal || (await ReadRowAsync(ticketId, default).ConfigureAwait(false)) is not { } row || !WorkflowDecider.WaitsForProof(row.State))
        {
            return;
        }

        FormalVerdict verdict;
        try
        {
            verdict = await formal.JudgeAsync(ticketId).ConfigureAwait(false);
        }
        catch (FormalVerificationException)
        {
            return; // The ticket is gone.
        }

        await SettleFormalAsync(ticketId, verdict.State switch
        {
            FormalStates.Passed or FormalStates.Waived => new StepOutcome(OutcomeKind.Passed),
            FormalStates.Running => new StepOutcome(OutcomeKind.NeedsProof, WorkflowReasons.FormalRunning, verdict.Detail),
            _ => new StepOutcome(OutcomeKind.NeedsProof, WorkflowReasons.FormalDecision, verdict.Detail),
        }, verdict.Fingerprint).ConfigureAwait(false);
    }

    private async Task SettleFormalAsync(string ticketId, StepOutcome outcome, string? checkedCode = null)
    {
        try
        {
            var decision = await ExecuteAsync(ticketId, new FormalSettledCommand(outcome), "formal", "system", null, default,
                adjustCommand: async (c, tx, row, command) =>
                {
                    if (outcome.Kind != OutcomeKind.Passed || !WorkflowDecider.WaitsForProof(row.State))
                    {
                        return command;
                    }

                    // The verification and the review must be about the same code.
                    var (runId, reviewed) = await c.QueryFirstOrDefaultAsync<(string? RunId, string? Reviewed)>(new CommandDefinition(
                        """
                        SELECT step_run_id, fingerprint_end FROM review_results WHERE ticket_id = @ticketId AND kind = 'code'
                        ORDER BY created_at DESC, rowid DESC LIMIT 1
                        """, new
                        {
                            ticketId,
                        }, tx)).ConfigureAwait(false);
                    var problem = runId is null
                        ? "There is no code review."
                        : reviewed != checkedCode
                            ? "Files changed after the review."
                            : await FinalCodeReviewEvidenceProblemInTxAsync(c, tx, row, (int)row.Revision, runId).ConfigureAwait(false);
                    return problem is null
                        ? command
                        : new FormalSettledCommand(new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.TestEvidenceStale, problem + " Run the tests again."));
                }).ConfigureAwait(false);
            if (decision is { Changed: true, State.Column: Column.Done } && await ReadRowAsync(ticketId, default).ConfigureAwait(false) is { Workspace_Path: { } path } done)
            {
                await automation.FireAsync("AfterWorkflowComplete", new AutomationContext(done.Project_Id, ticketId, path, "done")).ConfigureAwait(false);
            }
        }
        catch (WorkflowException ex)
        {
            log.LogDebug("The formal verification of ticket {Ticket} was not applied: {Code}", ticketId, ex.Code);
        }
    }

    /// <summary>The user says why the verification does not apply to this code. The reason is kept with the ticket.</summary>
    public async Task<WorkflowDto> WaiveFormalAsync(string ticketId, string? reason, CancellationToken ct = default)
    {
        if (await ReadRowAsync(ticketId, ct).ConfigureAwait(false) is not { } row || !WorkflowDecider.WaitsForProof(row.State) || Formal is not { } formal)
        {
            throw new WorkflowException("not_awaiting_formal", "This ticket is not waiting for the formal verification.");
        }

        try
        {
            await formal.WaiveAsync(ticketId, reason ?? "", ct).ConfigureAwait(false);
        }
        catch (FormalVerificationException ex)
        {
            throw new WorkflowException(ex.Code, ex.Message);
        }

        await CheckFormalAsync(ticketId).ConfigureAwait(false);
        return (await GetAsync(ticketId, ct).ConfigureAwait(false))!;
    }
}
