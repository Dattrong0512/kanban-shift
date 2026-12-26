using System.Text.Json;
using System.Text.Json.Nodes;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Providers.Agents.Transcripts;

internal sealed class ClaudeTranscriptDecoder : ITranscriptDecoder
{
    private readonly HashSet<string> _reportedUsage = new(StringComparer.Ordinal);
    private bool _turnCompleted;

    public event Action<string>? UserMessage;

    public IEnumerable<AgentEvent> Decode(string line)
    {
        string? userText = null;
        IReadOnlyList<AgentEvent> events;

        try
        {
            if (JsonNode.Parse(line) is not JsonObject entry ||
                TranscriptFields.IsTrue(entry["isSidechain"]) ||
                TranscriptFields.IsTrue(entry["isMeta"]))
            {
                return [];
            }

            events = AgentJson.Str(entry["type"]) switch
            {
                "assistant" when entry["message"] is JsonObject message => DecodeAssistant(message),
                "user" when entry["message"] is JsonObject message => DecodeUser(
                    message["content"], AgentJson.Str(entry["promptSource"]), out userText),
                "system" => DecodeSystem(entry),
                _ => [],
            };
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

    private List<AgentEvent> DecodeAssistant(JsonObject message)
    {
        var events = new List<AgentEvent>();
        var messageId = AgentJson.Str(message["id"]);

        if (message["content"] is JsonArray blocks)
        {
            foreach (var item in blocks)
            {
                if (item is not JsonObject block)
                {
                    continue;
                }

                switch (AgentJson.Str(block["type"]))
                {
                    case "text" when AgentJson.Str(block["text"]) is { } text:
                        events.Add(new(AgentEventKind.MessageCompleted) { MessageId = messageId, Text = text });
                        break;

                    case "thinking" when AgentJson.Str(block["thinking"]) is { } thinking:
                        events.Add(new(AgentEventKind.ReasoningDelta) { Text = thinking });
                        break;

                    case "tool_use" when AgentJson.Str(block["id"]) is { } callId &&
                        AgentJson.Str(block["name"]) is { } toolName:
                        events.Add(new(AgentEventKind.ToolStarted)
                        {
                            CallId = callId,
                            ToolName = toolName,
                            Input = block["input"]?.DeepClone(),
                        });
                        break;
                }
            }
        }
        else if (AgentJson.Str(message["content"]) is { } text)
        {
            events.Add(new(AgentEventKind.MessageCompleted) { MessageId = messageId, Text = text });
        }

        if (message["usage"] is JsonObject usage && (messageId is null || !_reportedUsage.Contains(messageId)))
        {
            events.Add(new(AgentEventKind.Usage) { MessageId = messageId, Usage = usage.DeepClone() });
            if (messageId is not null)
            {
                _reportedUsage.Add(messageId);
            }
        }

        if (events.Count > 0)
        {
            _turnCompleted = false;
        }

        return events;
    }

    private List<AgentEvent> DecodeUser(JsonNode? content, string? promptSource, out string? userText)
    {
        var events = new List<AgentEvent>();
        var textParts = new List<string>();
        var interrupted = false;

        if (content is JsonArray blocks)
        {
            foreach (var item in blocks)
            {
                if (item is not JsonObject block)
                {
                    continue;
                }

                switch (AgentJson.Str(block["type"]))
                {
                    case "text" when AgentJson.Str(block["text"]) is { } text:
                        AddText(text);
                        break;

                    case "tool_result" when AgentJson.Str(block["tool_use_id"]) is { } callId:
                        events.Add(new(AgentEventKind.ToolCompleted)
                        {
                            CallId = callId,
                            IsError = TranscriptFields.IsTrue(block["is_error"]),
                            Text = TranscriptFields.LimitToolText(ReadToolText(block["content"])),
                        });
                        break;
                }
            }
        }
        else if (AgentJson.Str(content) is { } text)
        {
            AddText(text);
        }

        userText = null;
        if (textParts.Count > 0)
        {
            _turnCompleted = false;

            if (promptSource is null or "typed")
            {
                userText = string.Join('\n', textParts);
            }
        }

        // Claude writes nothing more for a turn that the user stopped.
        if (interrupted && !_turnCompleted)
        {
            _turnCompleted = true;
            events.Add(new(AgentEventKind.TurnCompleted) { Status = "interrupted" });
        }

        return events;

        void AddText(string text)
        {
            if (text.Trim() is "[Request interrupted by user]" or "[Request interrupted by user for tool use]")
            {
                interrupted = true;
            }
            else if (!string.IsNullOrWhiteSpace(text))
            {
                textParts.Add(text);
            }
        }
    }

    private IReadOnlyList<AgentEvent> DecodeSystem(JsonObject entry)
    {
        if (_turnCompleted || AgentJson.Str(entry["subtype"]) is not ("turn_duration" or "stop_hook_summary"))
        {
            return [];
        }

        _turnCompleted = true;

        return [new(AgentEventKind.TurnCompleted) { Status = "completed" }];
    }

    private static string? ReadToolText(JsonNode? content)
    {
        if (content is not JsonArray blocks)
        {
            return AgentJson.Str(content);
        }

        var textParts = new List<string>();
        foreach (var item in blocks)
        {
            if (item is JsonObject block &&
                AgentJson.Str(block["type"]) == "text" &&
                AgentJson.Str(block["text"]) is { } text)
            {
                textParts.Add(text);
            }
        }

        return textParts.Count > 0 ? string.Join('\n', textParts) : null;
    }
}
