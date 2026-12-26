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
/// Nothing here ever changes the provider or the model: that is the user's choice (D39).
/// </summary>
internal sealed partial class WorkflowEngine
{
    private const int MaxAuthRetries = 1;

    private readonly ConcurrentDictionary<string, int> _authRetries = new(StringComparer.Ordinal);

    private static string AuthRetryKey(string ticketId, int revision, Column step) => $"{ticketId}:{revision}:{ColumnDb(step)}";

    private void ResetAuthRetries(string ticketId, int revision, Column step) =>
        _authRetries.TryRemove(AuthRetryKey(ticketId, revision, step), out _);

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
}
