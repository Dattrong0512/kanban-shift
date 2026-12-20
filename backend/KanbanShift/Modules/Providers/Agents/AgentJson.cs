using System.Text.Json.Nodes;

namespace KanbanShift.Modules.Providers.Agents;

/// <summary>Shared JSON node extraction helpers for provider agent parsers.</summary>
internal static class AgentJson
{
    public static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
