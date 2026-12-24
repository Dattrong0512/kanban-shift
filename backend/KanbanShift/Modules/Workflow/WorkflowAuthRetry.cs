using System.Collections.Concurrent;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Workflow;

/// <summary>
/// D5: a step that fails with an expired sign-in is retried on its own when the provider's official status command still
/// reports the CLI as signed in (for example two CLI processes raced to refresh the same token). Only a confirmed
/// signed-out state, an API key profile, or a repeated failure stops the step and asks the user.
/// Also coordinates bounded automatic model/provider fallback (at most 2 switches per step attempt) when a model
/// or provider fails and another ready signed-in model/provider is configured.
/// </summary>
internal sealed partial class WorkflowEngine
{
    private const int MaxAuthRetries = 1;
    internal const int MaxModelFallbackSwitches = 2;

    private sealed class FallbackTracker
    {
        public Lock Sync { get; } = new();

        public int SwitchCount { get; set; }

        public HashSet<string> Tried { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    internal sealed record ModelFallbackResult(
        ProviderKind Provider,
        string? Model,
        bool SwitchedProvider,
        string Note);

    private readonly ConcurrentDictionary<string, int> _authRetries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, FallbackTracker> _modelFallbacks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _pendingFallbackNotes = new(StringComparer.Ordinal);

    private static string AuthRetryKey(string ticketId, int revision, Column step) => $"{ticketId}:{revision}:{ColumnDb(step)}";

    private void ResetAuthRetries(string ticketId, int revision, Column step) =>
        _authRetries.TryRemove(AuthRetryKey(ticketId, revision, step), out _);

    private void ResetModelFallbacks(string ticketId, int revision, Column step)
    {
        var key = AuthRetryKey(ticketId, revision, step);
        _modelFallbacks.TryRemove(key, out _);
        _pendingFallbackNotes.TryRemove(key, out _);
    }

    private void ResetAllModelFallbacksForTicket(string ticketId)
    {
        var prefix = ticketId + ":";
        foreach (var key in _modelFallbacks.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal))
            {
                _modelFallbacks.TryRemove(key, out _);
            }
        }

