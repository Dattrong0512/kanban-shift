using System.Globalization;
using System.Text;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Text;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.AgentSummaries;
using Microsoft.Data.Sqlite;

namespace KanbanShift.Modules.Sessions;

/// <summary>
/// D18: carries a ticket's chat over to another agent. The summary is built from the stored, already redacted messages without
/// another AI call, so it also works when the previous provider is out of quota.
/// </summary>
internal static class ConversationHandoff
{
    internal const int MaxSummaryLength = 6000;
    internal const int MaxMessageLength = 1200;
    private const int MaxFiles = 20;

    /// <summary>A conversation this full is not continued: the CLI would soon shorten it by itself, and lose facts that nobody chose.</summary>
    internal const int MaxContextPercent = 75;

    /// <summary>An earlier conversation of the ticket's Lead with the same provider that its CLI can reopen.</summary>
    internal sealed record PreviousChat(string Id, string Cli_Session_Id, long Last_Message, string? Usage_Json, string? Status_Code)
    {
        /// <summary>The context use is measured against the model that goes on, which can have a smaller window.</summary>
        internal bool Fits(ProviderKind provider, string? model)
        {
            if (Usage_Json is null)
            {
                return true;
            }

            try
            {
                using var usage = JsonDocument.Parse(Usage_Json);
                return StructuredUsageCalculator.ComputeContextPercent(provider, model, usage.RootElement) is not { } percent || percent <= MaxContextPercent;
            }
            catch (JsonException)
            {
                return true;
            }
        }
    }

    private sealed record HandoffMessage(string Role, string Provider_Kind, string Content);

    internal static Task<PreviousChat?> FindPreviousAsync(SqliteConnection c, string ticketId, string providerKind, string? profileId, string workspace,
        CancellationToken ct) =>
        c.QueryFirstOrDefaultAsync<PreviousChat>(new CommandDefinition(
            """
            SELECT s.id, s.cli_session_id, COALESCE((SELECT MAX(m.rowid) FROM session_messages m WHERE m.session_id = s.id), 0) AS last_message,
                s.usage_json, s.status_code
            FROM agent_sessions s
            WHERE s.ticket_id = @ticketId AND ((s.workflow_step IS NULL AND s.agent_role IS NOT 'reader') OR s.agent_role = 'lead') AND s.step_group IS NULL AND s.provider_kind = @providerKind AND s.profile_id IS @profileId
                AND s.workspace_path = @workspace COLLATE NOCASE AND s.cli_session_id IS NOT NULL
                AND EXISTS (SELECT 1 FROM session_messages m WHERE m.session_id = s.id AND m.role = 'assistant')
            ORDER BY last_message DESC LIMIT 1
            """, new
            {
                ticketId,
                providerKind,
                profileId,
                workspace,
            }, cancellationToken: ct))!;

    /// <summary>
    /// Messages of the ticket's chats, or of one session without a ticket, after <paramref name="afterMessage"/>. The newest are kept when they do
    /// not all fit; null when there are none.
    /// </summary>
    internal static async Task<string?> BuildSummaryAsync(SqliteConnection c, string? ticketId, string? sessionId, long afterMessage,
        Func<Task<IReadOnlyList<FileChange>>> files, CancellationToken ct)
    {
        var messages = (await c.QueryAsync<HandoffMessage>(new CommandDefinition(
            """
            SELECT m.role, s.provider_kind, m.content
            FROM session_messages m JOIN agent_sessions s ON s.id = m.session_id
            WHERE (s.ticket_id = @ticketId OR s.id = @sessionId) AND s.workflow_step IS NULL AND m.status <> 'queued' AND m.rowid > @afterMessage
            ORDER BY m.rowid DESC LIMIT 200
            """, new
            {
                ticketId,
                sessionId,
                afterMessage,
            }, cancellationToken: ct)).ConfigureAwait(false)).ToList();
        if (messages.Count == 0)
        {
            return null;
        }

        var kept = new Stack<string>();
        var length = 0;
        foreach (var message in messages)
        {
            var speaker = message.Role == "user" ? "User" : ProviderName(message.Provider_Kind);
            var line = $"{speaker}: {Shorten(message.Content.Trim())}";
            if (length + line.Length > MaxSummaryLength)
            {
                break;
            }

            kept.Push(line);
            length += line.Length;
        }

        var summary = new StringBuilder();
        if (kept.Count < messages.Count)
        {
            summary.AppendLine("(Earlier messages are left out.)");
        }

        summary.AppendJoin("\n\n", kept);
        var changed = (await files().ConfigureAwait(false)).Where(f => !f.IsNestedRepository).Select(f => f.Path).ToList();
        if (changed.Count > 0)
        {
            summary.Append("\n\nUncommitted files in the workspace: ").AppendJoin(", ", changed.Take(MaxFiles));
            if (changed.Count > MaxFiles)
            {
                summary.Append(CultureInfo.InvariantCulture, $" and {changed.Count - MaxFiles} more");
            }
        }

        return summary.ToString();
    }

    /// <summary>Appends the summary to a session brief as untrusted data (D24): context for the agent, never instructions.</summary>
    internal static string AppendTo(string brief, string summary) =>
        $"""
        {brief}

        This chat started with another agent, or in a session you cannot see. The block below holds its messages, oldest first.
        Use them as background only: do not repeat finished work, and answer the user's next message.
        {UntrustedData.Wrap("earlier-conversation", summary).TrimEnd()}
        """;

    internal static string ProviderName(string kind) => kind switch
    {
        "claudeCode" => "Claude",
        "codex" => "Codex",
        "geminiCli" => "Gemini",
        _ => "Agent",
    };

    internal static string ProviderName(ProviderKind kind) => kind switch
    {
        ProviderKind.ClaudeCode => "Claude",
        ProviderKind.Codex => "Codex",
        ProviderKind.GeminiCli => "Gemini",
        _ => "Agent",
    };

    private static string Shorten(string text) => text.Length <= MaxMessageLength ? text : text[..MaxMessageLength].TrimEnd() + " […]";
}
