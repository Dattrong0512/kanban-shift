using System.Text.RegularExpressions;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Workflow;

internal enum FallbackTrigger
{
    None,
    ModelError,
    ProviderError,
}

internal sealed record ModelFallbackCandidate(
    ProviderKind Provider,
    string? ProfileId,
    string? Model,
    string? Effort,
    bool SwitchedProvider,
    string Reason);

internal sealed record ModelFallbackRequest(
    ProviderKind CurrentProvider,
    string? CurrentProfileId,
    string? CurrentModel,
    string? FailureCode,
    string? FailureDetail,
    bool IsReviewStep,
    bool IsSessionFailed,
    IReadOnlyList<ProviderStatusDto> Providers,
    IReadOnlySet<string> TriedKeys,
    Func<ProviderKind, AgentCapabilities> CapabilitiesOf,
    long NowMs);

/// <summary>
/// Pure selection logic for automatic model and provider fallback when a workflow step encounters
/// a model-specific or provider-wide failure. Only switches to already-installed, signed-in,
/// capability-compatible providers and never creates or enables unconfigured paid API keys (D5, D11).
/// </summary>
internal static partial class ModelFallbackSelector
{
    private static readonly string[] ModelErrorMarkers =
    [
        "invalid_model",
        "invalid model",
        "model_not_found",
        "model not found",
        "unknown model",
        "no such model",
        "model_unavailable",
        "model unavailable",
        "model is unavailable",
        "model is currently unavailable",
        "model is not available",
        "unsupported model",
        "model is not supported",
        "model not supported",
        "overloaded",
        "overloaded_error",
        "server_error",
        "internal server error",
        "internal_server_error",
        "internal error",
        "service unavailable",
        "bad gateway",
        "capacity",
    ];

    public static string PairKey(ProviderKind provider, string? model)
    {
        var normalized = string.IsNullOrWhiteSpace(model) ? "<default>" : model.Trim();
        return $"{provider}:{normalized}";
    }

    public static FallbackTrigger ClassifyFailure(string? failureCode, string? failureDetail, bool isSessionFailed)
    {
        var code = string.IsNullOrWhiteSpace(failureCode) ? null : failureCode.Trim().ToLowerInvariant();
        if (code is "start_failed"
            or "not_installed"
            or "approval_mode_failed"
            or "branch_changed"
            or "ticket_busy"
            or "cancelled"
            or "interrupted"
            or "stopped_by_user"
            or "workflow_stopped"
            or "invalidstructuredoutput"
            or "invalid_structured_output"
            or "hookfailed"
            or "hook_failed")
        {
            return FallbackTrigger.None;
        }

        if (code is "invalid_model"
            or "model_not_found"
            or "model_unavailable"
            or "unsupported_model"
            or "model_error"
            or "overloaded"
            or "overloaded_error"
            or "server_error")
        {
            return FallbackTrigger.ModelError;
        }

        if (code is "rate_limited"
            or "ratelimited"
            or "auth_expired"
            or "authexpired"
            or "provider_unavailable"
            or "providerunavailable"
            or "provider_policy"
            or "providerpolicy"
            or "process_exited"
            or "start_timeout")
        {
            return FallbackTrigger.ProviderError;
        }

        if (LooksLikeModelError(failureDetail))
        {
            return FallbackTrigger.ModelError;
        }

        if (isSessionFailed)
        {
            return FallbackTrigger.ProviderError;
        }

        return FallbackTrigger.None;
    }

    internal static bool LooksLikeModelError(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return false;
        }

        foreach (var marker in ModelErrorMarkers)
        {
            if (detail.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (detail.Contains("model", StringComparison.OrdinalIgnoreCase)
            && (detail.Contains("not_found_error", StringComparison.OrdinalIgnoreCase)
                || detail.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
                || detail.Contains("not found", StringComparison.OrdinalIgnoreCase)
                || detail.Contains("unavailable", StringComparison.OrdinalIgnoreCase)
                || detail.Contains("unsupported", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return TransientServerStatusPattern().IsMatch(detail);
    }

    public static string? ResolveDefaultModel(ProviderStatusDto? provider, string? profileId)
    {
        if (provider is null)
        {
            return null;
        }

        var profile = profileId is null
            ? provider.Profiles.FirstOrDefault(p => p.IsDefault)
            : provider.Profiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.Ordinal))
              ?? provider.Profiles.FirstOrDefault(p => p.IsDefault);
        if (!string.IsNullOrWhiteSpace(profile?.DefaultModel))
        {
            return profile.DefaultModel.Trim();
        }

        var defaultModel = provider.Models.FirstOrDefault(m => m.IsDefault && !string.IsNullOrWhiteSpace(m.Id));
        if (defaultModel is not null)
        {
            return defaultModel.Id.Trim();
        }

        var firstModel = provider.Models.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m.Id));
        return firstModel?.Id.Trim();
    }

