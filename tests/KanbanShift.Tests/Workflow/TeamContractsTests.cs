using System.Text.Json.Nodes;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Workflow;
using KanbanShift.Modules.Workflow.Contracts;
using KanbanShift.Modules.Workflow.Team;

namespace KanbanShift.Tests;

/// <summary>D38: what the agents of a team are told, and how their answers are read.</summary>
public sealed class TeamContractsTests
{
    private static BriefInput Input() => new("PROJ-1", "Sign in", "As a user I want to sign in.", 1, 1, [], true, null, null);

    private static readonly AcItemDto[] Criteria = [new("AC-1", "Sign in"), new("AC-2", "Show an error")];

    private static readonly StepTeamDto Auto = new(TeamModes.MultiAgent, WorkerSelections.Auto, 3, []);

    private static readonly StepTeamDto Manual = new(TeamModes.MultiAgent, WorkerSelections.Manual, 2,
        [new AgentChoiceDto(ProviderKind.ClaudeCode, null, "opus", "high"), new AgentChoiceDto(ProviderKind.Codex, null, null, null)]);

    private static readonly AgentChoices.Offer[] Offers =
    [
        new(ProviderKind.ClaudeCode, "Claude Code",
            [new ModelDto("sonnet", "Sonnet", true, ["low", "medium"]), new ModelDto("opus", "Opus", false, ["high"])]),
        new(ProviderKind.Codex, "Codex", []),
    ];

    private static TeamContracts.SplitTask Part(string id, string path, int? worker = null, string? provider = "claudeCode", string? model = null, string? effort = null,
        params string[] needs) => new(id, "Part " + id, "Do it.", ["AC-1"], [path], needs, worker, worker is null ? provider : null, model, effort);

    private static List<string> Problems(StepTeamDto team, params TeamContracts.SplitTask[] tasks) =>
        TeamContracts.Problems(new TeamContracts.SplitOutput("", tasks), team, Criteria, team.Selection == WorkerSelections.Auto ? Offers : null, review: false);

    [Fact]
    public void Team_schemas_are_strict() =>
        Assert.All([TeamContracts.SplitSchema, TeamContracts.WorkerSchema, TeamContracts.ClarifySchema, TeamReviewMerge.Schema(StepContracts.ReviewSchema)], StrictSchema.Check);

    [Fact]
    public void A_split_is_read_only_when_it_is_complete()
    {
        var split = TeamContracts.ParseSplit(JsonNode.Parse(
            """
            {"summary":"Two parts","tasks":[
              {"id":" T1 ","title":" API ","instructions":" Add it. ","criterionIds":[" AC-1 "],"paths":[" .\\src\\api\\ ","src/a.cs","src/web/**"],"dependsOn":[],"worker":2,"provider":null,"model":null,"effort":null},
              {"id":"T2","title":"Web","instructions":"Show it.","criterionIds":[],"paths":["."],"dependsOn":["T1"],"worker":null,"provider":"codex","model":"","effort":"high"}]}
            """))!;
        Assert.Equal("Two parts", split.Summary);
        Assert.Equal(("T1", 2, "API", "Add it."), (split.Tasks[0].Id, split.Tasks[0].Worker, split.Tasks[0].Title, split.Tasks[0].Instructions));
        Assert.Equal(["AC-1"], split.Tasks[0].CriterionIds);
        Assert.Equal(["src/api/", "src/a.cs", "src/web/"], split.Tasks[0].Paths);
        Assert.Equal((null, "codex", null, "high"), (split.Tasks[1].Worker, split.Tasks[1].Provider, split.Tasks[1].Model, split.Tasks[1].Effort));
        Assert.True(TeamContracts.Covers(split.Tasks[1].Paths, "any/file.cs"));
        Assert.True(TeamContracts.Covers(split.Tasks[0].Paths, "src/web/deep/x.ts"));
        Assert.False(TeamContracts.Covers(split.Tasks[0].Paths, "src/a.cs.txt"));
        Assert.Empty(TeamContracts.ParseSplit(JsonNode.Parse("""{"summary":"Too small","tasks":[]}"""))!.Tasks);

        const string task = """{"id":"T1","title":"t","instructions":"i","criterionIds":[],"paths":[],"dependsOn":[]}""";
        Assert.NotNull(TeamContracts.ParseSplit(JsonNode.Parse($$"""{"summary":"x","tasks":[{{task}}]}""")));
        foreach (var invalid in new[]
                 {
                     "null", "[]", """{"summary":"No list"}""", """{"tasks":[]}""", """{"summary":"x","tasks":[1]}""",
                     $$"""{"summary":"x","tasks":[{{task.Replace("\"id\":\"T1\",", "", StringComparison.Ordinal)}}]}""",
                     $$"""{"summary":"x","tasks":[{{task.Replace("\"paths\":[]", "\"paths\":[1]", StringComparison.Ordinal)}}]}""",
                     $$"""{"summary":"x","tasks":[{{task.Replace(",\"dependsOn\":[]", "", StringComparison.Ordinal)}}]}""",
                 })
        {
            Assert.Null(TeamContracts.ParseSplit(JsonNode.Parse(invalid)));
        }
    }

