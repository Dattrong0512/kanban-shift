using System.Collections.Concurrent;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Workflow;

/// <summary>
/// D5: a step that fails with an expired sign-in is retried on its own when the provider's official status command still
/// reports the CLI as signed in (for example two CLI processes raced to refresh the same token). Only a confirmed
/// signed-out state, an API key profile, or a repeated failure stops the step and asks the user.
/// </summary>
internal sealed partial class WorkflowEngine
{
    private const int MaxAuthRetries = 1;

    private readonly ConcurrentDictionary<string, int> _authRetries = new(StringComparer.Ordinal);

    private static string AuthRetryKey(string ticketId, int revision, Column step) => $"{ticketId}:{revision}:{ColumnDb(step)}";

    private void ResetAuthRetries(string ticketId, int revision, Column step) =>
        _authRetries.TryRemove(AuthRetryKey(ticketId, revision, step), out _);

    /// <summary>Re-checks the sign-in with the provider's own CLI. True when the step should be retried automatically.</summary>
    private async Task<bool> ShouldAutoRetryAfterAuthFailureAsync(string sessionId, string ticketId, int revision, Column step)
    {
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

            var status = await providerRegistry.RefreshAsync(session.Provider).ConfigureAwait(false);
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

    private async Task AutoRetryAfterAuthFailureAsync(string ticketId)
    {
        try
        {
            await CommandAsync(ticketId, "retry", null, null).ConfigureAwait(false);
        }
        catch (WorkflowException ex)
        {
            log.LogInformation("Automatic retry after a sign-in failure was skipped: {Code}", ex.Code);
        }
    }
}
