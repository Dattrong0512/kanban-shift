using System.Globalization;
using System.Text.Json;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Sessions.SessionLogs;

/// <summary>
/// Stateful incremental parser for Claude Code session JSONL logs
/// (<c>%USERPROFILE%\.claude\projects\&lt;slug&gt;\&lt;session-id&gt;.jsonl</c>).
/// Extracts card-level activity, context percentage, user-attention state, and deduplicated per-turn usage/cost.
/// </summary>
internal sealed class ClaudeSessionLogParser(SecretRedactor redactor, string? initialPermissionMode = null, string? defaultModel = null)
{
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

    private static readonly HashSet<string> QuestionTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "AskUserQuestion",
        "ask_user_question",
    };

    private static readonly HashSet<string> PlanApprovalTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "ExitPlanMode",
        "exit_plan_mode",
    };

    private readonly Dictionary<string, PendingTool> _pendingTools = new(StringComparer.Ordinal);
    private readonly List<SessionLogTurnUsage> _turns = [];
    private readonly Dictionary<string, int> _turnIndexById = new(StringComparer.Ordinal);
    private readonly string? _initialPermissionMode = initialPermissionMode;
    private readonly string? _defaultModel = defaultModel;

    private string? _permissionMode = initialPermissionMode;
    private string? _cliSessionId;
    private string? _workspacePath;
    private string? _model = defaultModel;
    private string? _effort;
    private string? _lastLine;
    private long? _reportedContextWindow;
    private int? _contextPercent;
    private bool _explicitApprovalPending;
    private string? _explicitApprovalReason;
    private bool _turnCompleted;
    private bool _hasError;
    private long _updatedAt;
    private SessionLogTokenUsage? _latestUsage;
    private decimal? _reportedTotalCostUsd;
    private bool _hasData;

    private sealed record PendingTool(string Name, string? ApprovalLine, string? RunningLine, bool IsQuestion, bool IsPlanApproval, bool Executing);

    internal void Reset()
    {
        _pendingTools.Clear();
        _turns.Clear();
        _turnIndexById.Clear();
        _permissionMode = _initialPermissionMode;
        _cliSessionId = null;
        _workspacePath = null;
        _model = _defaultModel;
        _effort = null;
        _lastLine = null;
        _reportedContextWindow = null;
        _contextPercent = null;
        _explicitApprovalPending = false;
        _explicitApprovalReason = null;
        _turnCompleted = false;
        _hasError = false;
        _updatedAt = 0;
        _latestUsage = null;
        _reportedTotalCostUsd = null;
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

            var ts = ParseTimestampMs(root, "timestamp") ?? fallbackTimestampMs;
            if (ts > _updatedAt)
            {
                _updatedAt = ts;
            }

            _cliSessionId ??= Str(root, "sessionId") ?? Str(root, "session_id");
            if (Str(root, "cwd") is { Length: > 0 } cwd)
            {
                _workspacePath = cwd;
            }

            if (Str(root, "permissionMode") is { Length: > 0 } permMode)
            {
                _permissionMode = permMode;
            }

            if (Str(root, "effort") is { Length: > 0 } eff)
            {
                _effort = eff;
            }
            else if (Str(root, "perTurnEffort") is { Length: > 0 } turnEff)
            {
                _effort = turnEff;
            }

            var type = Str(root, "type");
            switch (type)
            {
                case "system":
                    HandleSystem(root);
                    break;
                case "user":
                    HandleUser(root);
                    break;
                case "assistant":
                    HandleAssistant(root, ts);
                    break;
                case "progress":
                    HandleProgress(root);
                    break;
                case "control_request":
                case "permission_request":
                case "approval_request":
                    HandleApprovalRequest(root);
                    break;
                case "control_response":
                case "permission_response":
                case "approval_response":
                    _explicitApprovalPending = false;
                    _explicitApprovalReason = null;
                    break;
                case "result":
                    HandleResult(root, ts);
                    break;
                case "cost-state":
                    HandleCostState(root);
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

        var (needsUser, reason, overrideLine) = ComputeNeedsUser();
        var effectiveLine = overrideLine ?? _lastLine;
        var updatedAt = _updatedAt > 0 ? _updatedAt : fallbackTimestampMs;
        return new SessionLogSnapshot(
            ProviderKind.ClaudeCode,
            _cliSessionId,
            _model,
            _effort,
            effectiveLine,
            _contextPercent,
            needsUser,
            reason,
            _turnCompleted,
            _hasError,
            updatedAt,
            _latestUsage);
    }

    internal SessionLogUsageReport BuildUsageReport(string filePath, long fallbackTimestampMs) =>
        new(
            ProviderKind.ClaudeCode,
            _cliSessionId,
            _workspacePath,
            _model,
            [.. _turns],
            _reportedTotalCostUsd,
            filePath,
            _updatedAt > 0 ? _updatedAt : fallbackTimestampMs);

    private void HandleSystem(JsonElement root)
    {
        if (Str(root, "model") is { Length: > 0 } model)
        {
            _model = model;
        }

        var subtype = Str(root, "subtype");
        if (subtype is not null && (subtype.Contains("permission", StringComparison.OrdinalIgnoreCase)
            || subtype.Contains("approval", StringComparison.OrdinalIgnoreCase)
            || subtype.Contains("elicitation", StringComparison.OrdinalIgnoreCase)))
        {
            _explicitApprovalPending = true;
            _explicitApprovalReason = subtype.Contains("elicitation", StringComparison.OrdinalIgnoreCase)
                ? "Needs your answer"
                : "Approval needed";
            var msg = Str(root, "message") ?? Str(root, "description");
            if (AgentLineFormatter.Format(msg, redactor) is { } formatted)
            {
                _lastLine = formatted;
            }
        }
    }

    private void HandleUser(JsonElement root)
    {
        var hasToolResult = false;
        if (root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object
            && msg.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                if (block.ValueKind == JsonValueKind.Object && Str(block, "type") == "tool_result")
                {
                    hasToolResult = true;
                    var toolUseId = Str(block, "tool_use_id");
                    if (toolUseId is not null)
                    {
                        _pendingTools.Remove(toolUseId);
                    }
                }
            }
        }

        if (hasToolResult)
        {
            if (_pendingTools.Count == 0)
            {
                _explicitApprovalPending = false;
                _explicitApprovalReason = null;
            }

            _turnCompleted = false;
            return;
        }

        // Human prompt starts a new turn.
        _pendingTools.Clear();
        _explicitApprovalPending = false;
        _explicitApprovalReason = null;
        _turnCompleted = false;
        _hasError = false;
    }

    private void HandleAssistant(JsonElement root, long ts)
    {
        if (!root.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (Str(msg, "model") is { Length: > 0 } model)
        {
            _model = model;
        }
        else if (Str(root, "requestedModel") is { Length: > 0 } requestedModel)
        {
            _model ??= requestedModel;
        }

        var stopReason = Str(msg, "stop_reason");
        var messageId = Str(msg, "id") ?? Str(root, "requestId") ?? Str(root, "uuid");
        var costUsd = Dec(root, "costUSD") ?? Dec(root, "total_cost_usd");

        if (msg.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            RecordAssistantUsage(usage, messageId, ts, costUsd);
        }

        var sawToolUse = false;
        if (msg.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var blockType = Str(block, "type");
                if (blockType == "text")
                {
                    var formatted = AgentLineFormatter.ExtractLastMeaningfulLine(Str(block, "text"), redactor);
                    if (formatted is not null)
                    {
                        _lastLine = formatted;
                    }
                }
                else if (blockType == "tool_use")
                {
                    sawToolUse = true;
                    HandleToolUse(block);
                }
            }
        }

        if (Str(root, "error") is { Length: > 0 } err)
        {
            _hasError = true;
            var formatted = AgentLineFormatter.Format(err, redactor);
            if (formatted is not null)
            {
                _lastLine = formatted;
            }
        }

        if (string.Equals(stopReason, "end_turn", StringComparison.OrdinalIgnoreCase) && !sawToolUse && _pendingTools.Count == 0)
        {
            _turnCompleted = true;
            _explicitApprovalPending = false;
            _explicitApprovalReason = null;
        }
        else if (sawToolUse || string.Equals(stopReason, "tool_use", StringComparison.OrdinalIgnoreCase))
        {
            _turnCompleted = false;
        }
    }

    private void HandleToolUse(JsonElement block)
    {
        var toolId = Str(block, "id") ?? Guid.NewGuid().ToString("N");
        var name = Str(block, "name") ?? "tool";
        var hasInput = block.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object;

        var isQuestion = QuestionTools.Contains(name);
        var isPlanApproval = PlanApprovalTools.Contains(name);

        string? runningLine;
        string? approvalLine = null;
        if (isQuestion)
        {
            var question = hasInput ? ExtractQuestionText(input) : null;
            runningLine = AgentLineFormatter.Format(question ?? "Waiting for your answer", redactor);
            approvalLine = runningLine;
        }
        else if (isPlanApproval)
        {
            runningLine = AgentLineFormatter.Format("Plan ready for your approval", redactor);
            approvalLine = runningLine;
        }
        else if (ShellTools.Contains(name))
        {
            var cmd = hasInput ? (Str(input, "command") ?? Str(input, "cmd")) : null;
            runningLine = AgentLineFormatter.Format(cmd is null ? $"Running {name}…" : $"Running: {cmd}", redactor);
            approvalLine = AgentLineFormatter.Format(cmd is null ? $"Wants to run {name}" : $"Wants to run: {cmd}", redactor);
        }
        else if (EditTools.Contains(name))
        {
            var path = hasInput ? (Str(input, "file_path") ?? Str(input, "path") ?? Str(input, "notebook_path")) : null;
            var target = AgentLineFormatter.ShortPath(path);
            runningLine = AgentLineFormatter.Format($"Editing {target}", redactor);
            approvalLine = AgentLineFormatter.Format($"Wants to edit {target}", redactor);
        }
        else if (name.Equals("Read", StringComparison.OrdinalIgnoreCase) || name.Equals("View", StringComparison.OrdinalIgnoreCase))
        {
            var path = hasInput ? (Str(input, "file_path") ?? Str(input, "path")) : null;
            runningLine = AgentLineFormatter.Format($"Reading {AgentLineFormatter.ShortPath(path)}", redactor);
        }
        else if (name.Equals("Grep", StringComparison.OrdinalIgnoreCase) || name.Equals("Glob", StringComparison.OrdinalIgnoreCase))
        {
            var pattern = hasInput ? (Str(input, "pattern") ?? Str(input, "query")) : null;
            runningLine = AgentLineFormatter.Format(pattern is null ? $"Searching workspace ({name})" : $"Searching {pattern}", redactor);
        }
        else
        {
            var detail = hasInput ? (Str(input, "description") ?? Str(input, "path") ?? Str(input, "query")) : null;
            runningLine = AgentLineFormatter.Format(detail is null ? $"Using {name}" : $"{name}: {detail}", redactor);
            approvalLine = AgentLineFormatter.Format(detail is null ? $"Wants to use {name}" : $"Wants to use {name}: {detail}", redactor);
        }

        _pendingTools[toolId] = new PendingTool(name, approvalLine, runningLine, isQuestion, isPlanApproval, Executing: false);
        if (runningLine is not null)
        {
            _lastLine = runningLine;
        }
    }

    private void HandleProgress(JsonElement root)
    {
        var toolUseId = Str(root, "parentToolUseID") ?? Str(root, "toolUseID") ?? Str(root, "tool_use_id");
        if (toolUseId is not null && _pendingTools.TryGetValue(toolUseId, out var tool))
        {
            _pendingTools[toolUseId] = tool with
            {
                Executing = true,
            };
        }

        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            var output = Str(data, "output") ?? Str(data, "fullOutput") ?? Str(data, "message");
            if (AgentLineFormatter.ExtractLastMeaningfulLine(output, redactor) is { } line)
            {
                _lastLine = line;
            }
        }
    }

    private void HandleApprovalRequest(JsonElement root)
    {
        _explicitApprovalPending = true;
        _explicitApprovalReason = "Approval needed";
        var request = root.TryGetProperty("request", out var reqObj) && reqObj.ValueKind == JsonValueKind.Object ? reqObj : root;
        var toolName = Str(request, "tool_name") ?? Str(request, "toolName");
        var description = Str(request, "description");
        string? command = null;
        if (request.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object)
        {
            command = Str(input, "command") ?? Str(input, "cmd");
        }

        var text = command is not null
            ? $"Wants to run: {command}"
            : description ?? (toolName is not null ? $"Wants to use {toolName}" : "Approval needed");
        if (AgentLineFormatter.Format(text, redactor) is { } formatted)
        {
            _lastLine = formatted;
        }
    }

    private void HandleResult(JsonElement root, long ts)
    {
        var cost = Dec(root, "total_cost_usd") ?? Dec(root, "costUSD");
        if (cost is not null)
        {
            _reportedTotalCostUsd = cost;
        }

        ReadModelUsage(root);
        var isError = root.TryGetProperty("is_error", out var errProp) && errProp.ValueKind == JsonValueKind.True;
        _hasError = isError;
        _turnCompleted = true;
        _pendingTools.Clear();
        _explicitApprovalPending = false;
        _explicitApprovalReason = null;

        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object && _latestUsage is null)
        {
            RecordAssistantUsage(usage, Str(root, "uuid") ?? "result", ts, cost);
        }

        var resultText = Str(root, "result");
        if (AgentLineFormatter.ExtractLastMeaningfulLine(resultText, redactor) is { } formatted)
        {
            _lastLine = formatted;
        }
    }

    private void HandleCostState(JsonElement root)
    {
        if (Dec(root, "totalCostUSD") is { } totalCost)
        {
            _reportedTotalCostUsd = totalCost;
        }

        ReadModelUsage(root);
    }

    private void ReadModelUsage(JsonElement root)
    {
        if (!root.TryGetProperty("modelUsage", out var modelUsage) || modelUsage.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var entry in modelUsage.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (Long(entry.Value, "contextWindow") is > 0 and var window)
            {
                if (_model is null || string.Equals(entry.Name, _model, StringComparison.OrdinalIgnoreCase))
                {
                    _reportedContextWindow = window;
                    if (_latestUsage is not null)
                    {
                        _contextPercent = ModelContextWindows.ComputePercent(_latestUsage.TotalTokens, window);
                    }
                }
            }
        }
    }

    private void RecordAssistantUsage(JsonElement usage, string? messageId, long ts, decimal? costUsd)
    {
        var input = Long(usage, "input_tokens") ?? 0;
        var cacheCreate = Long(usage, "cache_creation_input_tokens") ?? 0;
        var cacheRead = Long(usage, "cache_read_input_tokens") ?? 0;
        var output = Long(usage, "output_tokens") ?? 0;
        var totalInput = input + cacheCreate + cacheRead;
        var totalContext = totalInput + output;

        var window = ModelContextWindows.Resolve(ProviderKind.ClaudeCode, _model, _reportedContextWindow);
        _latestUsage = new SessionLogTokenUsage(input, cacheCreate, cacheRead, output, totalContext, window, costUsd);
        _contextPercent = ModelContextWindows.ComputePercent(totalContext, window);

        var turn = new SessionLogTurnUsage(messageId, ts, _model, totalInput, output, cacheRead, cacheCreate, costUsd);
        if (messageId is not null && _turnIndexById.TryGetValue(messageId, out var existingIdx))
        {
            // Claude Code writes multiple assistant JSONL entries per content block sharing message.id.
            // Overwrite the prior block entry instead of double-counting tokens, preserving any earlier cost.
            _turns[existingIdx] = turn with
            {
                CostUsd = costUsd ?? _turns[existingIdx].CostUsd,
            };
            return;
        }

        if (messageId is not null)
        {
            _turnIndexById[messageId] = _turns.Count;
        }

        _turns.Add(turn);
    }

    private (bool NeedsUser, string? Reason, string? OverrideLine) ComputeNeedsUser()
    {
        if (_explicitApprovalPending)
        {
            return (true, _explicitApprovalReason ?? "Approval needed", null);
        }

        foreach (var pending in _pendingTools.Values)
        {
            if (pending.IsQuestion)
            {
                return (true, "Needs your answer", pending.ApprovalLine);
            }
        }

        foreach (var pending in _pendingTools.Values)
        {
            if (pending.IsPlanApproval)
            {
                return (true, "Approval needed", pending.ApprovalLine);
            }
        }

        if (IsBypassMode(_permissionMode))
        {
            return (false, null, null);
        }

        var autoAcceptEdits = string.Equals(_permissionMode, "acceptEdits", StringComparison.OrdinalIgnoreCase);
        var readOnlyMode = string.Equals(_permissionMode, "plan", StringComparison.OrdinalIgnoreCase)
            || string.Equals(_permissionMode, "readOnly", StringComparison.OrdinalIgnoreCase);
        if (readOnlyMode)
        {
            return (false, null, null);
        }

        foreach (var pending in _pendingTools.Values)
        {
            if (pending.Executing)
            {
                continue;
            }

            if (ShellTools.Contains(pending.Name))
            {
                return (true, "Approval needed", pending.ApprovalLine);
            }

            if (!autoAcceptEdits && EditTools.Contains(pending.Name))
            {
                return (true, "Approval needed", pending.ApprovalLine);
            }
        }

        return (false, null, null);
    }

    private static bool IsBypassMode(string? mode) =>
        string.Equals(mode, "bypassPermissions", StringComparison.OrdinalIgnoreCase)
        || string.Equals(mode, "fullAccess", StringComparison.OrdinalIgnoreCase)
        || string.Equals(mode, "dontAsk", StringComparison.OrdinalIgnoreCase);

    private static string? ExtractQuestionText(JsonElement input)
    {
        if (Str(input, "question") is { Length: > 0 } direct)
        {
            return direct;
        }

        if (input.TryGetProperty("questions", out var questions) && questions.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in questions.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && Str(item, "question") is { Length: > 0 } q)
                {
                    return q;
                }
            }
        }

        return Str(input, "prompt") ?? Str(input, "message");
    }

    internal static long? ParseTimestampMs(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var numeric))
        {
            return numeric < 10_000_000_000L ? numeric * 1000L : numeric;
        }

        if (prop.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(prop.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
        {
            return dto.ToUnixTimeMilliseconds();
        }

        return null;
    }

    private static string? Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static long? Long(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var value) ? value : null;

    private static decimal? Dec(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetDecimal(out var value) ? value : null;
}