    [Fact]
    public void The_lead_may_choose_only_agents_that_the_host_offers()
    {
        Assert.Empty(Problems(Auto, Part("T1", "a/"), Part("T2", "b/", model: "opus", effort: "high"), Part("T3", "c/", provider: "codex", model: "anything")));
        Assert.Contains("needs a provider of the list", Assert.Single(Problems(Auto, Part("T1", "a/", provider: "geminiCli"))), StringComparison.Ordinal);
        Assert.Contains("needs a provider of the list, not none", Assert.Single(Problems(Auto, Part("T1", "a/", provider: null))), StringComparison.Ordinal);
        Assert.Contains("does not offer the model gpt", Assert.Single(Problems(Auto, Part("T1", "a/", model: "gpt"))), StringComparison.Ordinal);
        Assert.Contains("supports only the efforts low, medium", Assert.Single(Problems(Auto, Part("T1", "a/", effort: "high"))), StringComparison.Ordinal);
        Assert.Contains("at most 3 workers", Assert.Single(Problems(Auto, [.. Enumerable.Range(1, 4).Select(i => Part("T" + i, i + "/"))])), StringComparison.Ordinal);
    }

    [Fact]
    public void Workers_that_the_user_picked_get_at_most_one_task_each()
    {
        Assert.Empty(Problems(Manual, Part("T1", "a/", 2), Part("T2", "b/", 1)));
        Assert.Contains("needs a worker from 1 to 2", Assert.Single(Problems(Manual, Part("T1", "a/", 3))), StringComparison.Ordinal);
        Assert.Contains("needs a worker from 1 to 2", Assert.Single(Problems(Manual, Part("T1", "a/"))), StringComparison.Ordinal);
        Assert.Contains("Worker 1 has more than one task", Assert.Single(Problems(Manual, Part("T1", "a/", 1), Part("T2", "b/", 1))), StringComparison.Ordinal);

        // The user's model and effort count, whatever the Lead writes.
        var lead = new AgentChoiceDto(ProviderKind.ClaudeCode, "work", "sonnet", "medium");
        Assert.Equal(Manual.Workers[0], TeamContracts.AgentOf(Part("T1", "a/", 1, model: "haiku"), Manual, lead));
        Assert.Equal(new AgentChoiceDto(ProviderKind.ClaudeCode, "work", "opus", null), TeamContracts.AgentOf(Part("T1", "a/", model: "opus"), Auto, lead));
        Assert.Equal(new AgentChoiceDto(ProviderKind.Codex, null, null, "high"), TeamContracts.AgentOf(Part("T1", "a/", provider: "codex", effort: "high"), Auto, lead));
    }

