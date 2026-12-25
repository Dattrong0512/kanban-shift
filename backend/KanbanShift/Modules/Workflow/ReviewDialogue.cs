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

    private const int MaxAnswerLength = 4000;

    private const int MaxOptions = 30;

    private const int MaxLabelLength = 200;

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
        .. followups.Where(f => f.Status == "still_open").Select(f => new ReviewFindingDto(f.Id, f.Severity, f.File, f.Line, f.Title, f.Detail)
        {
            Reviewers = f.Reviewers,
        }),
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
            list.Add(new FindingFollowupDto(f.Id, Str(r["status"])!, Cap(note), f.Severity, f.Title, f.Detail, f.File, f.Line)
            {
                Reviewers = f.Reviewers,
            });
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

    /// <summary>
    /// How a <c>question</c> finding is asked: its prompt, choices and limits. Missing or malformed choices fall back to free text, so a
    /// badly described question never costs the whole review. The finding id is filled in by <see cref="Questions"/>.
    /// </summary>
    public static ReviewQuestionDto ParseQuestion(JsonNode? node, string title, string detail)
    {
        var question = new ReviewQuestionDto("", "question", title + (detail.Length > 0 ? " — " + detail : ""));
        if (node is not JsonObject o)
        {
            return question;
        }

        var rationale = Text(o["rationale"]);
        question = Text(o["prompt"]) is { } prompt
            ? question with { Text = prompt, Rationale = rationale ?? (detail.Length > 0 ? detail : null) }
            : question with { Rationale = rationale };

        var format = Str(o["format"]);
        var allowOther = Bool(o["allowOther"]);
        var options = ParseOptions(o["options"]);
        switch (format)
        {
            case QuestionFormats.YesNo when options.Count < 2:
                options = [new QuestionOptionDto("yes", "Yes"), new QuestionOptionDto("no", "No")];
                break;
            case QuestionFormats.YesNo when options.Count > 2:
                format = QuestionFormats.SingleChoice;
                break;
            case QuestionFormats.YesNo:
                break;
            case QuestionFormats.SingleChoice or QuestionFormats.Multiple or QuestionFormats.Select
                when options.Count > 0 && options.Count + (allowOther ? 1 : 0) > 1:
                break;
            default:
                return question;
        }

        if (format != QuestionFormats.Multiple)
        {
            // One answer: "exclusive" says nothing, and two recommendations contradict each other.
            var recommend = options.Count(x => x.Recommended) == 1;
            options = [.. options.Select(x => x with { Exclusive = false, Recommended = x.Recommended && recommend })];
            return question with { Format = format, Options = options, AllowOther = allowOther };
        }

        // Limits nobody can meet are dropped.
        var capacity = options.Count(x => !x.Exclusive) + (allowOther ? 1 : 0);
        var min = Int(o["minChoices"]) is { } low && low >= 1 && low <= capacity ? low : 1;
        var max = Int(o["maxChoices"]) is { } high && high >= min && high <= capacity ? high : (int?)null;
        return question with { Format = format, Options = options, AllowOther = allowOther, MinChoices = min, MaxChoices = max };
    }

    /// <summary>The options, or none when any of them is unusable: a partial list would hide a choice from the user.</summary>
    private static List<QuestionOptionDto> ParseOptions(JsonNode? node)
    {
        if (node is not JsonArray { Count: <= MaxOptions } a)
        {
            return [];
        }

        var options = new List<QuestionOptionDto>();
        foreach (var x in a)
        {
            // A label becomes part of the user's answer, which agents follow: keep it on one line.
            if (x is not JsonObject r || Text(r["id"]) is not { Length: <= MaxLabelLength } id || Text(r["label"]) is not { } label
                || options.Any(p => p.Id == id))
            {
                return [];
            }

            label = string.Join(' ', label.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (label.Length > MaxLabelLength)
            {
                return [];
            }

            options.Add(new QuestionOptionDto(id, label, Text(r["detail"]), Bool(r["recommended"]), Bool(r["exclusive"])));
        }

        return options;
    }

    /// <summary>
    /// What only the user can decide: reviewer questions, and blocker/major findings the producer will not fix but the reviewer keeps open.
    /// <paramref name="asked"/> holds the parsed question of each finding, in the same order as <paramref name="findings"/>.
    /// </summary>
    public static List<ReviewQuestionDto> Questions(IReadOnlyList<ReviewFindingDto> findings, IReadOnlyList<FindingThreadDto> recheck,
        IReadOnlyList<FindingFollowupDto> followups, IReadOnlyList<ReviewQuestionDto?>? asked = null)
    {
        var questions = new List<ReviewQuestionDto>();
        for (var i = 0; i < findings.Count; i++)
        {
            var f = findings[i];
            if (f.Severity == "question")
            {
                questions.Add((asked?[i] ?? ParseQuestion(null, f.Title, f.Detail)) with { Id = f.Id });
            }
        }

        foreach (var followup in followups.Where(f => f.Status == "still_open" && Gating(f.Severity)))
        {
            var response = recheck.FirstOrDefault(t => t.Finding.Id == followup.Id)?.Response;
            if (response is { Status: "wont_fix" })
            {
                questions.Add(new ReviewQuestionDto(followup.Id, "disagreement",
                    $"{followup.Title}. The implementer will not fix it: {response.Note} The reviewer keeps it open: {followup.Note} "
                    + "Decide: fix it, or accept it as it is.")
                {
                    Format = QuestionFormats.SingleChoice,
                    Options =
                    [
                        new QuestionOptionDto("fix", "Fix it", "The implementer changes it."),
                        new QuestionOptionDto("accept", "Accept it as it is", "Nothing changes and the finding is closed."),
                    ],
                    AllowOther = true,
                });
            }
        }

        return questions;
    }

    /// <summary>
    /// Every question needs an answer that fits its format; unknown questions and options are refused. Returns the answers in question
    /// order, each holding the full readable answer (picked labels, then the user's own text) that the planner and the next review receive.
    /// </summary>
    public static List<ReviewAnswerDto> ValidateAnswers(IReadOnlyList<ReviewQuestionDto> questions, IReadOnlyList<ReviewAnswerDto>? answers)
    {
        var given = (answers ?? []).Where(a => a is not null).ToList();
        if (given.Any(a => !questions.Any(q => q.Id == a.FindingId)))
        {
            throw new WorkflowException("invalid_answer", "An answer refers to a question that is not open.");
        }

        return [.. questions.Select(q => ReadAnswer(q, given.LastOrDefault(a => a.FindingId == q.Id)))];
    }

    private static ReviewAnswerDto ReadAnswer(ReviewQuestionDto q, ReviewAnswerDto? given)
    {
        var text = (given?.Answer ?? "").Trim();
        var ids = given?.OptionIds ?? [];
        if (ids.Any(id => !q.Options.Any(o => o.Id == id)))
        {
            throw Invalid($"The answer to {q.Id} picks an option that does not exist.");
        }

        // Clients from before choices existed send only text: it stays a plain answer.
        var plain = q.Format == QuestionFormats.Text || given?.OptionIds is null;
        if (text.Length > MaxAnswerLength || (plain && text.Length == 0))
        {
            throw Invalid($"Answer {q.Id} (up to {MaxAnswerLength} characters).");
        }

        if (plain)
        {
            return new ReviewAnswerDto(q.Id, text);
        }

        if (text.Length > 0 && !q.AllowOther)
        {
            throw Invalid($"{q.Id} takes one of its options, not your own text.");
        }

        var picked = q.Options.Where(o => ids.Contains(o.Id)).ToList();
        var count = picked.Count + (text.Length > 0 ? 1 : 0);
        if (count == 0)
        {
            throw Invalid(q.AllowOther ? $"Answer {q.Id}: pick an option or write your own answer." : $"Answer {q.Id}: pick an option.");
        }

        if (q.Format != QuestionFormats.Multiple)
        {
            if (picked.Count > 1)
            {
                throw Invalid($"Pick only one option for {q.Id}.");
            }
        }
        else if (picked.FirstOrDefault(o => o.Exclusive) is { } exclusive)
        {
            if (count > 1)
            {
                throw Invalid($"\"{exclusive.Label}\" cannot be combined with another choice for {q.Id}.");
            }
        }
        else if (count < q.MinChoices)
        {
            throw Invalid($"Pick at least {q.MinChoices} options for {q.Id}.");
        }
        else if (count > q.MaxChoices)
        {
            throw Invalid($"Pick at most {q.MaxChoices} options for {q.Id}.");
        }

        var parts = picked.Select(o => o.Label).ToList();
        if (text.Length > 0)
        {
            parts.Add(text);
        }

        return new ReviewAnswerDto(q.Id, string.Join("; ", parts), picked.Count > 0 ? [.. picked.Select(o => o.Id)] : null);
    }

    private static WorkflowException Invalid(string message) => new("invalid_answer", message);

    private static string Cap(string text)
    {
        var t = text.Trim();
        return t.Length <= MaxNoteLength ? t : t[..MaxNoteLength];
    }

    /// <summary>Trimmed and capped text, or null when missing or blank.</summary>
    private static string? Text(JsonNode? n) => Str(n) is { } s && !string.IsNullOrWhiteSpace(s) ? Cap(s) : null;

    private static bool Bool(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    private static int? Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
