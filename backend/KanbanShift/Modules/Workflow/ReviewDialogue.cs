using System.Globalization;
using System.Text.Json.Nodes;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow;

/// <summary>
/// D11 review dialogue, pure functions. Agents never talk to each other: KanbanShift gives every finding a stable id (F-n), the
/// producer (Plan / Implement) answers each blocker/major one (fixed | wont_fix), the next review re-checks each of them
/// (resolved | still_open | accepted), and the gate is code. Reviewer questions and agent disagreements go to the user.
/// </summary>
internal static class ReviewDialogue
{
    public const int MaxNoteLength = 2000;

    public static bool Gating(string severity) => severity is "blocker" or "major";

    /// <summary>Reviewer ids are only local labels: replace them with ticket-wide F-n ids, starting after <paramref name="lastNumber"/>.</summary>
    public static List<ReviewFindingDto> Renumber(IReadOnlyList<ReviewFindingDto> findings, int lastNumber) =>
        [.. findings.Select((f, i) => f with { Id = "F-" + (lastNumber + i + 1).ToString(CultureInfo.InvariantCulture) })];

    /// <summary>Highest F-n number among the given ids (0 when none).</summary>
    public static int LastNumber(IEnumerable<string> ids) =>
        ids.Select(id => id.StartsWith("F-", StringComparison.Ordinal) && int.TryParse(id.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                ? n
                : 0)
            .DefaultIfEmpty(0)
            .Max();

    /// <summary>What a review leaves open: its new findings (questions excluded, the user answers those) and the re-checks still open.</summary>
    public static List<ReviewFindingDto> OpenSet(IReadOnlyList<ReviewFindingDto> findings, IReadOnlyList<FindingFollowupDto> followups) =>
    [
        .. followups.Where(f => f.Status == "still_open").Select(f => new ReviewFindingDto(f.Id, f.Severity, f.File, f.Line, f.Title, f.Detail)),
        .. findings.Where(f => f.Severity != "question"),
    ];

    // ------------------------------------------------------------------ producer side (Plan / Implement)

    /// <summary>
    /// <c>findingResponses</c> of a Plan / Implement answer. Missing = none given (older agents, nothing to answer); a malformed entry
    /// makes the whole answer invalid (null).
    /// </summary>
    public static List<FindingResponseDto>? ParseResponses(JsonNode? output)
    {
        if (output is not JsonObject o || o["findingResponses"] is null)
        {
            return [];
        }

        if (o["findingResponses"] is not JsonArray a)
        {
            return null;
        }

        var list = new List<FindingResponseDto>();
        foreach (var x in a)
        {
            if (x is not JsonObject r || Str(r["id"]) is not { } id || Str(r["status"]) is not ("fixed" or "wont_fix") || Str(r["note"]) is not { } note)
            {
                return null;
            }

            list.Add(new FindingResponseDto(id.Trim(), Str(r["status"])!, Cap(note)));
        }

        return list;
    }

    /// <summary>Blocker/major ids the producer had to answer but did not.</summary>
    public static List<string> MissingResponses(IReadOnlyList<FindingThreadDto> open, IReadOnlyList<FindingResponseDto> responses) =>
    [
        .. open.Select(t => t.Finding)
            .Where(f => Gating(f.Severity) && !responses.Any(r => string.Equals(r.Id, f.Id, StringComparison.OrdinalIgnoreCase)))
            .Select(f => f.Id),
    ];

    /// <summary>Later responses win (a Testing loop can run Implement twice after one review).</summary>
    public static List<FindingResponseDto> Merge(IEnumerable<IReadOnlyList<FindingResponseDto>> oldestFirst)
    {
        var byId = new Dictionary<string, FindingResponseDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in oldestFirst)
        {
            foreach (var r in batch)
            {
                byId[r.Id] = r;
            }
        }

        return [.. byId.Values];
    }

    // ------------------------------------------------------------------ reviewer side

