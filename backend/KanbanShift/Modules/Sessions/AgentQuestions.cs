using System.Text.Json.Nodes;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Sessions;

internal sealed class AgentQuestions(IProviderRegistry providers, IAgentLauncher launcher, IAgentSlotCoordinator slots, SecretRedactor redactor, AgentActivityFeed activity, TimeProvider time)
    : IAgentQuestions
{
    public async Task<JsonNode> AskAsync(AgentQuestion question, CancellationToken ct = default)
    {
        var id = Ulid.NewUlid(time.GetUtcNow());
        try
        {
            var profile = await providers.ResolveAsync(question.Provider, question.ProfileId, ct).ConfigureAwait(false);
            var slot = await slots.TryAcquireAsync(id, AgentSlotSource.Session, question.Provider, profile.AuthMode == ProfileAuthMode.Subscription, ct).ConfigureAwait(false);
            if (!slot.Acquired)
            {
                throw new AgentQuestionException("agents_busy", "All agent places are in use. Wait until an agent finishes, then try again.");
            }

            try
            {
                return await RunAsync(question, new AgentSessionSpec(id, question.Directory, AgentMode.Review, profile, question.Model ?? profile.Model,
                    question.Brief, question.Schema, null, null, null, ApprovalMode.ReadOnly, question.Effort), ct).ConfigureAwait(false);
            }
            finally
            {
                slots.Release(id);
            }
        }
        catch (Exception ex) when (ex is ProviderException or AgentStartException)
        {
            throw new AgentQuestionException("agent_failed", redactor.Redact(ex.Message));
        }
    }

    private async Task<JsonNode> RunAsync(AgentQuestion question, AgentSessionSpec spec, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(question.Timeout);
        using var feed = question.Activity is { } target ? activity.Open(target) : null;
        feed?.Started(question.Provider, spec.Model);
        AgentConversation? conversation = null;
        try
        {
            await using var agent = await launcher.StartAsync(spec, limit.Token).ConfigureAwait(false);
            await agent.SendAsync(question.Prompt, limit.Token).ConfigureAwait(false);
            await foreach (var e in agent.Events.ReadAllAsync(limit.Token).ConfigureAwait(false))
            {
                feed?.Report(e);
                switch (e.Kind)
                {
                    case AgentEventKind.Started when question.Opened is { } opened:
                        // Some CLIs report the same conversation again on every turn.
                        var current = new AgentConversation(e.CliSessionId ?? agent.CliSessionId, e.Model ?? spec.Model);
                        if (current != conversation)
                        {
                            conversation = current;
                            await opened(current, limit.Token).ConfigureAwait(false);
                        }

                        break;
                    case AgentEventKind.TurnCompleted when e.Status == "completed" && e.Structured is { } answer:
                        if (question.FollowUp is null || await question.FollowUp(answer, limit.Token).ConfigureAwait(false) is not { } next)
                        {
                            return answer;
                        }

                        await agent.SendAsync(next, limit.Token).ConfigureAwait(false);
                        break;
                    case AgentEventKind.TurnCompleted or AgentEventKind.Error or AgentEventKind.Exited:
                        throw NoAnswer(e.Text is { Length: > 0 } text ? redactor.Redact(text) : "The agent stopped without an answer.");
                    default:
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw NoAnswer("The agent did not answer in time.");
        }

        throw NoAnswer("The agent stopped without an answer.");
    }

    private static AgentQuestionException NoAnswer(string message) => new("agent_failed", message);
}
