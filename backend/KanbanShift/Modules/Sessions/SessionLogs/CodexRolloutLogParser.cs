using System.Text.Json;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Sessions.SessionLogs;

/// <summary>
/// Stateful incremental parser for Codex rollout JSONL logs
/// (<c>&lt;CODEX_HOME&gt;\sessions\...\rollout-*.jsonl</c>).
/// Extracts commentary/tool status, <c>token_count</c> / <c>model_context_window</c>, pending approval/user input,
/// and deduplicated turn usage entries.
/// </summary>
internal sealed class CodexRolloutLogParser(SecretRedactor redactor, string? defaultModel = null)
{
    private readonly List<SessionLogTurnUsage> _tokenCountTurns = [];
    private readonly List<SessionLogTurnUsage> _recordTurns = [];
    private readonly HashSet<string> _seenResponseIds = new(StringComparer.Ordinal);
    private readonly string? _defaultModel = defaultModel;

    private string? _cliSessionId;
    private string? _workspacePath;
    private string? _model = defaultModel;
    private string? _effort;
    private string? _lastLine;
    private long? _contextWindow;
    private int? _contextPercent;
    private bool _needsUser;
    private string? _needsUserReason;
    private bool _turnCompleted;
    private bool _hasError;
    private long _updatedAt;
    private SessionLogTokenUsage? _latestUsage;
    private long _lastCumulativeTotalTokens;
    private bool _hasData;

    internal void Reset()
    {
        _tokenCountTurns.Clear();
        _recordTurns.Clear();
        _seenResponseIds.Clear();
        _cliSessionId = null;
        _workspacePath = null;
        _model = _defaultModel;
        _effort = null;
        _lastLine = null;
        _contextWindow = null;
        _contextPercent = null;
        _needsUser = false;
        _needsUserReason = null;
        _turnCompleted = false;
        _hasError = false;
        _updatedAt = 0;
        _latestUsage = null;
        _lastCumulativeTotalTokens = 0;
        _hasData = false;
    }

    internal bool FeedLine(string line, long fallbackTimestampMs)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var ts = ClaudeSessionLogParser.ParseTimestampMs(root, "timestamp") ?? fallbackTimestampMs;
            if (ts > _updatedAt)
            {
                _updatedAt = ts;
            }

            var type = Str(root, "type");
            if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            switch (type)
            {
                case "session_meta":
                    HandleSessionMeta(payload);
                    break;
                case "turn_context":
                    HandleTurnContext(payload);
                    break;
                case "event_msg":
                    HandleEventMsg(payload, ts);
                    break;
                case "response_item":
                    HandleResponseItem(payload);
                    break;
                case "token_usage_record":
                    HandleTokenUsageRecord(payload, ts);
                    break;
                default:
                    return false;
            }