    [Fact]
    public void Tasks_that_run_at_the_same_time_never_share_a_path()
    {
        Assert.Contains("T1 and T2 both change src/api/", Assert.Single(Problems(Auto, Part("T1", "src/api/"), Part("T2", "src/"))), StringComparison.Ordinal);
        Assert.Contains("both change the whole workspace", Assert.Single(Problems(Auto, Part("T1", ""), Part("T2", "b/"))), StringComparison.Ordinal);
        Assert.Empty(Problems(Auto, Part("T1", "src/a"), Part("T2", "src/ab")));

        // One after the other is fine, also over a task between them.
        Assert.Empty(Problems(Auto, Part("T1", "src/"), Part("T2", "b/", needs: "T1"), Part("T3", "src/x.cs", needs: "T2")));
        Assert.Contains("in a circle", Assert.Single(Problems(Auto, Part("T1", "a/", needs: "T2"), Part("T2", "b/", needs: "T1"))), StringComparison.Ordinal);
        Assert.Contains("unknown task T9", Assert.Single(Problems(Auto, Part("T1", "a/", needs: "T9"))), StringComparison.Ordinal);
        Assert.Contains("outside the workspace", Assert.Single(Problems(Auto, Part("T1", "../other"))), StringComparison.Ordinal);
        Assert.Equal(["T3", "T2", "T1"], TeamContracts.Ordered([Part("T1", "a/", needs: "T2"), Part("T2", "b/", needs: "T3"), Part("T3", "c/")])!.Select(t => t.Id));
    }

    [Fact]
    public void Reviewers_may_read_the_same_files_but_never_wait_for_each_other()
    {
        List<string> Check(params TeamContracts.SplitTask[] tasks) =>
            TeamContracts.Problems(new TeamContracts.SplitOutput("", tasks), Auto, Criteria, Offers, review: true);

        Assert.Empty(Check(Part("T1", "src/"), Part("T2", "src/"), Part("T3", "src/") with { Paths = [] }));
        Assert.Contains("must not depend", Assert.Single(Check(Part("T1", "src/"), Part("T2", "src/", needs: "T1"))), StringComparison.Ordinal);
        Assert.Contains("unknown criterion AC-9", Assert.Single(Check(Part("T1", "src/") with { CriterionIds = ["AC-9"] })), StringComparison.Ordinal);
    }

    [Fact]
    public void A_worker_answers_with_its_status_and_a_question_only_when_it_needs_one()
    {
        var output = TeamContracts.ParseWorker(JsonNode.Parse("""{"status":"done","summary":"Done","filesChanged":["a.cs"],"notes":"","question":null}"""))!;
        Assert.Equal(("done", "Done", "a.cs", "", null), (output.Status, output.Summary, output.FilesChanged[0], output.Notes, output.Question));
        Assert.Equal("Which name?", TeamContracts.ParseWorker(JsonNode.Parse(
            """{"status":"needs_clarification","summary":"","filesChanged":[],"notes":"","question":" Which name? "}"""))!.Question);
        foreach (var invalid in new[]
                 {
                     "null", """{"status":"done","summary":"Done","filesChanged":["a.cs"]}""", """{"status":"ok","summary":"","filesChanged":[],"notes":""}""",
                     """{"status":"needs_clarification","summary":"","filesChanged":[],"notes":"","question":" "}""",
                 })
        {
            Assert.Null(TeamContracts.ParseWorker(JsonNode.Parse(invalid)));
        }
    }

    [Fact]
    public void Only_agents_of_a_team_get_a_role_or_the_work_of_others()
    {
        var implement = StepContracts.Spec(Column.Implement);
        var alone = StepContracts.BriefSections(implement, Input());
        Assert.StartsWith("Current step: Implement. Goal: ", StepContracts.Join(alone)[StepContracts.Join(alone).IndexOf("Current step:", StringComparison.Ordinal)..],
            StringComparison.Ordinal);
        Assert.DoesNotContain(alone, s => s.Key == BriefKeys.Team);

        // The last turn of the Lead only adds a section, so a later rework can continue its session (the rules did not change).
        var finish = StepContracts.BriefSections(implement, Input() with { Team = "Worker 1 did the API." });
        Assert.Equal(alone.Select(s => (s.Key, s.Text)), finish.Where(s => s.Key != BriefKeys.Team).Select(s => (s.Key, s.Text)));
        Assert.Contains("Worker 1 did the API.", finish.Single(s => s.Key == BriefKeys.Team).Text, StringComparison.Ordinal);
        Assert.NotNull(StepContracts.Delta(implement, finish, alone));

        var worker = StepContracts.Join(StepContracts.BriefSections(implement with { Role = "worker 2", Goal = "Do your task." }, Input()));
        Assert.Contains("Current step: Implement (worker 2). Goal: Do your task.", worker, StringComparison.Ordinal);
        Assert.DoesNotContain("Current step: Implement.", worker, StringComparison.Ordinal);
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
