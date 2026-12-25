using System.Text.Json.Nodes;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Workflow.Context;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow.Team;

/// <summary>D38: what the agents of a team answer, and the checks of the host. Nothing is read from free text.</summary>
internal static class TeamContracts
{
    /// <summary>How the Lead divides the work. It names either a worker of the user's list, or a provider, model and effort of its own choice.</summary>
    public const string SplitSchema = """
        {"type":"object","additionalProperties":false,"required":["summary","tasks"],
         "properties":{
           "summary":{"type":"string"},
           "tasks":{"type":"array","items":{"type":"object","additionalProperties":false,
             "required":["id","title","instructions","criterionIds","paths","dependsOn","worker","provider","model","effort"],
             "properties":{"id":{"type":"string"},"title":{"type":"string"},"instructions":{"type":"string"},
               "criterionIds":{"type":"array","items":{"type":"string"}},"paths":{"type":"array","items":{"type":"string"}},
               "dependsOn":{"type":"array","items":{"type":"string"}},"worker":{"type":["integer","null"]},
               "provider":{"type":["string","null"]},"model":{"type":["string","null"]},"effort":{"type":["string","null"]}}}}}}
        """;

    /// <summary>What a worker reports. KanbanShift computes the changed files itself.</summary>
    public static readonly string WorkerSchema = """
        {"type":"object","additionalProperties":false,"required":["status","summary","filesChanged","notes","question","handoff"],
         "properties":{"status":{"type":"string","enum":["done","needs_clarification","failed"]},"summary":{"type":"string"},
           "filesChanged":{"type":"array","items":{"type":"string"}},"notes":{"type":"string"},"question":{"type":["string","null"]},
           "handoff":HANDOFF}}
        """.Replace("HANDOFF", AgentHandoff.Schema, StringComparison.Ordinal);

    public const string ClarifySchema = """
        {"type":"object","additionalProperties":false,"required":["topic","answer","assumption"],
         "properties":{"topic":{"type":"string"},"answer":{"type":"string"},"assumption":{"type":"boolean"}}}
        """;

    /// <param name="Paths">The files and folders this task may change. An entry that ends in / is a folder.</param>
    /// <param name="Worker">The position in the user's list, starting with 1; null when the Lead chose the agent itself.</param>
    public sealed record SplitTask(string Id, string Title, string Instructions, IReadOnlyList<string> CriterionIds, IReadOnlyList<string> Paths,
        IReadOnlyList<string> DependsOn, int? Worker, string? Provider, string? Model, string? Effort);

    public sealed record SplitOutput(string Summary, IReadOnlyList<SplitTask> Tasks);

    /// <summary>Checks the shape only. Whether the tasks fit the ticket and its team is <see cref="Problems"/>.</summary>
    public static SplitOutput? ParseSplit(JsonNode? n)
    {
        if (n is not JsonObject o || StepContracts.Str(o["summary"]) is not { } summary || o["tasks"] is not JsonArray tasks)
        {
            return null;
        }

        var items = new List<SplitTask>();
        foreach (var x in tasks)
        {
            if (x is not JsonObject t || StepContracts.Str(t["id"]) is not { } id || StepContracts.Str(t["title"]) is not { } title
                || StepContracts.Str(t["instructions"]) is not { } instructions || StepContracts.Strings(t["criterionIds"]) is not { } criterionIds
                || StepContracts.Strings(t["paths"]) is not { } paths || StepContracts.Strings(t["dependsOn"]) is not { } dependsOn)
            {
                return null;
            }

            int? worker = t["worker"] is JsonValue v && v.TryGetValue<int>(out var number) ? number : null;
            items.Add(new SplitTask(id.Trim(), title.Trim(), instructions.Trim(), Trimmed(criterionIds), [.. paths.Select(Path)], Trimmed(dependsOn),
                worker, Text(t["provider"]), Text(t["model"]), Text(t["effort"])));
        }

        return new SplitOutput(summary.Trim(), items);
    }

