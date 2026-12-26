namespace KanbanShift.Modules.Git;

internal sealed record RequiredMergeCheck(string Name, string? AppId = null);

internal sealed record MergeCheck(
    string Name,
    string? Head,
    bool? Passed,
    string? AppId = null,
    bool? IsRequired = null);

internal sealed record MergeFacts
{
    public string? Head { get; init; }

    public string? Url { get; init; }

    public string[]? Methods { get; init; }

    public bool? Open { get; init; }

    public bool? MayMerge { get; init; }

    public bool? ProviderAllowsMerge { get; init; }

    public bool ProviderReportsMergeable { get; init; }

    public RequiredMergeCheck[]? RequiredChecks { get; init; }

    public MergeCheck[]? Checks { get; init; }

    public bool? ApprovalsMet { get; init; }

    public bool? NoChangesRequested { get; init; }

    public bool? NoConflicts { get; init; }

    public bool? IsDraft { get; init; }

    public bool? ThreadsRequired { get; init; }

    public bool? ThreadsResolved { get; init; }

    public bool? UpToDateRequired { get; init; }

    public bool? UpToDate { get; init; }

    public bool? UsesMergeQueue { get; init; }
}

internal static class MergeRequirements
{
    internal static PullRequestMergeState Evaluate(MergeFacts facts, int unpushedCommits)
    {
        var head = HeadRequirement(facts);

        List<MergeRequirement> requirements =
        [
            head,
            Requirement("checks", ChecksMet(facts), "Required checks passed on the current head.", "Required checks have not passed on the current head.", "Required checks on the current head could not be verified."),
            Requirement("approvals", facts.ApprovalsMet, "Required approvals are present.", "The current head needs more approvals.", "Required approvals on the current head could not be verified."),
            Requirement("changesRequested", facts.NoChangesRequested, "No review requests changes.", "A reviewer has requested changes.", "Reviews requesting changes could not be verified."),
            Requirement("conflicts", facts.NoConflicts, "There are no merge conflicts.", "Resolve the merge conflicts.", "Merge conflicts could not be checked."),
            Requirement("draft", !facts.IsDraft, "The pull request is ready for review.", "Mark the pull request ready for review.", "The draft status could not be read."),
            Requirement("threads", WhenRequired(facts.ThreadsRequired, facts.ThreadsResolved), "The thread requirement is satisfied.", "Resolve the open review threads.", "The review thread requirement could not be verified."),
            Requirement("upToDate", WhenRequired(facts.UpToDateRequired, facts.UpToDate), "The branch update requirement is satisfied.", "Update the branch from the target branch.", "The branch update requirement could not be verified."),
            Requirement("mergeQueue", !facts.UsesMergeQueue, "The target branch has no merge queue.", "This branch uses a merge queue. Merge it on GitHub.", "The target branch merge queue setting could not be read."),
        ];

        if (requirements.All(requirement => requirement.State == "met") && facts.ProviderAllowsMerge != true)
        {
            requirements[0] = Requirement(
                "head",
                facts.ProviderAllowsMerge,
                "The provider allows merging.",
                "The provider is blocking this merge. Open the pull request on the web.",
                "The provider's merge readiness could not be verified.");
        }

        if (unpushedCommits > 0)
        {
            var text = unpushedCommits == 1
                ? "There is 1 unpushed local commit."
                : $"There are {unpushedCommits} unpushed local commits.";
            requirements.Add(new MergeRequirement("local", "warning", text));
        }

        return new PullRequestMergeState(
            facts.Head,
            facts.Methods ?? [],
            requirements,
            requirements.All(requirement => requirement.State is "met" or "warning"),
            facts.Url);
    }

    private static MergeRequirement HeadRequirement(MergeFacts facts)
    {
        if (!PullRequestOperationData.IsCommit(facts.Head))
        {
            return new MergeRequirement("head", "unknown", "The current head commit could not be read.");
        }

        if (facts.Open != true)
        {
            return Requirement("head", facts.Open, "", "The pull request is closed.", "The pull request state could not be read.");
        }

        if (facts.MayMerge != true)
        {
            return Requirement("head", facts.MayMerge, "", "You do not have permission to merge this pull request.", "Merge permission could not be verified.");
        }

        return Requirement(
            "head",
            facts.Methods is null ? null : facts.Methods.Length > 0,
            "The current head commit is available.",
            "The repository has no available merge method.",
            "The repository's merge methods could not be read.");
    }

    private static bool? ChecksMet(MergeFacts facts)
    {
        if (facts.Checks is null || !PullRequestOperationData.IsCommit(facts.Head))
        {
            return null;
        }

        var current = facts.Checks
            .Where(check => PullRequestOperationData.SameHead(check.Head, facts.Head))
            .ToArray();

        if (facts.RequiredChecks is null)
        {
            return facts.ProviderReportsMergeable && current.All(check => check.Passed == true) ? true : null;
        }

        var unknown = false;
        foreach (var required in facts.RequiredChecks)
        {
            var reported = current.Where(check =>
                check.IsRequired != false
                && check.Name == required.Name
                && (required.AppId is null || required.AppId == check.AppId)).ToArray();

            if (reported.Length == 0 || reported.Any(check => check.Passed == false))
            {
                return false;
            }

            unknown |= reported.Any(check => check.Passed is null);
        }

        return unknown ? null : true;
    }

    private static bool? WhenRequired(bool? required, bool? satisfied) => required switch
    {
        true => satisfied,
        false => true,
        _ => null,
    };

    private static MergeRequirement Requirement(string key, bool? value, string met, string unmet, string unknown) =>
        value switch
        {
            true => new MergeRequirement(key, "met", met),
            false => new MergeRequirement(key, "unmet", unmet),
            _ => new MergeRequirement(key, "unknown", unknown),
        };
}
