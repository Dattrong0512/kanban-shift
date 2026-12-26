using KanbanShift.Modules.Git;

namespace KanbanShift.Tests;

public sealed class MergeRequirementsTests
{
    private const string Head = "1111111111111111111111111111111111111111";
    private const string OldHead = "2222222222222222222222222222222222222222";

    private static readonly MergeFacts Ready = new()
    {
        Head = Head,
        Url = "https://github.com/owner/repo/pull/7",
        Methods = ["merge", "squash"],
        Open = true,
        MayMerge = true,
        ProviderAllowsMerge = true,
        ProviderReportsMergeable = true,
        RequiredChecks = [new RequiredMergeCheck("build")],
        Checks = [new MergeCheck("build", Head, true)],
        ApprovalsMet = true,
        NoChangesRequested = true,
        NoConflicts = true,
        IsDraft = false,
        ThreadsRequired = true,
        ThreadsResolved = true,
        UpToDateRequired = true,
        UpToDate = true,
        UsesMergeQueue = false,
    };

    [Fact]
    public void LocalCommitsWarnWithoutBlockingTheMerge()
    {
        var state = MergeRequirements.Evaluate(Ready, 2);

        Assert.True(state.CanMerge);
        Assert.Equal(Head, state.Head);
        Assert.Equal(Ready.Url, state.Url);
        Assert.Contains(state.Requirements, requirement => requirement is { Key: "local", State: "warning" });
        Assert.All(state.Requirements.Where(requirement => requirement.Key != "local"), requirement => Assert.Equal("met", requirement.State));
    }

    [Theory]
    [InlineData("head", "unknown")]
    [InlineData("checks", "unmet")]
    [InlineData("approvals", "unmet")]
    [InlineData("changesRequested", "unmet")]
    [InlineData("conflicts", "unmet")]
    [InlineData("draft", "unmet")]
    [InlineData("threads", "unmet")]
    [InlineData("upToDate", "unmet")]
    [InlineData("mergeQueue", "unmet")]
    public void OneBlockingRequirementPreventsMerging(string key, string expectedState)
    {
        var facts = key switch
        {
            "head" => Ready with { Head = null, RequiredChecks = [], Checks = [] },
            "checks" => Ready with { Checks = [new MergeCheck("build", Head, false)] },
            "approvals" => Ready with { ApprovalsMet = false },
            "changesRequested" => Ready with { NoChangesRequested = false },
            "conflicts" => Ready with { NoConflicts = false },
            "draft" => Ready with { IsDraft = true },
            "threads" => Ready with { ThreadsResolved = false },
            "upToDate" => Ready with { UpToDate = false },
            "mergeQueue" => Ready with { UsesMergeQueue = true },
            _ => throw new ArgumentOutOfRangeException(nameof(key)),
        };

        var state = MergeRequirements.Evaluate(facts, 0);

        Assert.False(state.CanMerge);
        Assert.Equal(expectedState, Assert.Single(state.Requirements, requirement => requirement.Key == key).State);
        Assert.DoesNotContain(state.Requirements, requirement => requirement.Key == "local");
    }

    [Theory]
    [InlineData("checks")]
    [InlineData("approvals")]
    [InlineData("changesRequested")]
    [InlineData("conflicts")]
    [InlineData("draft")]
    [InlineData("threads")]
    [InlineData("upToDate")]
    [InlineData("mergeQueue")]
    public void AnUnreadableRequirementBlocksTheMerge(string key)
    {
        var facts = key switch
        {
            "checks" => Ready with { Checks = null },
            "approvals" => Ready with { ApprovalsMet = null },
            "changesRequested" => Ready with { NoChangesRequested = null },
            "conflicts" => Ready with { NoConflicts = null },
            "draft" => Ready with { IsDraft = null },
            "threads" => Ready with { ThreadsRequired = null },
            "upToDate" => Ready with { UpToDateRequired = null },
            "mergeQueue" => Ready with { UsesMergeQueue = null },
            _ => throw new ArgumentOutOfRangeException(nameof(key)),
        };

        var state = MergeRequirements.Evaluate(facts, 0);

        Assert.False(state.CanMerge);
        var blocker = Assert.Single(state.Requirements, requirement => requirement.State != "met");
        Assert.Equal(key, blocker.Key);
        Assert.Equal("unknown", blocker.State);
        Assert.False(string.IsNullOrWhiteSpace(blocker.Text));
    }

    [Fact]
    public void ACheckOnAnOlderHeadDoesNotSatisfyTheRequiredCheck()
    {
        var facts = Ready with { Checks = [new MergeCheck("build", OldHead, true)] };

        var state = MergeRequirements.Evaluate(facts, 0);

        Assert.False(state.CanMerge);
        Assert.Contains(state.Requirements, requirement => requirement is { Key: "checks", State: "unmet" });
    }

    [Fact]
    public void ARequiredCheckThatHasNotReportedIsUnmet()
    {
        var facts = Ready with { Checks = [] };

        var state = MergeRequirements.Evaluate(facts, 0);

        Assert.False(state.CanMerge);
        Assert.Contains(state.Requirements, requirement => requirement is { Key: "checks", State: "unmet" });
    }

    [Fact]
    public void ACheckFromADifferentAppDoesNotSatisfyAnAppSpecificRequirement()
    {
        var facts = Ready with
        {
            RequiredChecks = [new RequiredMergeCheck("build", "12")],
            Checks = [new MergeCheck("build", Head, true, "34")],
        };

        var state = MergeRequirements.Evaluate(facts, 0);

        Assert.False(state.CanMerge);
        Assert.Contains(state.Requirements, requirement => requirement is { Key: "checks", State: "unmet" });
    }

    [Fact]
    public void AReportedOptionalCheckDoesNotBlockKnownRequiredChecks()
    {
        var facts = Ready with
        {
            Checks = [new MergeCheck("build", Head, true), new MergeCheck("optional", Head, false, IsRequired: false)],
        };

        var state = MergeRequirements.Evaluate(facts, 0);

        Assert.True(state.CanMerge);
    }

    [Theory]
    [InlineData(true, true, "met")]
    [InlineData(true, false, "unknown")]
    [InlineData(false, true, "unknown")]
    [InlineData(false, false, "unknown")]
    public void UnreadableCheckConfigurationRequiresBothPassingChecksAndProviderReadiness(
        bool checksPassed,
        bool providerReportsMergeable,
        string expected)
    {
        var facts = Ready with
        {
            RequiredChecks = null,
            Checks = [new MergeCheck("build", Head, checksPassed), new MergeCheck("build", OldHead, false)],
            ProviderReportsMergeable = providerReportsMergeable,
        };

        var state = MergeRequirements.Evaluate(facts, 0);

        Assert.Equal(expected, Assert.Single(state.Requirements, requirement => requirement.Key == "checks").State);
        Assert.Equal(expected == "met", state.CanMerge);
    }

    [Fact]
    public void ThreadsAndUpdatesAreOptionalWhenTheRepositoryDoesNotRequireThem()
    {
        var facts = Ready with
        {
            ThreadsRequired = false,
            ThreadsResolved = false,
            UpToDateRequired = false,
            UpToDate = false,
        };

        Assert.True(MergeRequirements.Evaluate(facts, 0).CanMerge);
    }

    [Fact]
    public void AnUnexplainedProviderBlockStillPreventsMerging()
    {
        var state = MergeRequirements.Evaluate(Ready with { ProviderAllowsMerge = false }, 0);

        Assert.False(state.CanMerge);
        Assert.Contains(state.Requirements, requirement => requirement is { Key: "head", State: "unmet" });
    }
}