            _hasData = true;
            return true;
        }
    }

    internal SessionLogSnapshot? BuildSnapshot(long fallbackTimestampMs)
    {
        if (!_hasData)
        {
            return null;
        }

        var updatedAt = _updatedAt > 0 ? _updatedAt : fallbackTimestampMs;
        return new SessionLogSnapshot(
            ProviderKind.Codex,
            _cliSessionId,
            _model,
            _effort,
            _lastLine,
            _contextPercent,
            _needsUser,
            _needsUserReason,
            _turnCompleted,
            _hasError,
            updatedAt,
            _latestUsage);
    }

    internal SessionLogUsageReport BuildUsageReport(string filePath, long fallbackTimestampMs) =>
        new(
            ProviderKind.Codex,
            _cliSessionId,
            _workspacePath,
            _model,
            _tokenCountTurns.Count > 0 ? [.. _tokenCountTurns] : [.. _recordTurns],
            ReportedTotalCostUsd: null,
            filePath,
            _updatedAt > 0 ? _updatedAt : fallbackTimestampMs);

    private void HandleSessionMeta(JsonElement payload)
    {
        _cliSessionId ??= Str(payload, "id") ?? Str(payload, "session_id");
        if (Str(payload, "cwd") is { Length: > 0 } cwd)
        {
            _workspacePath = cwd;
        }

        if (Long(payload, "context_window") is > 0 and var window)
        {
            _contextWindow = window;
        }
    }

    private void HandleTurnContext(JsonElement payload)
    {
        if (Str(payload, "model") is { Length: > 0 } model)
        {
            _model = model;
        }

        if (Str(payload, "cwd") is { Length: > 0 } cwd)
        {
            _workspacePath = cwd;
        }

        var effort = Str(payload, "effort") ?? Str(payload, "reasoning_effort") ?? Str(payload, "model_reasoning_effort");
        if (!string.IsNullOrWhiteSpace(effort))
        {
            _effort = effort;
        }
    }

    private void HandleEventMsg(JsonElement payload, long ts)
    {
        var eventType = Str(payload, "type");
        switch (eventType)
        {
            case "task_started":
                _turnCompleted = false;
                _hasError = false;
                _needsUser = false;
                _needsUserReason = null;
                if (Long(payload, "model_context_window") is > 0 and var window)
                {
                    _contextWindow = window;
                }

                break;

            case "token_count":
                HandleTokenCount(payload, ts);
                break;

            case "agent_message":
                if (AgentLineFormatter.ExtractLastMeaningfulLine(Str(payload, "message") ?? Str(payload, "text"), redactor) is { } msgLine)
                {
                    _lastLine = msgLine;
                }

                break;

            case "agent_reasoning":
                if (AgentLineFormatter.ExtractLastMeaningfulLine(Str(payload, "text") ?? Str(payload, "message"), redactor) is { } reasonLine)
                {
                    _lastLine = reasonLine;
                }

                break;

            case "exec_command_begin":
                _needsUser = false;
                _needsUserReason = null;
                _turnCompleted = false;
                var cmd = FormatCommand(payload);
                if (AgentLineFormatter.Format(cmd is null ? "Running command\u2026" : $"Running: {cmd}", redactor) is { } execLine)
                {
                    _lastLine = execLine;
                }

                break;

            case "exec_command_end":
                _needsUser = false;
                _needsUserReason = null;
                break;

            case "patch_apply_begin":
                _needsUser = false;
                _needsUserReason = null;
                _turnCompleted = false;
                if (AgentLineFormatter.Format(FormatPatchFiles(payload, "Editing"), redactor) is { } editLine)
                {
                    _lastLine = editLine;
                }

                break;

            case "patch_apply_end":
                _needsUser = false;
                _needsUserReason = null;
                break;

            case "exec_approval_request":
            case "command_approval_request":
            case "approval_request":
                _needsUser = true;
                _needsUserReason = "Approval needed";
                _turnCompleted = false;
                var wantedCmd = FormatCommand(payload);
                var approvalPrompt = wantedCmd is not null
                    ? $"Wants to run: {wantedCmd}"
                    : Str(payload, "reason") ?? Str(payload, "message") ?? "Approval needed";
                if (AgentLineFormatter.Format(approvalPrompt, redactor) is { } approveLine)
                {
                    _lastLine = approveLine;
                }

                break;

            case "apply_patch_approval_request":
                _needsUser = true;
                _needsUserReason = "Approval needed";
                _turnCompleted = false;
                if (AgentLineFormatter.Format(FormatPatchFiles(payload, "Wants to edit"), redactor) is { } patchApproveLine)
                {
                    _lastLine = patchApproveLine;
                }

                break;

            case "request_user_input":
            case "user_input_requested":
            case "elicitation_request":
                _needsUser = true;
                _needsUserReason = "Needs your answer";
                _turnCompleted = false;
                var question = ExtractUserQuestion(payload) ?? "Needs your answer";
                if (AgentLineFormatter.Format(question, redactor) is { } questionLine)
                {
                    _lastLine = questionLine;
                }

                break;

            case "approval_response":
            case "user_input_response":
            case "user_message":
                _needsUser = false;
                _needsUserReason = null;
                _turnCompleted = false;
                break;

            case "task_complete":
                _turnCompleted = true;
                _needsUser = false;
                _needsUserReason = null;
                if (AgentLineFormatter.ExtractLastMeaningfulLine(Str(payload, "last_agent_message"), redactor) is { } doneLine)
                {
                    _lastLine = doneLine;
                }

                break;

            case "turn_aborted":
                _turnCompleted = true;
                _needsUser = false;
                _needsUserReason = null;
                if (AgentLineFormatter.Format(Str(payload, "reason") ?? Str(payload, "message") ?? "Turn interrupted", redactor) is { } abortLine)
                {
                    _lastLine = abortLine;
                }

                break;

            case "error":
                _hasError = true;
                _turnCompleted = true;
                _needsUser = false;
                _needsUserReason = null;
                if (AgentLineFormatter.Format(Str(payload, "message") ?? Str(payload, "detail") ?? "Agent error", redactor) is { } errLine)
                {
                    _lastLine = errLine;
                }

                break;

            default:
                break;
        }
    }

    private void HandleResponseItem(JsonElement payload)
    {
        var itemType = Str(payload, "type");
        switch (itemType)
        {
            case "message":
                var role = Str(payload, "role");
                if (string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase))
                {
                    var text = ExtractMessageText(payload);
                    if (AgentLineFormatter.ExtractLastMeaningfulLine(text, redactor) is { } msgLine)
                    {
                        _lastLine = msgLine;
                    }
                }
                else if (string.Equals(role, "user", StringComparison.OrdinalIgnoreCase))
                {
                    _needsUser = false;
                    _needsUserReason = null;
                    _turnCompleted = false;
                }

                break;

            case "custom_tool_call":
            case "function_call":
            case "local_shell_call":
                var name = Str(payload, "name") ?? itemType;
                if (string.Equals(name, "request_user_input", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "ask_user_question", StringComparison.OrdinalIgnoreCase))
                {
                    _needsUser = true;
                    _needsUserReason = "Needs your answer";
                    var q = ExtractToolInputQuestion(payload) ?? "Needs your answer";
                    if (AgentLineFormatter.Format(q, redactor) is { } qLine)
                    {
                        _lastLine = qLine;
                    }
                }
                else
                {
                    var summary = SummarizeToolCall(name, payload);
                    if (AgentLineFormatter.Format(summary, redactor) is { } toolLine)
                    {
                        _lastLine = toolLine;
                    }
                }

                break;

            case "custom_tool_call_output":
            case "function_call_output":
                if (_needsUser && _needsUserReason == "Needs your answer")
                {
                    _needsUser = false;
                    _needsUserReason = null;
                }

                break;

            default:
                break;
        }
    }

    private void HandleTokenCount(JsonElement payload, long ts)
    {
        if (!payload.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (Long(info, "model_context_window") is > 0 and var window)
        {
            _contextWindow = window;
        }

        var hasLast = info.TryGetProperty("last_token_usage", out var last) && last.ValueKind == JsonValueKind.Object;
        var hasTotal = info.TryGetProperty("total_token_usage", out var total) && total.ValueKind == JsonValueKind.Object;
        var source = hasLast ? last : (hasTotal ? total : default);
        if (source.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var input = Long(source, "input_tokens") ?? 0;
        var cached = Long(source, "cached_input_tokens") ?? 0;
        var cacheWrite = Long(source, "cache_write_input_tokens") ?? 0;
        var output = Long(source, "output_tokens") ?? 0;
        var totalTokens = Long(source, "total_tokens") ?? (input + output);

        var effectiveWindow = ModelContextWindows.Resolve(ProviderKind.Codex, _model, _contextWindow);
        _latestUsage = new SessionLogTokenUsage(input, cacheWrite, cached, output, totalTokens, effectiveWindow, ReportedCostUsd: null);
        _contextPercent = ModelContextWindows.ComputePercent(totalTokens, effectiveWindow);

        // Codex repeats identical token_count events with unchanged total_token_usage; only record a turn when cumulative total rises.
        var cumulativeTotal = hasTotal
            ? (Long(total, "total_tokens") ?? ((Long(total, "input_tokens") ?? 0) + (Long(total, "output_tokens") ?? 0)))
            : _lastCumulativeTotalTokens + totalTokens;
        if (cumulativeTotal > _lastCumulativeTotalTokens)
        {
            _lastCumulativeTotalTokens = cumulativeTotal;
            _tokenCountTurns.Add(new SessionLogTurnUsage(
                TurnId: null,
                TimestampMs: ts,
                Model: _model,
                InputTokens: input,
                OutputTokens: output,
                CacheReadTokens: cached,
                CacheCreationTokens: cacheWrite,
                CostUsd: null));
        }
    }

    private void HandleTokenUsageRecord(JsonElement payload, long ts)
    {
        if (Str(payload, "model") is { Length: > 0 } model)
        {
            _model = model;
        }

        var responseId = Str(payload, "response_id");
        if (responseId is not null && !_seenResponseIds.Add(responseId))
        {
            return;
        }

        if (!payload.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var input = Long(usage, "input_tokens") ?? 0;
        var cached = Long(usage, "cached_input_tokens") ?? 0;
        var cacheWrite = Long(usage, "cache_write_input_tokens") ?? 0;
        var output = Long(usage, "output_tokens") ?? 0;
        var totalTokens = Long(usage, "total_tokens") ?? (input + output);

        var effectiveWindow = ModelContextWindows.Resolve(ProviderKind.Codex, _model, _contextWindow);
        if (_tokenCountTurns.Count == 0)
        {
            _latestUsage = new SessionLogTokenUsage(input, cacheWrite, cached, output, totalTokens, effectiveWindow, ReportedCostUsd: null);
            _contextPercent = ModelContextWindows.ComputePercent(totalTokens, effectiveWindow);
        }

        _recordTurns.Add(new SessionLogTurnUsage(
            TurnId: responseId ?? Str(payload, "turn_id"),
            TimestampMs: ts,
            Model: _model,
            InputTokens: input,
            OutputTokens: output,
            CacheReadTokens: cached,
            CacheCreationTokens: cacheWrite,
            CostUsd: null));
    }

    private static string? FormatCommand(JsonElement payload)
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

    private static string FormatPatchFiles(JsonElement payload, string verb)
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
                return $"{verb} {string.Join(", ", files)}";
            }
        }

        return $"{verb} workspace files";
    }

    private static string? ExtractUserQuestion(JsonElement payload)
    {
        if (Str(payload, "question") is { Length: > 0 } direct)
        {
            return direct;
        }

        if (payload.TryGetProperty("questions", out var questions) && questions.ValueKind == JsonValueKind.Array)
        {
            foreach (var q in questions.EnumerateArray())
            {
                if (q.ValueKind == JsonValueKind.Object && Str(q, "question") is { Length: > 0 } text)
                {
                    return text;
                }
            }
        }

        return Str(payload, "prompt") ?? Str(payload, "message");
    }

    private static string? ExtractMessageText(JsonElement payload)
    {
        if (!payload.TryGetProperty("content", out var content))
        {
            return null;
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString();
        }

        if (content.ValueKind == JsonValueKind.Array)
        {
            string? latest = null;
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var t = Str(part, "type");
                if (t is "output_text" or "text" && Str(part, "text") is { Length: > 0 } text)
                {
                    latest = text;
                }
            }

            return latest;
        }

        return null;
    }

    private static string? ExtractToolInputQuestion(JsonElement payload)
    {
        var raw = Str(payload, "arguments") ?? Str(payload, "input");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                return ExtractUserQuestion(doc.RootElement);
            }
        }
        catch (JsonException)
        {
            return raw;
        }

        return null;
    }

    private static string SummarizeToolCall(string name, JsonElement payload)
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
                        var cmd = FormatCommand(doc.RootElement);
                        if (!string.IsNullOrWhiteSpace(cmd))
                        {
                            return $"Running: {cmd}";
                        }
                    }
                }
                catch (JsonException)
                {
                    return $"Running: {raw}";
                }
            }

            return "Running command\u2026";
        }

        return $"Using {name}";
    }

    private static string? Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static long? Long(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var value) ? value : null;
}
