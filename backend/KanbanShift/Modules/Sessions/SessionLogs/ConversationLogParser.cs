using System.Text;
using System.Text.Json;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Sessions.SessionLogs;

/// <summary>
/// Extracts ONLY user turns, assistant replies, and concise tool-call summaries from Claude Code and Codex JSONL logs.
/// Strictly excludes raw terminal PTY bytes, tool stdout/results, and system prompts (Q1, D22).
/// </summary>
internal static class ConversationLogParser
{
    private const int MaxToolSummaryLength = 240;

    private static readonly HashSet<string> ShellTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "Bash",
        "PowerShell",
        "Shell",
    };

    private static readonly HashSet<string> EditTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "Edit",
        "Write",
        "MultiEdit",
        "NotebookEdit",
    };

    internal static (string? CliSessionId, string? WorkspacePath, List<SessionLogConversationTurn> Turns, long LastTimestampMs) ParseLines(
        ProviderKind provider,
        IReadOnlyList<string> lines,
        long fallbackTimestampMs,
        SecretRedactor redactor)
    {
        string? cliSessionId = null;
        string? workspacePath = null;
        var turns = new List<SessionLogConversationTurn>();
        var lastTs = 0L;

        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(line);
            }
            catch (JsonException)
            {
                continue;
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var ts = ClaudeSessionLogParser.ParseTimestampMs(root, "timestamp") ?? fallbackTimestampMs;
                if (ts > lastTs)
                {
                    lastTs = ts;
                }

                if (provider == ProviderKind.ClaudeCode)
                {
                    ParseClaudeEntry(root, ts, redactor, ref cliSessionId, ref workspacePath, turns);
                }
                else if (provider == ProviderKind.Codex)
                {
                    ParseCodexEntry(root, ts, redactor, ref cliSessionId, ref workspacePath, turns);
                }
            }
        }

        return (cliSessionId, workspacePath, turns, lastTs > 0 ? lastTs : fallbackTimestampMs);
    }

    private static void ParseClaudeEntry(
        JsonElement root,
        long ts,
        SecretRedactor redactor,
        ref string? cliSessionId,
        ref string? workspacePath,
        List<SessionLogConversationTurn> turns)
    {
        cliSessionId ??= Str(root, "sessionId") ?? Str(root, "session_id");
        if (Str(root, "cwd") is { Length: > 0 } cwd)
        {
            workspacePath = cwd;
        }

        var type = Str(root, "type");
        if (type == "user")
        {
            if (!root.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var text = ExtractClaudeUserText(msg);
            AddTurn(turns, "user", ts, text, redactor);
            return;
        }

        if (type == "assistant")
        {
            if (!root.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (!msg.TryGetProperty("content", out var content))
            {
                return;
            }

            if (content.ValueKind == JsonValueKind.String)
            {
                AddTurn(turns, "assistant", ts, content.GetString(), redactor);
                return;
            }

            if (content.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            var textParts = new List<string>();
            var toolSummaries = new List<string>();
            foreach (var block in content.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var blockType = Str(block, "type");
                if (blockType == "text")
                {
                    var text = Str(block, "text");
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        textParts.Add(text.Trim());
                    }
                }
                else if (blockType == "tool_use")
                {
                    var summary = SummarizeClaudeToolUse(block);
                    if (!string.IsNullOrWhiteSpace(summary))
                    {
                        toolSummaries.Add(summary);
                    }
                }
            }

            if (textParts.Count > 0)
            {
                AddTurn(turns, "assistant", ts, string.Join("\n\n", textParts), redactor);
            }

            foreach (var summary in toolSummaries)
            {
                AddTurn(turns, "tool", ts, summary, redactor, maxLength: MaxToolSummaryLength);
            }
        }
    }

    private static void ParseCodexEntry(
        JsonElement root,
        long ts,
        SecretRedactor redactor,
        ref string? cliSessionId,
        ref string? workspacePath,
        List<SessionLogConversationTurn> turns)
    {
        var type = Str(root, "type");
        if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (type == "session_meta")
        {
            cliSessionId ??= Str(payload, "id") ?? Str(payload, "session_id");
            if (Str(payload, "cwd") is { Length: > 0 } cwd)
            {
                workspacePath = cwd;
            }

            return;
        }

        if (type == "turn_context")
        {
            if (Str(payload, "cwd") is { Length: > 0 } cwd)
            {
                workspacePath = cwd;
            }

            return;
        }

        if (type == "response_item")
        {
            var itemType = Str(payload, "type");
            if (itemType == "message")
            {
                var role = Str(payload, "role");
                if (string.Equals(role, "user", StringComparison.OrdinalIgnoreCase))
                {
                    var text = ExtractCodexMessageText(payload);
                    AddTurn(turns, "user", ts, text, redactor, deduplicateAdjacent: true);
                }
                else if (string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase))
                {
                    var text = ExtractCodexMessageText(payload);
                    AddTurn(turns, "assistant", ts, text, redactor, deduplicateAdjacent: true);
                }
            }
            else if (itemType is "custom_tool_call" or "function_call" or "local_shell_call")
            {
                var name = Str(payload, "name") ?? itemType;
                var summary = SummarizeCodexToolCall(name, payload);
                AddTurn(turns, "tool", ts, summary, redactor, maxLength: MaxToolSummaryLength, deduplicateAdjacent: true);
            }

            return;
        }

        if (type == "event_msg")
        {
            var eventType = Str(payload, "type");
            if (eventType == "user_message")
            {
                AddTurn(turns, "user", ts, Str(payload, "message") ?? Str(payload, "text"), redactor, deduplicateAdjacent: true);
            }
            else if (eventType == "agent_message")
            {
                AddTurn(turns, "assistant", ts, Str(payload, "message") ?? Str(payload, "text"), redactor, deduplicateAdjacent: true);
            }
            else if (eventType == "exec_command_begin")
            {
                var cmd = FormatCodexCommand(payload);
                var summary = string.IsNullOrWhiteSpace(cmd) ? "Running command" : $"Running: {cmd}";
                AddTurn(turns, "tool", ts, summary, redactor, maxLength: MaxToolSummaryLength, deduplicateAdjacent: true);
            }
            else if (eventType == "patch_apply_begin")
            {
                var summary = FormatCodexPatchFiles(payload);
                AddTurn(turns, "tool", ts, summary, redactor, maxLength: MaxToolSummaryLength, deduplicateAdjacent: true);
            }
        }
    }

    private static void AddTurn(
        List<SessionLogConversationTurn> turns,
        string role,
        long ts,
        string? rawText,
        SecretRedactor redactor,
        int? maxLength = null,
        bool deduplicateAdjacent = false)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return;
        }

        // Redact before any truncation so secrets crossing a boundary are fully masked.
        var redacted = redactor.Redact(rawText).Trim();
        if (redacted.Length == 0)
        {
            return;
        }

        if (maxLength is { } limit && redacted.Length > limit)
        {
            redacted = redacted[..(limit - 1)].TrimEnd() + "\u2026";
        }

        if (deduplicateAdjacent && turns.Count > 0)
        {
            var prev = turns[^1];
            if (string.Equals(prev.Role, role, StringComparison.Ordinal)
                && string.Equals(prev.Text, redacted, StringComparison.Ordinal))
            {
                return;
            }
        }

        turns.Add(new SessionLogConversationTurn(role, ts, redacted));
    }

    private static string? ExtractClaudeUserText(JsonElement msg)
    {
        if (!msg.TryGetProperty("content", out var content))
        {
            return null;
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString();
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var parts = new List<string>();
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            // Strictly ignore tool_result blocks (which carry raw tool stdout).
            var blockType = Str(block, "type");
            if (blockType == "text" && Str(block, "text") is { Length: > 0 } text)
            {
                parts.Add(text.Trim());
            }
        }

        return parts.Count > 0 ? string.Join("\n\n", parts) : null;
    }

    private static string SummarizeClaudeToolUse(JsonElement block)
    {
        var name = Str(block, "name") ?? "tool";
        var hasInput = block.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object;

        if (ShellTools.Contains(name))
        {
            var cmd = hasInput ? (Str(input, "command") ?? Str(input, "cmd")) : null;
            return string.IsNullOrWhiteSpace(cmd) ? $"Running {name}" : $"Running: {CollapseLine(cmd)}";
        }

        if (EditTools.Contains(name))
        {
            var path = hasInput ? (Str(input, "file_path") ?? Str(input, "path") ?? Str(input, "notebook_path")) : null;
            return $"Editing {AgentLineFormatter.ShortPath(path)}";
        }

        if (name.Equals("Read", StringComparison.OrdinalIgnoreCase) || name.Equals("View", StringComparison.OrdinalIgnoreCase))
        {
            var path = hasInput ? (Str(input, "file_path") ?? Str(input, "path")) : null;
            return $"Reading {AgentLineFormatter.ShortPath(path)}";
        }

        if (name.Equals("Grep", StringComparison.OrdinalIgnoreCase) || name.Equals("Glob", StringComparison.OrdinalIgnoreCase))
        {
            var pattern = hasInput ? (Str(input, "pattern") ?? Str(input, "query")) : null;
            return string.IsNullOrWhiteSpace(pattern) ? $"Searching workspace ({name})" : $"Searching {CollapseLine(pattern)}";
        }

        var detail = hasInput ? (Str(input, "description") ?? Str(input, "path") ?? Str(input, "query")) : null;
        return string.IsNullOrWhiteSpace(detail) ? $"Using {name}" : $"{name}: {CollapseLine(detail)}";
    }

    private static string? ExtractCodexMessageText(JsonElement payload)
    {
        if (!payload.TryGetProperty("content", out var content))
        {
            return null;
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString();
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var parts = new List<string>();
        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var t = Str(part, "type");
            if (t is "output_text" or "input_text" or "text" && Str(part, "text") is { Length: > 0 } text)
            {
                parts.Add(text.Trim());
            }
        }

        return parts.Count > 0 ? string.Join("\n\n", parts) : null;
    }

    private static string SummarizeCodexToolCall(string name, JsonElement payload)
    {
        if (string.Equals(name, "apply_patch", StringComparison.OrdinalIgnoreCase))
        {
            return "Editing workspace files";
        }

        if (name.Contains("shell", StringComparison.OrdinalIgnoreCase) || name.Contains("exec", StringComparison.OrdinalIgnoreCase))
        {
            var raw = Str(payload, "arguments") ?? Str(payload, "input");
            if (!string.IsNullOrWhiteSpace(raw))
            {
                try
                {
                    using var doc = JsonDocument.Parse(raw);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        var cmd = FormatCodexCommand(doc.RootElement);
                        if (!string.IsNullOrWhiteSpace(cmd))
                        {
                            return $"Running: {CollapseLine(cmd)}";
                        }
                    }
                }
                catch (JsonException)
                {
                    return $"Running: {CollapseLine(raw)}";
                }
            }

            return "Running command";
        }

        return $"Using {name}";
    }

    private static string? FormatCodexCommand(JsonElement payload)
    {
        if (!payload.TryGetProperty("command", out var cmd))
        {
            return Str(payload, "cmd");
        }

        if (cmd.ValueKind == JsonValueKind.String)
        {
            return cmd.GetString();
        }

        if (cmd.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var part in cmd.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.String && part.GetString() is { Length: > 0 } s)
                {
                    parts.Add(s);
                }
            }

            return parts.Count > 0 ? string.Join(' ', parts) : null;
        }

        return null;
    }

    private static string FormatCodexPatchFiles(JsonElement payload)
    {
        if (payload.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Object)
        {
            var files = new List<string>();
            foreach (var prop in changes.EnumerateObject())
            {
                files.Add(AgentLineFormatter.ShortPath(prop.Name));
                if (files.Count >= 3)
                {
                    break;
                }
            }

            if (files.Count > 0)
            {
                return $"Editing {string.Join(", ", files)}";
            }
        }

        return "Editing workspace files";
    }

    private static string CollapseLine(string value)
    {
        var sb = new StringBuilder(Math.Min(value.Length, MaxToolSummaryLength));
        var prevSpace = true;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }

                continue;
            }

            if (char.IsControl(ch))
            {
                continue;
            }

            sb.Append(ch);
            prevSpace = false;
        }

        return sb.ToString().Trim();
    }

    private static string? Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
}