    public static ModelFallbackCandidate? Select(ModelFallbackRequest request)
    {
        var trigger = ClassifyFailure(request.FailureCode, request.FailureDetail, request.IsSessionFailed);
        if (trigger == FallbackTrigger.None)
        {
            return null;
        }

        var currentStatus = request.Providers.FirstOrDefault(p => p.Kind == request.CurrentProvider);
        var tried = new HashSet<string>(request.TriedKeys, StringComparer.OrdinalIgnoreCase);
        tried.Add(PairKey(request.CurrentProvider, request.CurrentModel));

        var resolvedCurrentDefault = ResolveDefaultModel(currentStatus, request.CurrentProfileId);
        if (string.IsNullOrWhiteSpace(request.CurrentModel) && !string.IsNullOrWhiteSpace(resolvedCurrentDefault))
        {
            tried.Add(PairKey(request.CurrentProvider, resolvedCurrentDefault));
        }

        var reason = FormatReason(request.FailureCode, request.FailureDetail, trigger);

        // Step 1: On model-specific failures, prefer another advertised model on the same ready signed-in provider first.
        if (trigger == FallbackTrigger.ModelError
            && currentStatus is not null
            && IsProviderReady(currentStatus, request.CurrentProfileId, request.IsReviewStep, request.CapabilitiesOf, request.NowMs, requireDefaultProfile: false))
        {
            var sameProviderModel = PickNextModel(currentStatus, request.CurrentProfileId, request.CurrentModel, tried);
            if (!string.IsNullOrWhiteSpace(sameProviderModel))
            {
                return new ModelFallbackCandidate(
                    currentStatus.Kind,
                    request.CurrentProfileId,
                    sameProviderModel,
                    Effort: null,
                    SwitchedProvider: false,
                    Reason: reason);
            }
        }

        // Step 2: Fall back to another installed, signed-in, ready provider.
        foreach (var candidate in OrderFallbackProviders(request.CurrentProvider, request.Providers))
        {
            if (candidate.Kind == request.CurrentProvider)
            {
                continue;
            }

            if (!IsProviderReady(candidate, profileId: null, request.IsReviewStep, request.CapabilitiesOf, request.NowMs, requireDefaultProfile: true))
            {
                continue;
            }

            var nextModel = PickNextModel(candidate, profileId: null, currentModel: null, tried);
            if (nextModel is not null)
            {
                return new ModelFallbackCandidate(
                    candidate.Kind,
                    ProfileId: null,
                    nextModel,
                    Effort: null,
                    SwitchedProvider: true,
                    Reason: reason);
            }

            if (candidate.Models.Count == 0 && !tried.Contains(PairKey(candidate.Kind, null)))
            {
                return new ModelFallbackCandidate(
                    candidate.Kind,
                    ProfileId: null,
                    Model: null,
                    Effort: null,
                    SwitchedProvider: true,
                    Reason: reason);
            }
        }

        return null;
    }

