using System.Diagnostics;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Providers.Agents;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Providers;

internal sealed record ProviderTestDto(bool Ok, string? Model, long DurationMs, string Detail, bool SignInRefused);

/// <summary>
/// The user's own check of a provider: one short read-only message through the same adapter that sessions use. The CLIs' status commands
/// only say that a sign-in exists; this says whether the provider accepts it.
/// </summary>
internal sealed class ProviderTester(
    ProviderService providers,
    ClaudeSettingsReader claudeSettings,
    ClaudeLongLivedSignIn longLived,
    IAgentLauncher launcher,
    AppPaths paths,
    SecretRedactor redactor)
{
    internal const string Prompt = "Connection test. Reply with the single word OK.";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public async Task<ProviderTestDto> TestAsync(ProviderKind kind, CancellationToken ct = default)
    {
        if (kind == ProviderKind.ClaudeCode)
        {
            claudeSettings.Forgive();
        }

        var usedSettings = kind == ProviderKind.ClaudeCode && longLived.SavedAt is null && claudeSettings.Read() is not null;
        var result = await RunAsync(kind, ct).ConfigureAwait(false);
        if (!result.SignInRefused || !usedSettings)
        {
            return result;
        }

        // The settings token was refused. The account sign-in, if there is one, is what sessions use from now on.
        var status = await providers.CheckAuthAsync(kind, ct).ConfigureAwait(false);
        return status.Auth.State == AuthState.LoggedIn
            ? await RunAsync(kind, ct).ConfigureAwait(false)
            : result with { Detail = status.Auth.Detail ?? result.Detail };
    }

    private async Task<ProviderTestDto> RunAsync(ProviderKind kind, CancellationToken ct)
    {
        var profile = await providers.ResolveAsync(kind, null, ct).ConfigureAwait(false);
        var folder = Path.Combine(paths.Runtime, "provider-test");
        Directory.CreateDirectory(folder);
        var spec = new AgentSessionSpec(Ulid.NewUlid(), folder, AgentMode.Ask, profile, profile.Model, null, null, null, null, null, ApprovalMode.ReadOnly);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Timeout);
        var watch = Stopwatch.StartNew();
        var model = profile.Model;
        string? lastError = null;
        try
        {
            await using var agent = await launcher.StartAsync(spec, limit.Token).ConfigureAwait(false);
            await agent.SendAsync(Prompt, limit.Token).ConfigureAwait(false);
            await foreach (var e in agent.Events.ReadAllAsync(limit.Token).ConfigureAwait(false))
            {
                switch (e.Kind)
                {
                    case AgentEventKind.Started:
                        model = e.Model ?? model;
                        break;
                    case AgentEventKind.Quota when e.Quota is { } quota:
                        await providers.ReportQuotaAsync(kind, quota, ct).ConfigureAwait(false);
                        break;
                    case AgentEventKind.Error:
                        lastError = e.Text;
                        break;
                    case AgentEventKind.TurnCompleted:
                        return await FinishAsync(kind, profile, e, model, watch.ElapsedMilliseconds, ct).ConfigureAwait(false);
                    default:
                        break;
                }
            }
        }
        catch (AgentStartException ex)
        {
            if (ex.Code == ProviderSignals.AuthExpired)
            {
                await providers.MarkAuthExpiredAsync(kind, ex.Message, ct).ConfigureAwait(false);
                return new ProviderTestDto(false, model, watch.ElapsedMilliseconds, redactor.Redact(ex.Message), true);
            }

            lastError = ex.Message;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            lastError = $"No answer in {Timeout.TotalSeconds:0} seconds.";
        }

        return new ProviderTestDto(false, model, watch.ElapsedMilliseconds, redactor.Redact(lastError ?? "The CLI stopped without an answer."), false);
    }

    private async Task<ProviderTestDto> FinishAsync(ProviderKind kind, ResolvedProfile profile, AgentEvent e, string? model, long elapsed, CancellationToken ct)
    {
        var subscription = profile.AuthMode == ProfileAuthMode.Subscription;
        if (e.Status == "completed")
        {
            if (subscription)
            {
                await providers.MarkAuthConfirmedAsync(kind, ct).ConfigureAwait(false);
            }

            return new ProviderTestDto(true, model, elapsed, "The provider answered.", false);
        }

        var detail = redactor.Redact(e.Text ?? "The provider returned an error.");
        var refused = e.Code == ProviderSignals.AuthExpired;
        if (refused && subscription)
        {
            await providers.MarkAuthExpiredAsync(kind, detail, ct).ConfigureAwait(false);
        }

        return new ProviderTestDto(false, model, elapsed, detail, refused);
    }
}