    /// <summary>The rules a division has to keep, in words for the Lead. Empty when it can be used.</summary>
    /// <param name="offers">What the Lead may choose from; null when the user picked the workers.</param>
    /// <param name="review">Reviewers only read, so their parts may overlap, but none can wait for another one.</param>
    public static List<string> Problems(SplitOutput split, StepTeamDto team, IReadOnlyList<AcItemDto> criteria, IReadOnlyList<AgentChoices.Offer>? offers,
        bool review)
    {
        var problems = new List<string>();
        if (split.Tasks.Count > team.Limit())
        {
            problems.Add($"There are {split.Tasks.Count} tasks, but at most {team.Limit()} workers.");
        }

        foreach (var group in split.Tasks.GroupBy(t => t.Id, StringComparer.OrdinalIgnoreCase).Where(g => g.Key.Length == 0 || g.Count() > 1))
        {
            problems.Add(group.Key.Length == 0 ? "Every task needs an id." : $"The id {group.Key} is used more than once.");
        }

        foreach (var task in split.Tasks)
        {
            if (task.Title.Length == 0 || task.Instructions.Length == 0)
            {
                problems.Add($"{task.Id} needs a title and instructions.");
            }

            if (!review && task.Paths.Count == 0)
            {
                problems.Add($"{task.Id} needs the paths it may change.");
            }

            if (task.Paths.Any(p => p.Split('/').Contains("..") || System.IO.Path.IsPathRooted(p)))
            {
                problems.Add($"{task.Id} has a path outside the workspace.");
            }

            problems.AddRange(task.CriterionIds.Where(c => !criteria.Any(a => a.Key.Equals(c, StringComparison.OrdinalIgnoreCase)))
                .Select(c => $"{task.Id} names the unknown criterion {c}."));
            problems.AddRange(task.DependsOn.Where(d => !split.Tasks.Any(t => t.Id.Equals(d, StringComparison.OrdinalIgnoreCase)))
                .Select(d => $"{task.Id} depends on the unknown task {d}."));
            if (AgentProblem(task, team, offers) is { } problem)
            {
                problems.Add(problem);
            }
        }

        if (team.Selection == WorkerSelections.Manual)
        {
            problems.AddRange(split.Tasks.Where(t => t.Worker is not null).GroupBy(t => t.Worker).Where(g => g.Count() > 1)
                .Select(g => $"Worker {g.Key} has more than one task."));
        }

        if (review)
        {
            problems.AddRange(split.Tasks.Where(t => t.DependsOn.Count > 0).Select(t => $"{t.Id} must not depend on another task: all reviewers work at the same time."));
        }
        else if (problems.Count == 0)
        {
            if (Ordered(split.Tasks) is null)
            {
                problems.Add("The tasks depend on each other in a circle.");
            }
            else
            {
                problems.AddRange(Overlaps(split.Tasks));
            }
        }

        return problems;
    }

    /// <summary>The tasks with every dependency before what needs it, else in their own order. Null when they form a circle.</summary>
    public static IReadOnlyList<SplitTask>? Ordered(IReadOnlyList<SplitTask> tasks)
    {
        var ordered = new List<SplitTask>();
        var left = tasks.ToList();
        while (left.Count > 0)
        {
            if (left.Find(t => t.DependsOn.All(d => ordered.Exists(o => o.Id.Equals(d, StringComparison.OrdinalIgnoreCase)))) is not { } next)
            {
                return null;
            }

            ordered.Add(next);
            left.Remove(next);
        }

        return ordered;
    }

    /// <summary>All tasks that must be done before this one, also over several steps.</summary>
    public static HashSet<string> Needs(SplitTask task, IReadOnlyList<SplitTask> tasks)
    {
        var needs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var open = new Queue<string>(task.DependsOn);
        while (open.TryDequeue(out var id))
        {
            if (needs.Add(id) && tasks.FirstOrDefault(t => t.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) is { } found)
            {
                found.DependsOn.ToList().ForEach(open.Enqueue);
            }
        }

        return needs;
    }

    /// <summary>True when a file belongs to one of the paths of a task.</summary>
    public static bool Covers(IReadOnlyList<string> paths, string file) => paths.Any(p => Within(file, p));

    /// <summary>The agent of a task. The Lead's own account is used for its provider; another provider uses its default account.</summary>
    public static AgentChoiceDto AgentOf(SplitTask task, StepTeamDto team, AgentChoiceDto lead)
    {
        if (team.Selection == WorkerSelections.Manual)
        {
            return team.Workers[task.Worker!.Value - 1];
        }

        var provider = WorkflowEngine.KindOf(task.Provider) ?? lead.Provider;
        return new AgentChoiceDto(provider, provider == lead.Provider ? lead.ProfileId : null, task.Model, task.Effort);
    }

    /// <param name="FilesChanged">What the agent says. KanbanShift shows and merges only the files it found itself.</param>
    /// <param name="Question">What the worker cannot decide alone.</param>
    public sealed record WorkerOutput(string Status, string Summary, IReadOnlyList<string> FilesChanged, string Notes, string? Question, AgentHandoff Handoff);