        foreach (var key in _pendingFallbackNotes.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal))
            {
                _pendingFallbackNotes.TryRemove(key, out _);
            }
        }
    }

    private string? TakePendingFallbackNote(string ticketId, int revision, Column step) =>
        _pendingFallbackNotes.TryRemove(AuthRetryKey(ticketId, revision, step), out var note) ? note : null;

    private static readonly string[] UnrefreshableAuthMarkers =
    [
        "OAuth session expired",
        "OAuth token has expired",
        "could not be refreshed",
        "refresh_token",
        "refresh token",
        "please log in again",
        "log in again",
        "not logged in",
        "session has expired",
        "token has expired",
        "invalid_grant",
        "re-authenticate",
        "reauthenticate",
        "please obtain a new token",
    ];

    internal static bool IsUnrefreshableAuthError(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return false;
        }

        foreach (var marker in UnrefreshableAuthMarkers)
        {
            if (detail.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Re-checks the sign-in with the provider's own CLI. True when the step should be retried automatically.</summary>
    private async Task<bool> ShouldAutoRetryAfterAuthFailureAsync(string sessionId, string ticketId, int revision, Column step,
        string? failureDetail = null)
    {
        if (IsUnrefreshableAuthError(failureDetail))
        {
            log.LogInformation("Sign-in failure on {Step}: provider reported unrefreshable OAuth/token expiry; skipping automatic retry.", ColumnDb(step));
            return false;
        }

        var attempts = _authRetries.AddOrUpdate(AuthRetryKey(ticketId, revision, step), 1, (_, n) => n + 1);
        if (attempts > MaxAuthRetries)
        {
            return false;
        }

        try
        {
            var session = await sessions.GetAsync(sessionId).ConfigureAwait(false);
            if (session is null || session.Provider is not (ProviderKind.ClaudeCode or ProviderKind.Codex))
            {
                return false;
            }

            if (IsUnrefreshableAuthError(session.StatusDetail))
            {
                log.LogInformation("Sign-in failure on {Step}: session recorded unrefreshable OAuth/token expiry; skipping automatic retry.", ColumnDb(step));
                return false;
            }

            var status = await providerRegistry.CheckAuthAsync(session.Provider).ConfigureAwait(false);
            var profile = session.ProfileId is null
                ? status.Profiles.FirstOrDefault(p => p.IsDefault)
                : status.Profiles.FirstOrDefault(p => p.Id == session.ProfileId);
            if (profile is null || profile.AuthMode != ProfileAuthMode.Subscription)
            {
                return false;
            }

            var signedIn = status.Auth.State == AuthState.LoggedIn;
            log.LogInformation("Sign-in failure on {Step}: the CLI reports {State}; automatic retry {Attempt}/{Max} {Decision}.",
                ColumnDb(step), status.Auth.State, attempts, MaxAuthRetries, signedIn ? "scheduled" : "skipped");
            return signedIn;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Could not re-check the provider sign-in: {Type}", ex.GetType().Name);
            return false;
        }
    }

    /// <summary>
    /// Attempts a bounded automatic fallback to another advertised model on the same signed-in provider
    /// (for model-specific errors) or another ready signed-in provider (for provider-wide errors or after
    /// same-provider models are exhausted). Returns null when no safe fallback exists or the per-step cap
    /// (<see cref="MaxModelFallbackSwitches"/>) has been reached.
    /// </summary>
    private async Task<ModelFallbackResult?> TryAutoSwitchModelAsync(
        string ticketId,
        int revision,
        Column step,
        string? sessionId,
        ProviderKind? knownProvider,
        string? knownProfileId,
        string? knownModel,
        string? failureCode,
        string? failureDetail,
        bool isSessionFailed,
        CancellationToken ct = default)
    {
        var trigger = ModelFallbackSelector.ClassifyFailure(failureCode, failureDetail, isSessionFailed);
        if (trigger == FallbackTrigger.None)
        {
            return null;
        }

        var row = await ReadRowAsync(ticketId, ct).ConfigureAwait(false);
        if (row is null || row.Revision != revision || ColumnOf(row.Col) != step || row.Substate != "running")
        {
            return null;
        }

        if (KindOf(row.Code_Provider) is not { } codeProvider)
        {
            return null;
        }

        var isReviewStep = step is Column.PlanReview or Column.CodeReview;
        var rowProvider = isReviewStep ? KindOf(row.Review_Provider) ?? codeProvider : codeProvider;
        var rowProfile = isReviewStep && row.Review_Provider is not null ? row.Review_Profile_Id : row.Code_Profile_Id;
        string? rowModel;
        if (isReviewStep)
        {
            rowModel = row.Review_Provider is not null || row.Review_Model is not null
                ? row.Review_Model
                : row.Code_Model;
        }
        else
        {
            rowModel = row.Code_Model;
        }

        KanbanShift.Modules.Sessions.Contracts.SessionDto? session = null;
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            try
            {
                session = await sessions.GetAsync(sessionId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogDebug("Could not inspect session {Session} before model fallback: {Type}", sessionId, ex.GetType().Name);
            }
        }

        var currentProvider = knownProvider ?? session?.Provider ?? rowProvider;
        var currentProfileId = knownProfileId ?? session?.ProfileId ?? rowProfile;
        var currentModel = knownModel ?? (!string.IsNullOrWhiteSpace(session?.Model) ? session.Model : rowModel);

        var key = AuthRetryKey(ticketId, revision, step);
        var tracker = _modelFallbacks.GetOrAdd(key, _ => new FallbackTracker());
        HashSet<string> triedSnapshot;
        lock (tracker.Sync)
        {
            if (tracker.SwitchCount >= MaxModelFallbackSwitches)
            {
                return null;
            }

            tracker.Tried.Add(ModelFallbackSelector.PairKey(currentProvider, currentModel));
            if (!string.IsNullOrWhiteSpace(rowModel))
            {
                tracker.Tried.Add(ModelFallbackSelector.PairKey(currentProvider, rowModel));
            }

            triedSnapshot = new HashSet<string>(tracker.Tried, StringComparer.OrdinalIgnoreCase);
        }

        IReadOnlyList<ProviderStatusDto> providers;
        try
        {
            providers = await providerRegistry.ListAsync(ct).ConfigureAwait(false);
        }
        catch (ProviderException)
        {
            return null;
        }

        var currentStatus = providers.FirstOrDefault(p => p.Kind == currentProvider);
        var resolvedDefault = ModelFallbackSelector.ResolveDefaultModel(currentStatus, currentProfileId);
        if (string.IsNullOrWhiteSpace(currentModel) && !string.IsNullOrWhiteSpace(resolvedDefault))
        {
            triedSnapshot.Add(ModelFallbackSelector.PairKey(currentProvider, resolvedDefault));
            lock (tracker.Sync)
            {
                tracker.Tried.Add(ModelFallbackSelector.PairKey(currentProvider, resolvedDefault));
            }
        }

        var candidate = ModelFallbackSelector.Select(new ModelFallbackRequest(
            currentProvider,
            currentProfileId,
            currentModel,
            failureCode,
            failureDetail,
            isReviewStep,
            isSessionFailed,
            providers,
            triedSnapshot,
            agentLauncher.CapabilitiesOf,
            Now()));
        if (candidate is null)
        {
            return null;
        }

        lock (tracker.Sync)
        {
            if (tracker.SwitchCount >= MaxModelFallbackSwitches)
            {
                return null;
            }

            tracker.SwitchCount++;
            tracker.Tried.Add(ModelFallbackSelector.PairKey(candidate.Provider, candidate.Model));
        }

        var oldModelForNote = !string.IsNullOrWhiteSpace(currentModel) ? currentModel : resolvedDefault;
        var note = ModelFallbackSelector.FormatSwitchNote(
            currentProvider,
            oldModelForNote,
            candidate.Provider,
            candidate.Model,
            candidate.Reason);
        var nextProviderDb = KindDb(candidate.Provider);
        var nextProfileId = candidate.SwitchedProvider ? null : candidate.ProfileId;
        var nextModel = AgentModel(candidate.Model);

        using var gateReference = _locks.Rent(ticketId);
        var gate = gateReference.Value;
        await RequestTiming.WaitForLockAsync(gate, ct).ConfigureAwait(false);
        (bool Persisted, long MaxStepRunRowId) persisted;
        try
        {
            persisted = await db.WriteAsync(async (c, tx) =>
            {
                var current = await c.QueryFirstOrDefaultAsync<Row>(new CommandDefinition(
                    $"SELECT {Columns} FROM ticket_workflow WHERE ticket_id = @ticketId",
                    new
                    {
                        ticketId,
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                if (current is null
                    || current.Revision != revision
                    || ColumnOf(current.Col) != step
                    || current.Substate != "running")
                {
                    return (Persisted: false, MaxStepRunRowId: 0L);
                }

                var maxStepRunRowId = await c.ExecuteScalarAsync<long>(new CommandDefinition(
                    "SELECT COALESCE(MAX(rowid), 0) FROM step_runs WHERE ticket_id = @ticketId",
                    new
                    {
                        ticketId,
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                var now = Now();

                if (isReviewStep)
                {
                    await c.ExecuteAsync(new CommandDefinition(
                        """
                        UPDATE ticket_workflow
                        SET review_provider = @provider,
                            review_profile_id = @profileId,
                            review_model = @model,
                            review_effort = NULL,
                            detail = @detail,
                            updated_at = @now
                        WHERE ticket_id = @ticketId
                        """,
                        new
                        {
                            ticketId,
                            provider = nextProviderDb,
                            profileId = nextProfileId,
                            model = nextModel,
                            detail = note,
                            now,
                        }, tx, cancellationToken: ct)).ConfigureAwait(false);
                }
                else
                {
                    await c.ExecuteAsync(new CommandDefinition(
                        """
                        UPDATE ticket_workflow
                        SET code_provider = @provider,
                            code_profile_id = @profileId,
                            code_model = @model,
                            code_effort = NULL,
                            detail = @detail,
                            updated_at = @now
                        WHERE ticket_id = @ticketId
                        """,
                        new
                        {
                            ticketId,
                            provider = nextProviderDb,
                            profileId = nextProfileId,
                            model = nextModel,
                            detail = note,
                            now,
                        }, tx, cancellationToken: ct)).ConfigureAwait(false);
                }

                await EventStore.AppendAsync(c, tx, EventEnvelope.Create(WorkflowEvents.Changed, new
                {
                    ticketId = current.Ticket_Id,
                    column = current.Col,
                    substate = current.Substate,
                    reason = current.Reason,
                    detail = note,
                    revision = (int)current.Revision,
                }, current.Project_Id, current.Ticket_Id, at: time.GetUtcNow()), ct).ConfigureAwait(false);

                return (Persisted: true, MaxStepRunRowId: maxStepRunRowId);
            }, ct).ConfigureAwait(false);

            if (persisted.Persisted && appSettings is not null)
            {
                var currentFloor = await ReadResumeFloorAsync(ticketId, ct).ConfigureAwait(false);
                var nextFloor = new ResumeFloor(
                    !isReviewStep ? Math.Max(currentFloor.CodeRowId, persisted.MaxStepRunRowId) : currentFloor.CodeRowId,
                    isReviewStep ? Math.Max(currentFloor.ReviewRowId, persisted.MaxStepRunRowId) : currentFloor.ReviewRowId);
                await appSettings.SetValueAsync(ResumeFloorKey(ticketId), JsonSerializer.Serialize(nextFloor, EventEnvelope.Json), ct)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }

        if (!persisted.Persisted)
        {
            lock (tracker.Sync)
            {
                if (tracker.SwitchCount > 0)
                {
                    tracker.SwitchCount--;
                }
            }

            return null;
        }

        if (candidate.SwitchedProvider)
        {
            ResetAuthRetries(ticketId, revision, step);
        }

        _pendingFallbackNotes[key] = note;
        outbox.Notify();
        log.LogInformation("Workflow step {Step} of ticket {Ticket}: {Note}", ColumnDb(step), ticketId, note);
        return new ModelFallbackResult(candidate.Provider, nextModel, candidate.SwitchedProvider, note);
    }
}