    /// <summary>
    /// <c>previousFindings</c> of a review answer, kept only for ids that were open and filled in with the finding itself.
    /// Missing = none given; a malformed entry makes the review invalid (null).
    /// </summary>
    public static List<FindingFollowupDto>? ParseFollowups(JsonNode? output, IReadOnlyList<FindingThreadDto> recheck)
    {
        if (output is not JsonObject o || o["previousFindings"] is null)
        {
            return [];
        }

        if (o["previousFindings"] is not JsonArray a)
        {
            return null;
        }

        var list = new List<FindingFollowupDto>();
        foreach (var x in a)
        {
            if (x is not JsonObject r || Str(r["id"]) is not { } id || Str(r["status"]) is not ("resolved" or "still_open" or "accepted")
                || Str(r["note"]) is not { } note)
            {
                return null;
            }

            var thread = recheck.FirstOrDefault(t => string.Equals(t.Finding.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
            if (thread is null || list.Any(f => f.Id == thread.Finding.Id))
            {
                continue;
            }

            var f = thread.Finding;
            list.Add(new FindingFollowupDto(f.Id, Str(r["status"])!, Cap(note), f.Severity, f.Title, f.Detail, f.File, f.Line));
        }

        return list;
    }

    /// <summary>Gate problems from the re-check: every blocker/major must be re-checked and must not be still open.</summary>
    public static List<string> RecheckProblems(IReadOnlyList<FindingThreadDto> recheck, IReadOnlyList<FindingFollowupDto> followups)
    {
        var problems = new List<string>();
        foreach (var f in recheck.Select(t => t.Finding).Where(f => Gating(f.Severity)))
        {
            var followup = followups.FirstOrDefault(x => x.Id == f.Id);
            if (followup is null)
            {
                problems.Add($"{f.Id} was not re-checked.");
            }
            else if (followup.Status == "still_open")
            {
                problems.Add($"{f.Id} [{f.Severity}] is still open: {f.Title}");
            }
        }

        return problems;
    }

    /// <summary>What only the user can decide: reviewer questions, and blocker/major findings the producer will not fix but the reviewer keeps open.</summary>
    public static List<ReviewQuestionDto> Questions(IReadOnlyList<ReviewFindingDto> findings, IReadOnlyList<FindingThreadDto> recheck,
        IReadOnlyList<FindingFollowupDto> followups)
    {
        var questions = findings.Where(f => f.Severity == "question")
            .Select(f => new ReviewQuestionDto(f.Id, "question", f.Title + (f.Detail.Length > 0 ? " — " + f.Detail : "")))
            .ToList();
        foreach (var followup in followups.Where(f => f.Status == "still_open" && Gating(f.Severity)))
        {
            var response = recheck.FirstOrDefault(t => t.Finding.Id == followup.Id)?.Response;
            if (response is { Status: "wont_fix" })
            {
                questions.Add(new ReviewQuestionDto(followup.Id, "disagreement",
                    $"{followup.Title}. The implementer will not fix it: {response.Note} The reviewer keeps it open: {followup.Note} "
                    + "Decide: fix it, or accept it as it is."));
            }
        }

        return questions;
    }

    /// <summary>Every question needs a non-empty answer; unknown ids are refused. Returns the answers in question order.</summary>
    public static List<ReviewAnswerDto> ValidateAnswers(IReadOnlyList<ReviewQuestionDto> questions, IReadOnlyList<ReviewAnswerDto>? answers)
    {
        var given = (answers ?? []).Where(a => a is not null).ToList();
        if (given.Any(a => !questions.Any(q => q.Id == a.FindingId)))
        {
            throw new WorkflowException("invalid_answer", "An answer refers to a question that is not open.");
        }

        var result = new List<ReviewAnswerDto>();
        foreach (var q in questions)
        {
            var text = (given.LastOrDefault(a => a.FindingId == q.Id)?.Answer ?? "").Trim();
            if (text.Length == 0 || text.Length > 4000)
            {
                throw new WorkflowException("invalid_answer", $"Answer {q.Id} (up to 4000 characters).");
            }

            result.Add(new ReviewAnswerDto(q.Id, text));
        }

        return result;
    }

    private static string Cap(string text)
    {
        var t = text.Trim();
        return t.Length <= MaxNoteLength ? t : t[..MaxNoteLength];
    }

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
