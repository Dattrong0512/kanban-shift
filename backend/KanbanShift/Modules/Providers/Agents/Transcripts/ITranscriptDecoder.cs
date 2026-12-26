using System.Text;
using System.Text.Json.Nodes;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Providers.Agents.Transcripts;

internal interface ITranscriptDecoder
{
    IEnumerable<AgentEvent> Decode(string line);
}

internal static class TranscriptFields
{
    internal static bool IsTrue(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var result) && result;

    internal static string? LimitToolText(string? text)
    {
        const int maxBytes = 64 * 1024;

        if (text is null || Encoding.UTF8.GetByteCount(text) <= maxBytes)
        {
            return text;
        }

        var bytes = 0;
        var characters = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            bytes += rune.Utf8SequenceLength;
            if (bytes > maxBytes)
            {
                break;
            }

            characters += rune.Utf16SequenceLength;
        }

        return text[..characters];
    }
}
