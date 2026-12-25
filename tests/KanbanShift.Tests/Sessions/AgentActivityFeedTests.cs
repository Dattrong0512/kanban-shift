using System.Text.Json.Nodes;
using KanbanShift.Infrastructure.Realtime;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Tests;

/// <summary>The live log of a helper agent: who thinks, what it thinks and which tool it uses.</summary>
public sealed class AgentActivityFeedTests
{
    [Fact]
    public void Shows_thinking_and_tools_but_not_the_answer_or_secrets_and_ends_with_the_agent()
    {
        const string secret = "ghp_abcdefghijklmnopqrstuvwxyz0123456789";
        using var realtime = new RealtimeBatcher(null!);
        var feeds = new AgentActivityFeed(realtime, new SecretRedactor(), TimeProvider.System);
        using (var feed = feeds.Open(new AgentActivityTarget("run", "project", "ticket")))
        {
            feed.Started(ProviderKind.Codex, "gpt-6.2-sol");
            feed.Report(new AgentEvent(AgentEventKind.ReasoningDelta) { Text = $"The token {secret} is " });
            feed.Report(new AgentEvent(AgentEventKind.ReasoningDelta) { Text = "in the settings.\n" });
            feed.Report(new AgentEvent(AgentEventKind.ToolStarted) { CallId = "1", ToolName = "Read", Input = JsonNode.Parse("""{"file_path":"app.cs"}""") });
            feed.Report(new AgentEvent(AgentEventKind.ToolCompleted) { CallId = "1" });
            feed.Report(new AgentEvent(AgentEventKind.MessageDelta) { Text = "{\"checks\":" });
            feed.Report(new AgentEvent(AgentEventKind.MessageDelta) { Text = "[]}" });

            var events = feeds.Events("run");
            Assert.Equal(["started", "toolStarted", "toolCompleted", "answering"], events.Select(e => e.Type).Where(t => t != "reasoningDelta"));
            Assert.Equal("gpt-6.2-sol", events[0].Data.GetProperty("model").GetString());
            var thinking = string.Concat(events.Where(e => e.Type == "reasoningDelta").Select(e => e.Data.GetProperty("text").GetString()));
            Assert.StartsWith("The token ", thinking, StringComparison.Ordinal);
            Assert.EndsWith("in the settings.\n", thinking, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, thinking, StringComparison.Ordinal);
            Assert.DoesNotContain(events, e => e.Data.GetRawText().Contains("checks", StringComparison.Ordinal));
        }

        Assert.Empty(feeds.Events("run"));
    }
}
