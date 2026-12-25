using System.Text.Json.Nodes;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow.Team;

/// <summary>
/// D38: several reviews become one. The Lead reviewer writes the final review; this makes sure that no blocker of a reviewer is lost on the way.
/// Names of reviewers come from the host and never from an answer.
/// </summary>
internal static class TeamReviewMerge
{
    /// <summary>A finding of one reviewer. The id is unique in the run, such as R2-3.</summary>
    public sealed record Finding(string Id, string Reviewer, ReviewFindingDto Item);

    /// <summary>What the Lead reviewer decided about a finding.</summary>
    public sealed record Reply(string Id, string Status, string? FindingId, string Note);

    private const string Rejected = "rejected";

    /// <summary>The answer of the Lead reviewer: a normal review with a decision about every finding of the others.</summary>
    public static string Schema(string reviewSchema)
    {
        var schema = JsonNode.Parse(reviewSchema)!;
        schema["properties"]!["reviewerFindings"] = JsonNode.Parse("""
            {"type":"array","items":{"type":"object","additionalProperties":false,"required":["id","status","findingId","note"],
             "properties":{"id":{"type":"string"},"status":{"type":"string","enum":["confirmed","duplicate","rejected"]},
               "findingId":{"type":["string","null"]},"note":{"type":"string"}}}}
            """);
        schema["required"]!.AsArray().Add("reviewerFindings");
        return schema.ToJsonString();
    }

    public static IReadOnlyList<Finding> Number(int reviewer, string label, IReadOnlyList<ReviewFindingDto> findings) =>
        [.. findings.Select((f, i) => new Finding($"R{reviewer}-{i + 1}", label, f))];

    public static List<Reply>? ParseReplies(JsonNode? output)
    {
        if (output is not JsonObject o || o["reviewerFindings"] is not JsonArray items)
        {
            return null;
        }

        var replies = new List<Reply>();
        foreach (var x in items)
        {
            if (x is not JsonObject r || StepContracts.Str(r["id"]) is not { } id || StepContracts.Str(r["note"]) is not { } note
                || StepContracts.Str(r["status"]) is not ("confirmed" or "duplicate" or Rejected))
            {
                return null;
            }

            replies.Add(new Reply(id.Trim(), StepContracts.Str(r["status"])!, StepContracts.Str(r["findingId"])?.Trim(), note.Trim()));
        }

        return replies;
    }

    /// <summary>
    /// What is missing in the answer, in words for the Lead reviewer. Only what can block or needs the user must have a decision.
    /// </summary>
    /// <param name="known">The ids that a decision may name: the new findings and the ones from the last review.</param>
    public static List<string> Problems(IReadOnlyList<Finding> findings, IReadOnlyList<Reply> replies, IReadOnlyCollection<string> known)
    {
        var problems = new List<string>();
        foreach (var finding in findings.Where(f => MustAnswer(f.Item)))
        {
            var given = replies.Where(r => r.Id.Equals(finding.Id, StringComparison.OrdinalIgnoreCase)).ToList();
            if (given.Count != 1)
            {
                problems.Add($"{finding.Id} needs one entry in reviewerFindings.");
            }
            else if (given[0].Status == Rejected)
            {
                if (given[0].Note.Length == 0)
                {
                    problems.Add($"{finding.Id} was rejected without a reason.");
                }
            }
            else if (given[0].FindingId is not { } id || !known.Contains(id, StringComparer.OrdinalIgnoreCase))
            {
                problems.Add($"{finding.Id} needs the id of the finding that covers it.");
            }
        }

        return problems;
    }

    /// <summary>
    /// The final review. A finding keeps the highest severity that a reviewer gave it and the names of those who found it. A blocker that the Lead
    /// reviewer rejects becomes a question: two reviewers disagree, so the user decides.
    /// </summary>
    public static StepContracts.ReviewOutput Apply(StepContracts.ReviewOutput review, IReadOnlyList<Finding> findings, IReadOnlyList<Reply> replies, string lead)
    {
        var questions = (review.Questions ?? [.. review.Findings.Select(_ => (ReviewQuestionDto?)null)]).ToList();
        var merged = new List<ReviewFindingDto>();
        foreach (var item in review.Findings)
        {
            var sources = findings.Where(f => replies.Any(r => r.Id.Equals(f.Id, StringComparison.OrdinalIgnoreCase) && r.Status != Rejected
                && item.Id.Equals(r.FindingId, StringComparison.OrdinalIgnoreCase))).ToList();
            var highest = sources.Select(s => s.Item.Severity).Append(item.Severity).MinBy(Order)!;
            merged.Add(item with
            {
                // A question stays one: its form was written for the user.
                Severity = item.Severity == "question" ? item.Severity : highest,
                Reviewers = sources.Count == 0 ? [lead] : [.. sources.Select(s => s.Reviewer).Distinct(StringComparer.Ordinal)],
            });
        }

        foreach (var finding in findings.Where(f => ReviewDialogue.Gating(f.Item.Severity)))
        {
            if (replies.FirstOrDefault(r => r.Id.Equals(finding.Id, StringComparison.OrdinalIgnoreCase)) is not { Status: Rejected } reply)
            {
                continue;
            }

            var where = finding.Item.File is null ? "" : $" ({finding.Item.File}{(finding.Item.Line is { } line ? ":" + line : "")})";
            merged.Add(new ReviewFindingDto(finding.Id, "question", finding.Item.File, finding.Item.Line, $"Does this need a fix: {finding.Item.Title}?",
                $"{finding.Reviewer} says{where}: {finding.Item.Detail}\n{lead} disagrees: {reply.Note}")
            {
                Reviewers = [finding.Reviewer],
            });
            questions.Add(new ReviewQuestionDto("", "question", $"{finding.Reviewer} and {lead} disagree. Does this need a fix: {finding.Item.Title}?")
            {
                Format = QuestionFormats.YesNo,
                AllowOther = true,
                Options = [new QuestionOptionDto("yes", "Yes, fix it"), new QuestionOptionDto("no", "No, leave it")],
                Rationale = $"{finding.Reviewer}{where}: {finding.Item.Detail}\n{lead}: {reply.Note}",
            });
        }

        return review with
        {
            Findings = merged,
            Questions = questions,
        };
    }

    private static bool MustAnswer(ReviewFindingDto finding) => finding.Severity is "blocker" or "major" or "question";

    private static int Order(string severity) => severity switch
    {
        "blocker" => 0,
        "major" => 1,
        "minor" => 2,
        "nit" => 3,
        _ => 4,
    };
}