    public const string Done = "done";
    public const string NeedsClarification = "needs_clarification";

    public static WorkerOutput? ParseWorker(JsonNode? n)
    {
        if (n is not JsonObject o || StepContracts.Str(o["status"]) is not (Done or NeedsClarification or "failed") || StepContracts.Str(o["summary"]) is not { } summary
            || StepContracts.Strings(o["filesChanged"]) is not { } filesChanged || StepContracts.Str(o["notes"]) is not { } notes)
        {
            return null;
        }

        var question = Text(o["question"]);
        return StepContracts.Str(o["status"]) == NeedsClarification && question is null
            ? null
            : new WorkerOutput(StepContracts.Str(o["status"])!, summary, filesChanged, notes, question, AgentHandoff.Parse(o) ?? AgentHandoff.Empty);
    }

    /// <param name="Assumption">The ticket does not say it, so the Lead chose what fits best.</param>
    public sealed record Clarification(string Topic, string Answer, bool Assumption);

    public static Clarification? ParseClarification(JsonNode? n) =>
        n is JsonObject o && Text(o["topic"]) is { } topic && Text(o["answer"]) is { } answer && o["assumption"] is JsonValue v && v.TryGetValue<bool>(out var assumption)
            ? new Clarification(topic, answer, assumption)
            : null;

    private static string? AgentProblem(SplitTask task, StepTeamDto team, IReadOnlyList<AgentChoices.Offer>? offers)
    {
        if (team.Selection == WorkerSelections.Manual)
        {
            return task.Worker is >= 1 && task.Worker <= team.Workers.Count ? null : $"{task.Id} needs a worker from 1 to {team.Workers.Count}.";
        }

        if (offers is null)
        {
            return null;
        }

        if (WorkflowEngine.KindOf(task.Provider) is not { } kind || offers.FirstOrDefault(o => o.Provider == kind) is not { } offer)
        {
            return $"{task.Id} needs a provider of the list, not {task.Provider ?? "none"}.";
        }

        if (offer.Models.Count == 0)
        {
            return null;
        }

        var model = task.Model is null
            ? offer.Models.FirstOrDefault(m => m.IsDefault)
            : offer.Models.FirstOrDefault(m => m.Id.Equals(task.Model, StringComparison.OrdinalIgnoreCase)
                || string.Equals(m.ResolvedId, task.Model, StringComparison.OrdinalIgnoreCase));
        if (task.Model is not null && model is null)
        {
            return $"{task.Id}: {offer.Name} does not offer the model {task.Model}.";
        }

        return task.Effort is not null && model?.Efforts is { Count: > 0 } efforts && !efforts.Contains(task.Effort, StringComparer.OrdinalIgnoreCase)
            ? $"{task.Id}: {model.DisplayName} supports only the efforts {string.Join(", ", efforts)}."
            : null;
    }

    /// <summary>Two tasks that run at the same time must not change the same file.</summary>
    private static IEnumerable<string> Overlaps(IReadOnlyList<SplitTask> tasks)
    {
        for (var i = 0; i < tasks.Count; i++)
        {
            for (var j = i + 1; j < tasks.Count; j++)
            {
                var (a, b) = (tasks[i], tasks[j]);
                if (Needs(a, tasks).Contains(b.Id) || Needs(b, tasks).Contains(a.Id))
                {
                    continue;
                }

                if (a.Paths.FirstOrDefault(p => b.Paths.Any(q => Within(p, q) || Within(q, p))) is { } path)
                {
                    yield return $"{a.Id} and {b.Id} both change {(path.Length == 0 ? "the whole workspace" : path)}. Give it to one of them, or let one depend on the other.";
                }
            }
        }
    }

    private static bool Within(string file, string path) =>
        path.Length == 0 || file.Equals(path.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
        || file.StartsWith(path.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>Slashes as in Git. The whole workspace is an empty path.</summary>
    private static string Path(string path)
    {
        var text = path.Trim().Replace('\\', '/');
        text = text.StartsWith("./", StringComparison.Ordinal) ? text[2..] : text;
        return text is "." or "**" or "*" ? "" : text.EndsWith("/**", StringComparison.Ordinal) ? text[..^2] : text;
    }

    private static List<string> Trimmed(List<string> values) => [.. values.Select(v => v.Trim()).Where(v => v.Length > 0)];

    private static string? Text(JsonNode? n) => StepContracts.Str(n)?.Trim() is { Length: > 0 } text ? text : null;
}
