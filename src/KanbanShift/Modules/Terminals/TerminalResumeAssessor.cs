using System.Collections.Concurrent;
using KanbanShift.Infrastructure;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Terminals.Contracts;

namespace KanbanShift.Modules.Terminals;

internal sealed record ResumeAssessmentInput(
    ProviderKind Provider,
    string? ProfileId,
    string? CliSessionId,
    string? WorkspacePath,
    string? CodexHomePath,
    bool IsReadOnly,
    string? SelfTerminalId = null,
    string? ActiveWritableTerminalId = null,
    int ActiveReadOnlyCount = 0);

/// <summary>
/// Single source of truth for whether a terminal or workflow session can be resumed interactively (Section 3.2).
/// Evaluates provider support, workspace existence, exact CLI transcript presence, provider sign-in state, and
/// per-ticket terminal concurrency limits without relying on UI heuristics.
/// </summary>
internal sealed class TerminalResumeAssessor(
    IProviderRegistry providers,
    AppPaths paths,
    TerminalOptions options)
{
    internal const string TranscriptMissingReason = "The CLI no longer has this conversation";
    internal const int MaxReadOnlyTerminalsPerTicket = 3;

    private readonly ConcurrentDictionary<ProviderKind, ProviderStatusDto> _providerCache = new();

    public async Task<IReadOnlyDictionary<ProviderKind, ProviderStatusDto>> RefreshProvidersAsync(CancellationToken ct = default)
    {
        try
        {
            var list = await providers.ListAsync(ct).ConfigureAwait(false);
            foreach (var status in list)
            {
                _providerCache[status.Kind] = status;
            }
        }
        catch (ProviderException)
        {
            // Keep last known cached statuses if provider listing fails transiently.
        }

        return _providerCache;
    }

    public async Task<ResumeInfo> AssessAsync(ResumeAssessmentInput input, CancellationToken ct = default)
    {
        var snapshot = await RefreshProvidersAsync(ct).ConfigureAwait(false);
        return AssessWithSnapshot(input, snapshot);
    }

    public ResumeInfo AssessCached(ResumeAssessmentInput input) =>
        AssessWithSnapshot(input, _providerCache);

    public string? FindTranscriptPath(ProviderKind provider, string? workspacePath, string? cliSessionId, string? codexHomePath)
    {
        if (string.IsNullOrWhiteSpace(cliSessionId))
        {
            return null;
        }

        if (provider == ProviderKind.ClaudeCode)
        {
            return SessionLogLocator.FindClaudeSessionLog(workspacePath, cliSessionId, options.ClaudeProjectsRoot);
        }

        if (provider == ProviderKind.Codex)
        {
            var effectiveCodexHome = !string.IsNullOrWhiteSpace(codexHomePath)
                ? codexHomePath
                : Path.Combine(paths.Providers, "codex");
            return SessionLogLocator.FindCodexRolloutLog(effectiveCodexHome, cliSessionId: cliSessionId);
        }

        return null;
    }

    internal ResumeInfo AssessWithSnapshot(ResumeAssessmentInput input, IReadOnlyDictionary<ProviderKind, ProviderStatusDto> providerSnapshot)
    {
        if (input.Provider is not (ProviderKind.ClaudeCode or ProviderKind.Codex))
        {
            return new ResumeInfo(
                ResumeStates.Unsupported,
                $"{DisplayName(input.Provider)} does not support interactive terminal resume.");
        }

        if (string.IsNullOrWhiteSpace(input.WorkspacePath) || !Directory.Exists(input.WorkspacePath))
        {
            var pathLabel = string.IsNullOrWhiteSpace(input.WorkspacePath) ? "(unknown)" : input.WorkspacePath;
            return new ResumeInfo(
                ResumeStates.WorkspaceMissing,
                $"The workspace folder does not exist: {pathLabel}");
        }

        if (string.IsNullOrWhiteSpace(input.CliSessionId))
        {
            return new ResumeInfo(ResumeStates.TranscriptMissing, TranscriptMissingReason);
        }

        var transcriptPath = FindTranscriptPath(input.Provider, input.WorkspacePath, input.CliSessionId, input.CodexHomePath);
        if (transcriptPath is null)
        {
            return new ResumeInfo(ResumeStates.TranscriptMissing, TranscriptMissingReason);
        }

        if (providerSnapshot.TryGetValue(input.Provider, out var status) && IsSignedOut(status, input.ProfileId))
        {
            return new ResumeInfo(
                ResumeStates.SignedOut,
                $"Sign in to {status.DisplayName} from Settings → Providers to resume.");
        }

        if (!input.IsReadOnly)
        {
            if (!string.IsNullOrWhiteSpace(input.ActiveWritableTerminalId)
                && !string.Equals(input.ActiveWritableTerminalId, input.SelfTerminalId, StringComparison.Ordinal))
            {
                return new ResumeInfo(
                    ResumeStates.Busy,
                    "This ticket already has an active writable terminal.",
                    input.ActiveWritableTerminalId);
            }
        }
        else if (input.ActiveReadOnlyCount >= MaxReadOnlyTerminalsPerTicket)
        {
            return new ResumeInfo(
                ResumeStates.Busy,
                $"This ticket already has the maximum number of read-only terminals open ({MaxReadOnlyTerminalsPerTicket}).",
                input.ActiveWritableTerminalId);
        }

        return new ResumeInfo(ResumeStates.Ready);
    }

    private static bool IsSignedOut(ProviderStatusDto status, string? profileId)
    {
        if (!status.Installed)
        {
            return true;
        }

        var profile = !string.IsNullOrWhiteSpace(profileId)
            ? status.Profiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.Ordinal))
            : status.Profiles.FirstOrDefault(p => p.IsDefault);

        if (profile is { AuthMode: ProfileAuthMode.ApiKey, HasKey: true })
        {
            return false;
        }

        return status.Auth.State != AuthState.LoggedIn;
    }

    private static string DisplayName(ProviderKind kind) => kind switch
    {
        ProviderKind.ClaudeCode => "Claude Code",
        ProviderKind.Codex => "Codex",
        ProviderKind.GeminiCli => "Gemini CLI",
        _ => kind.ToString(),
    };
}