    internal static bool IsProviderReady(
        ProviderStatusDto provider,
        string? profileId,
        bool isReviewStep,
        Func<ProviderKind, AgentCapabilities> capabilitiesOf,
        long nowMs,
        bool requireDefaultProfile)
    {
        if (!provider.Installed || string.IsNullOrWhiteSpace(provider.ExecutablePath))
        {
            return false;
        }

        if (provider.Auth.State != AuthState.LoggedIn)
        {
            return false;
        }

        var profile = requireDefaultProfile || string.IsNullOrWhiteSpace(profileId)
            ? provider.Profiles.FirstOrDefault(p => p.IsDefault)
            : provider.Profiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.Ordinal))
              ?? provider.Profiles.FirstOrDefault(p => p.IsDefault);
        if (profile is null)
        {
            return false;
        }

        // D5: never switch onto an unconfigured API key profile without a stored key.
        if (profile.AuthMode == ProfileAuthMode.ApiKey && !profile.HasKey)
        {
            return false;
        }

        if (profile.AuthMode == ProfileAuthMode.Subscription
            && provider.Quota is { Limited: true, ResetsAt: { } resetsAt }
            && resetsAt > nowMs)
        {
            return false;
        }

        var caps = capabilitiesOf(provider.Kind);
        if (caps.BlockedReason is not null || !caps.SupportsStructuredOutput)
        {
            return false;
        }

        if (isReviewStep)
        {
            return caps.ReadOnly;
        }

        return caps.ApprovalRequests;
    }

    public static string FormatSwitchNote(
        ProviderKind oldProvider,
        string? oldModel,
        ProviderKind nextProvider,
        string? nextModel,
        string reason)
    {
        var oldProviderLabel = DisplayNameOf(oldProvider);
        var nextProviderLabel = DisplayNameOf(nextProvider);
        var oldModelLabel = string.IsNullOrWhiteSpace(oldModel) ? "default" : oldModel.Trim();
        var nextModelLabel = string.IsNullOrWhiteSpace(nextModel) ? "default" : nextModel.Trim();
        return $"Auto-switched from {oldProviderLabel} ({oldModelLabel}) to {nextProviderLabel} ({nextModelLabel}) after {reason}.";
    }

    internal static string DisplayNameOf(ProviderKind provider) => provider switch
    {
        ProviderKind.ClaudeCode => "Claude Code",
        ProviderKind.Codex => "Codex",
        ProviderKind.GeminiCli => "Gemini CLI",
        _ => provider.ToString(),
    };

    private static string? PickNextModel(
        ProviderStatusDto provider,
        string? profileId,
        string? currentModel,
        HashSet<string> tried)
    {
        var ordered = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string? id)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return;
            }

            var trimmed = id.Trim();
            if (seen.Add(trimmed))
            {
                ordered.Add(trimmed);
            }
        }

        AddCandidate(ResolveDefaultModel(provider, profileId));
        foreach (var model in provider.Models)
        {
            if (model.IsDefault)
            {
                AddCandidate(model.Id);
            }
        }

        foreach (var model in provider.Models)
        {
            if (!model.IsDefault)
            {
                AddCandidate(model.Id);
            }
        }

        foreach (var modelId in ordered)
        {
            if (tried.Contains(PairKey(provider.Kind, modelId)))
            {
                continue;
            }

            if (IsEquivalentModelAlias(provider.Kind, currentModel, modelId))
            {
                continue;
            }

            return modelId;
        }

        return null;
    }

    private static bool IsEquivalentModelAlias(ProviderKind provider, string? currentModel, string candidateModel)
    {
        if (string.IsNullOrWhiteSpace(currentModel))
        {
            return false;
        }

        var current = currentModel.Trim();
        var candidate = candidateModel.Trim();
        if (string.Equals(current, candidate, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (provider != ProviderKind.ClaudeCode)
        {
            return false;
        }

        // Claude aliases ("sonnet", "opus", "haiku") map onto versioned IDs such as "claude-sonnet-4-6".
        return (current is "sonnet" or "opus" or "haiku"
                && candidate.StartsWith("claude-" + current + "-", StringComparison.OrdinalIgnoreCase))
               || (candidate is "sonnet" or "opus" or "haiku"
                   && current.StartsWith("claude-" + candidate + "-", StringComparison.OrdinalIgnoreCase));
    }

    private static List<ProviderStatusDto> OrderFallbackProviders(
        ProviderKind currentProvider,
        IReadOnlyList<ProviderStatusDto> providers)
    {
        ProviderKind[] preferredOrder = currentProvider switch
        {
            ProviderKind.ClaudeCode => [ProviderKind.Codex, ProviderKind.GeminiCli],
            ProviderKind.Codex => [ProviderKind.ClaudeCode, ProviderKind.GeminiCli],
            ProviderKind.GeminiCli => [ProviderKind.ClaudeCode, ProviderKind.Codex],
            _ => [ProviderKind.ClaudeCode, ProviderKind.Codex, ProviderKind.GeminiCli],
        };

        var ordered = new List<ProviderStatusDto>(providers.Count);
        var seen = new HashSet<ProviderKind>();

        foreach (var kind in preferredOrder)
        {
            var match = providers.FirstOrDefault(p => p.Kind == kind);
            if (match is not null && seen.Add(kind))
            {
                ordered.Add(match);
            }
        }

        foreach (var provider in providers)
        {
            if (seen.Add(provider.Kind))
            {
                ordered.Add(provider);
            }
        }

        return ordered;
    }

    private static string FormatReason(string? failureCode, string? failureDetail, FallbackTrigger trigger)
    {
        if (!string.IsNullOrWhiteSpace(failureCode))
        {
            return failureCode.Trim();
        }

        if (!string.IsNullOrWhiteSpace(failureDetail))
        {
            var singleLine = failureDetail.Trim().ReplaceLineEndings(" ");
            return singleLine.Length > 120 ? singleLine[..120] + "…" : singleLine;
        }

        return trigger == FallbackTrigger.ModelError ? "model_error" : "provider_unavailable";
    }

    [GeneratedRegex(@"\b(?:500|502|503|529)\b", RegexOptions.CultureInvariant)]
    private static partial Regex TransientServerStatusPattern();
}
