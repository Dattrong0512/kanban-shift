using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Providers.Agents.Transcripts;

internal sealed class AntigravityTranscriptDecoder : ITranscriptDecoder
{
    private readonly HashSet<long> _handledSteps = [];
    private Queue<string?> _pendingCalls = new();

    public event Action<string>? UserMessage;

    public IEnumerable<AgentEvent> Decode(string line)
    {
        string? userText = null;
        IReadOnlyList<AgentEvent> events;

        try
        {
            if (JsonNode.Parse(line) is not JsonObject entry ||
                TranscriptFields.IsTrue(entry["isSidechain"]) ||
                TranscriptFields.IsTrue(entry["isMeta"]) ||
                AgentJson.Str(entry["status"]) is not ("DONE" or "ERROR") ||
                entry["step_index"] is not JsonValue index ||
                !index.TryGetValue<long>(out var step) ||
                step < 0 ||
                _handledSteps.Contains(step))
            {
                return [];
            }

            var isError = AgentJson.Str(entry["status"]) == "ERROR";
            switch (AgentJson.Str(entry["type"]))
            {
                case "USER_INPUT":
                    userText = ReadUserText(entry);
                    events = [];
                    break;

                case "PLANNER_RESPONSE":
                    if (entry["tool_calls"] is not (null or JsonArray))
                    {
                        return [];
                    }

                    events = DecodePlanner(entry, step, isError);
                    break;

                case "GENERIC":
                    events = DecodeToolResult(entry, isError);
                    break;

                default:
                    return [];
            }

            _handledSteps.Add(step);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return [];
        }

        if (userText is not null)
        {
            UserMessage?.Invoke(userText);
        }

        return events;
    }

    private List<AgentEvent> DecodePlanner(JsonObject entry, long step, bool isError)
    {
        var events = new List<AgentEvent>();
        var calls = new Queue<string?>();
        var messageId = $"step-{step.ToString(CultureInfo.InvariantCulture)}";
        var text = AgentJson.Str(entry["content"]);
        var hasText = !string.IsNullOrWhiteSpace(text);

        if (AgentJson.Str(entry["thinking"]) is { } thinking)
        {
            events.Add(new(AgentEventKind.ReasoningDelta) { Text = thinking });
        }

        if (hasText)
        {
            events.Add(new(AgentEventKind.MessageCompleted) { MessageId = messageId, Text = text });
        }

        if (entry["tool_calls"] is JsonArray toolCalls)
        {
            for (var i = 0; i < toolCalls.Count; i++)
            {
                if (toolCalls[i] is not JsonObject call || AgentJson.Str(call["name"]) is not { } name)
                {
                    calls.Enqueue(null);
                    continue;
                }

                var callId = $"{messageId}-{i.ToString(CultureInfo.InvariantCulture)}";
                events.Add(new(AgentEventKind.ToolStarted)
                {
                    CallId = callId,
                    ToolName = name,
                    Input = call["args"]?.DeepClone(),
                });
                calls.Enqueue(callId);
            }
        }

        if (ReadUsage(entry) is { } usage)
        {
            events.Add(new(AgentEventKind.Usage) { MessageId = messageId, Usage = usage });
        }

        if (!isError && hasText && calls.Count == 0)
        {
            events.Add(new(AgentEventKind.TurnCompleted) { Status = "completed" });
        }

        _pendingCalls = calls;

        return events;
    }

    private IReadOnlyList<AgentEvent> DecodeToolResult(JsonObject entry, bool isError)
    {
        var text = TranscriptFields.LimitToolText(AgentJson.Str(entry["content"]));
        if (!_pendingCalls.TryDequeue(out var callId) || callId is null)
        {
            return [];
        }

        return [new(AgentEventKind.ToolCompleted) { CallId = callId, IsError = isError, Text = text }];
    }

    private static string? ReadUserText(JsonObject entry)
    {
        const string open = "<USER_REQUEST>";
        const string close = "</USER_REQUEST>";

        if (AgentJson.Str(entry["source"]) is not (null or "USER_EXPLICIT") ||
            AgentJson.Str(entry["content"]) is not { } content)
        {
            return null;
        }

        var start = content.IndexOf(open, StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        start += open.Length;
        var end = content.IndexOf(close, start, StringComparison.Ordinal);
        if (end < 0)
        {
            return null;
        }

        var text = content[start..end].Trim();
        return text.Length > 0 ? text : null;
    }

    private static JsonNode? ReadUsage(JsonObject entry)
    {
        if (entry["usage"] is JsonObject usage)
        {
            return usage.DeepClone();
        }

        var tokens = new JsonObject();
        foreach (var (name, value) in entry)
        {
            if (name.EndsWith("_tokens", StringComparison.Ordinal) && value?.GetValueKind() == JsonValueKind.Number)
            {
                tokens.Add(name, value.DeepClone());
            }
        }

        return tokens.Count > 0 ? tokens : null;
    }
}
