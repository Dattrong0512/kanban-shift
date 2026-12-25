using System.Text.Json.Nodes;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Workflow;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Tests;

/// <summary>D38: what the agents of a team are told, and how their answers are read.</summary>
public sealed class TeamContractsTests
{
    private static BriefInput Input() => new("PROJ-1", "Sign in", "As a user I want to sign in.", 1, 1, [], true, null, null);

    [Fact]
    public void Team_schemas_are_strict() =>
        Assert.All([StepContracts.SplitSchema, StepContracts.WorkerSchema], StrictSchema.Check);

    [Fact]
    public void A_split_is_read_only_when_it_is_complete()
    {
        var split = StepContracts.ParseSplit(JsonNode.Parse(
            """
            {"summary":"Two parts","tasks":[
              {"worker":2,"title":" API ","instructions":" Add it. ","criterionIds":[" AC-1 "],"paths":[" src/api/ ","src/a.cs"]},
              {"worker":1,"title":"Web","instructions":"Show it.","criterionIds":[],"paths":[]}]}
            """))!;
        Assert.Equal("Two parts", split.Summary);
        Assert.Equal((2, "API", "Add it."), (split.Tasks[0].Worker, split.Tasks[0].Title, split.Tasks[0].Instructions));
        Assert.Equal(["AC-1"], split.Tasks[0].CriterionIds);
        Assert.Equal(["src/api/", "src/a.cs"], split.Tasks[0].Paths);
        Assert.Empty(StepContracts.ParseSplit(JsonNode.Parse("""{"summary":"Too small","tasks":[]}"""))!.Tasks);

        foreach (var invalid in new[]
                 {
                     "null", "[]", """{"summary":"No list"}""", """{"tasks":[]}""", """{"summary":"x","tasks":[1]}""",
                     """{"summary":"x","tasks":[{"worker":"1","title":"t","instructions":"i","criterionIds":[],"paths":[]}]}""",
                     """{"summary":"x","tasks":[{"worker":1,"title":"t","instructions":"i","criterionIds":[1],"paths":[]}]}""",
                     """{"summary":"x","tasks":[{"worker":1,"title":"t","instructions":"i","criterionIds":[]}]}""",
                 })
        {
            Assert.Null(StepContracts.ParseSplit(JsonNode.Parse(invalid)));
        }
    }

    [Fact]
    public void A_worker_answers_with_its_summary_files_and_notes()
    {
        var output = StepContracts.ParseWorker(JsonNode.Parse("""{"summary":"Done","filesChanged":["a.cs"],"notes":""}"""))!;
        Assert.Equal(("Done", "a.cs", ""), (output.Summary, output.FilesChanged[0], output.Notes));
        Assert.Null(StepContracts.ParseWorker(JsonNode.Parse("""{"summary":"Done","filesChanged":["a.cs"]}""")));
        Assert.Null(StepContracts.ParseWorker(null));
    }

    [Fact]
    public void Only_agents_of_a_team_get_a_role_a_focus_or_the_work_of_others()
    {
        var implement = StepContracts.Spec(Column.Implement);
        var alone = StepContracts.BriefSections(implement, Input());
        Assert.StartsWith("Current step: Implement. Goal: ", StepContracts.Join(alone)[StepContracts.Join(alone).IndexOf("Current step:", StringComparison.Ordinal)..],
            StringComparison.Ordinal);
        Assert.DoesNotContain(alone, s => s.Key is BriefKeys.Team or BriefKeys.ReviewFocus);

        // The last turn of the Lead only adds a section, so a later rework can continue its session (the rules did not change).
        var finish = StepContracts.BriefSections(implement, Input() with { Team = "Worker 1 did the API." });
        Assert.Equal(alone.Select(s => (s.Key, s.Text)), finish.Where(s => s.Key != BriefKeys.Team).Select(s => (s.Key, s.Text)));
        Assert.Contains("Worker 1 did the API.", finish.Single(s => s.Key == BriefKeys.Team).Text, StringComparison.Ordinal);
        Assert.NotNull(StepContracts.Delta(implement, finish, alone));

        var worker = StepContracts.Join(StepContracts.BriefSections(implement with { Role = "worker 2", Goal = "Do your task." }, Input()));
        Assert.Contains("Current step: Implement (worker 2). Goal: Do your task.", worker, StringComparison.Ordinal);
        Assert.DoesNotContain("Current step: Implement.", worker, StringComparison.Ordinal);

        var review = StepContracts.Join(StepContracts.BriefSections(StepContracts.Spec(Column.CodeReview), Input() with { ReviewFocus = "Security" }));
        Assert.Contains("Look mainly at Security, but still report every blocker you see and judge every acceptance criterion.", review, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"refs\kanbanshift\runs\x\snapshot", true)]
    [InlineData("refs/kanbanshift", true)]
    [InlineData(@"logs\refs\kanbanshift\runs\x\worker-1", true)]
    [InlineData(@"worktrees\3k9f2a-w1\index", true)]
    [InlineData(@"worktrees\3k9f2a-w11", true)]
    [InlineData(@"worktrees\3K9F2A-w1b\HEAD", true)]
    [InlineData(@"refs\heads\kanbanshift", false)]
    [InlineData(@"refs\kanbanshift2\x", false)]
    [InlineData(@"worktrees\PROJ-1\HEAD", false)]
    [InlineData(@"worktrees\feature-w1\HEAD", false)]
    [InlineData("worktrees", false)]
    [InlineData("HEAD", false)]
    public void Only_the_data_of_team_runs_is_internal(string path, bool expected) =>
        Assert.Equal(expected, TeamGitNames.IsInternalPath(path));

    [Fact]
    public void A_worker_folder_is_short_and_recognized()
    {
        Assert.Equal("abcdef-w3", TeamGitNames.WorkerFolder("01J0000000000000000ABCDEF", 3));
        Assert.True(TeamGitNames.IsInternalPath("worktrees/" + TeamGitNames.WorkerFolder("01J0000000000000000ABCDEF", 3) + "/index"));
        Assert.Equal("refs/kanbanshift/runs/R1/", TeamGitNames.RunRefs("R1"));
        Assert.Equal("refs/kanbanshift/runs/R1/merged", TeamGitNames.MergedRef("R1"));
    }
}
