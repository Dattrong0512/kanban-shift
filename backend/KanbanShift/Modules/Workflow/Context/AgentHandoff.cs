using System.Text.Json.Nodes;

namespace KanbanShift.Modules.Workflow.Context;

/// <summary>
/// D40: what an agent leaves for whoever goes on: the next step, a worker, or the Lead after a change of its provider. Every agent uses the
/// same shape, so the host can check it and pass on only what the next one needs.
/// </summary>
internal sealed record AgentHandoff(
    IReadOnlyList<string> Completed,
    IReadOnlyList<AgentHandoff.Decision> Decisions,
    IReadOnlyList<AgentHandoff.InterfaceChange> InterfaceChanges,
    IReadOnlyList<string> Constraints,
    IReadOnlyList<string> Unresolved,
    IReadOnlyList<string> NextActions,
    IReadOnlyList<AgentHandoff.Proof> Evidence)
{
    internal sealed record Decision(string Topic, string Choice, string Reason);

    internal sealed record InterfaceChange(string Name, string Change);

    internal sealed record Proof(string Claim, string Source);

    private const int MaxItems = 20;
    private const int MaxText = 600;
    private const int MaxTopic = 120;

    public static readonly AgentHandoff Empty = new([], [], [], [], [], [], []);

    /// <summary>For the output schema of a step. Strict: every property is required, and an empty list says "nothing".</summary>
    public const string Schema = """
        {"type":"object","additionalProperties":false,
         "required":["completed","decisions","interfaceChanges","constraints","unresolved","nextActions","evidence"],
         "properties":{
           "completed":{"type":"array","items":{"type":"string"}},
           "decisions":{"type":"array","items":{"type":"object","additionalProperties":false,"required":["topic","choice","reason"],
             "properties":{"topic":{"type":"string"},"choice":{"type":"string"},"reason":{"type":"string"}}}},
           "interfaceChanges":{"type":"array","items":{"type":"object","additionalProperties":false,"required":["name","change"],
             "properties":{"name":{"type":"string"},"change":{"type":"string"}}}},
           "constraints":{"type":"array","items":{"type":"string"}},
           "unresolved":{"type":"array","items":{"type":"string"}},
           "nextActions":{"type":"array","items":{"type":"string"}},
           "evidence":{"type":"array","items":{"type":"object","additionalProperties":false,"required":["claim","source"],
             "properties":{"claim":{"type":"string"},"source":{"type":"string"}}}}}}
        """;

    public const string Rule =
        "In handoff, write short facts for the agent that goes on without this conversation: what is completed, decisions with their reason, changed "
        + "interfaces, constraints to keep, what is unresolved, next actions, and evidence with its source (file:line or command). Leave out what "
        + "the plan or the diff already says. Use empty lists when there is nothing.";

    /// <summary>
    /// Null when the shape is wrong. A missing handoff is an empty one: it is extra information, and an answer that is right otherwise must not fail
    /// for it.
    /// </summary>
    public static AgentHandoff? Parse(JsonNode? output)
    {
        if (output is not JsonObject answer || answer["handoff"] is not { } node)
        {
            return Empty;
        }

        if (node is not JsonObject h || Texts(h["completed"]) is not { } completed || Texts(h["constraints"]) is not { } constraints
            || Texts(h["unresolved"]) is not { } unresolved || Texts(h["nextActions"]) is not { } next
            || Items(h["decisions"], o => Pair(o, "topic", "choice") is var (topic, choice) ? new Decision(topic, choice, Text(o["reason"]) ?? "") : null) is not { } decisions
            || Items(h["interfaceChanges"], o => Pair(o, "name", "change") is var (name, change) ? new InterfaceChange(name, change) : null) is not { } interfaces
            || Items(h["evidence"], o => Pair(o, "claim", "source") is var (claim, source) ? new Proof(claim, source) : null) is not { } evidence)
        {
            return null;
        }

        return new AgentHandoff(completed, decisions, interfaces, constraints, unresolved, next, evidence);
    }

    private static List<string>? Texts(JsonNode? node) =>
        node is null ? [] : StepContracts.Strings(node) is { } all ? [.. all.Select(Cap).Where(t => t.Length > 0).Take(MaxItems)] : null;

    private static List<T>? Items<T>(JsonNode? node, Func<JsonObject, T?> read)
        where T : class
    {
        if (node is null)
        {
            return [];
        }

        if (node is not JsonArray array)
        {
            return null;
        }

        var items = new List<T>();
        foreach (var x in array.Take(MaxItems))
        {
            if (x is not JsonObject o || read(o) is not { } item)
            {
                return null;
            }

            items.Add(item);
        }

        return items;
    }

    private static (string First, string Second)? Pair(JsonObject o, string first, string second)
    {
        if (Text(o[first]) is not { Length: > 0 } a || Text(o[second]) is not { Length: > 0 } b)
        {
            return null;
        }

        return (a.Length <= MaxTopic ? a : a[..MaxTopic], b);
    }

    private static string? Text(JsonNode? node) => StepContracts.Str(node) is { } text ? Cap(text) : null;

    private static string Cap(string text)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= MaxText ? line : line[..MaxText].TrimEnd() + " […]";
    }
}
