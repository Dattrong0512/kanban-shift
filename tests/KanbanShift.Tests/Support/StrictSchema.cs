using System.Text.Json.Nodes;

namespace KanbanShift.Tests;

/// <summary>Codex rejects an output schema with an optional property or an open object, at any depth.</summary>
internal static class StrictSchema
{
    internal static void Check(string schema) => Check(JsonNode.Parse(schema)!);

    private static void Check(JsonNode node)
    {
        if (node["properties"] is JsonObject properties)
        {
            Assert.False(node["additionalProperties"]!.GetValue<bool>());
            Assert.Equal(properties.Select(p => p.Key).Order(), node["required"]!.AsArray().Select(r => r!.GetValue<string>()).Order());
            foreach (var (_, child) in properties)
            {
                Check(child!);
            }
        }

        if (node["items"] is { } items)
        {
            Check(items);
        }

        foreach (var choice in node["anyOf"] as JsonArray ?? [])
        {
            Check(choice!);
        }
    }
}
