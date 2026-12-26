using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Workflow;
using KanbanShift.Modules.Workflow.Contracts;
using KanbanShift.Modules.Workflow.Team;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

/// <summary>D38: Code Review with several reviewers, with real Git and the fake CLIs.</summary>
public sealed class TeamReviewTests
{
    private static readonly object[] Scopes = [TeamScript.Part(1, "one/"), TeamScript.Part(2, "two/")];

    private static readonly object Implement = TeamScript.Finish(new Dictionary<string, string> { ["one/a.txt"] = "one", ["two/b.txt"] = "two" });

    private static async Task<SessionsTests.Env> SetupAsync()
    {
        var env = await SessionsTests.SetupAsync(TeamScript.NoLimits(), description: WithAc);
        await TeamScript.VerifyAsync(env, "one/a.txt", "two/b.txt");
        return env;
    }

    private static Task<JsonElement> StartAsync(SessionsTests.Env env, object review) => TeamScript.StartAsync(env, TeamScript.Team(codeReview: review));

    private static object Final(string verdict = "approved") => TeamScript.CodeReview(TeamScript.FinalReview(verdict, [], []));

    private static JsonElement[] Reviews(JsonElement w) =>
        [.. w.GetProperty("reviews").EnumerateArray().Where(r => r.GetProperty("kind").GetString() == "code")];

    private static int[] TurnCounts(SessionsTests.Env env, params string[] names) => [.. names.Select(n => TeamScript.Turns(env, n).Count)];

    private static Task<JsonElement> RetryAsync(SessionsTests.Env env) =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/retry");

    [Fact]
    public async Task Reviewers_work_at_the_same_time_and_the_lead_reviewer_writes_one_review()
    {
        await using var env = await SetupAsync();
        Script(env.Claude,
            Implement,
            TeamScript.ReviewSplit(Scopes),
            TeamScript.CodeReview(TeamScript.PartReview("AC-1", "met", TeamScript.Finding("X1", "minor", "Unclear name")), reviewer: 1, waitFor: "go"),
            TeamScript.CodeReview(TeamScript.FinalReview("approved", [TeamScript.Finding("N1", "nit", "Unclear name")], [TeamScript.Reply("R1-1", "confirmed", "N1")])));
        Script(env.Codex, TeamScript.CodeReview(TeamScript.PartReview("AC-2"), reviewer: 2, waitFor: "go"));

        await StartAsync(env, TeamScript.Manual("claudeCode", "codex"));
        var working = await TeamScript.WaitForPhaseAsync(env, "review", running: 2);
        await TeamScript.WaitForTurnsAsync(env, "reviewer-1", "reviewer-2");
        var workspace = working.GetProperty("workspacePath").GetString()!;
        env.Claude.Release("go");
        env.Codex.Release("go");

        var done = await WaitAsync(env, "done/idle");
        var review = Assert.Single(Reviews(done));
        Assert.Equal("passed", review.GetProperty("effective").GetString());
        var finding = Assert.Single(review.GetProperty("findings").EnumerateArray());
        Assert.Equal(("minor", "Reviewer 1"), (finding.GetProperty("severity").GetString(), Assert.Single(finding.GetProperty("reviewers").EnumerateArray()).GetString()));

        // Everybody reads the ticket's own folder in a new conversation. No worktree is made for a reviewer.
        Assert.All([.. TeamScript.Turns(env, "reviewer-1"), .. TeamScript.Turns(env, "reviewer-2"), .. TeamScript.Turns(env, "review")],
            folder => Assert.Equal(Path.GetFullPath(workspace), Path.GetFullPath(folder), ignoreCase: true));
        await using var c = await env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>().OpenReadAsync();
        var sessions = (await c.QueryAsync<(string Conversation, string Mode, string Approval)>(
            "SELECT cli_session_id, mode, approval_mode FROM agent_sessions WHERE workflow_step IN ('implement', 'codeReview')")).ToList();
        Assert.Equal(5, sessions.Count);
        Assert.Equal(5, sessions.Select(s => s.Conversation).Distinct().Count());
        Assert.Equal(4, sessions.Count(s => s is { Mode: "review", Approval: "readOnly" }));

        // The parts of a review stay with the Lead reviewer: no reviewer is told what another one found.
        Assert.Equal([1, 1, 1, 1], TurnCounts(env, "review-split", "reviewer-1", "reviewer-2", "review"));
        await TeamScript.AssertNothingLeftAsync(env);
    }

    [Fact]
    public async Task A_small_change_is_reviewed_by_the_lead_reviewer_alone()
    {
        await using var env = await SetupAsync();
        Script(env.Claude, Implement, TeamScript.ReviewSplit(), TeamScript.CodeReview(TeamScript.Approved));
        await StartAsync(env, TeamScript.Auto());
        Assert.Equal("passed", Assert.Single(Reviews(await WaitAsync(env, "done/idle"))).GetProperty("effective").GetString());
        Assert.Equal(["split"], (await TeamScript.AgentsAsync(env)).Select(a => a.GetProperty("role").GetString()));
    }

    [Fact]
    public async Task A_failed_reviewer_blocks_and_a_retry_asks_only_the_missing_one()
    {
        await using var env = await SetupAsync();
        Script(env.Claude,
            Implement,
            TeamScript.ReviewSplit(Scopes),
            TeamScript.CodeReview(TeamScript.PartReview("AC-1"), reviewer: 1),
            TeamScript.CodeReview(TeamScript.PartReview("AC-2"), reviewer: 2, times: 2, fail: "error"),
            TeamScript.CodeReview(TeamScript.PartReview("AC-2"), reviewer: 2),
            Final());

        await StartAsync(env, TeamScript.Manual("claudeCode", "claudeCode"));
        var blocked = await WaitAsync(env, "codeReview/blocked");
        Assert.Equal("reviewerFailed", blocked.GetProperty("reason").GetString());
        Assert.Contains("Reviewer 2 (claudeCode)", blocked.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Empty(Reviews(blocked));

        await RetryAsync(env);
        await WaitAsync(env, "done/idle");
        Assert.Equal([1, 1, 3, 1], TurnCounts(env, "review-split", "reviewer-1", "reviewer-2", "review"));
        await TeamScript.AssertNothingLeftAsync(env);
    }

    [Fact]
    public async Task Changed_code_is_tested_and_reviewed_by_everybody_again()
    {
        await using var env = await SetupAsync();
        Script(env.Claude,
            Implement,
            TeamScript.ReviewSplit(Scopes),
            TeamScript.CodeReview(TeamScript.PartReview("AC-1"), reviewer: 1),
            TeamScript.CodeReview(TeamScript.PartReview("AC-2"), reviewer: 2, times: 2, fail: "error"),
            TeamScript.CodeReview(TeamScript.PartReview("AC-2"), reviewer: 2),
            Final());

        await StartAsync(env, TeamScript.Manual("claudeCode", "claudeCode"));
        var workspace = (await WaitAsync(env, "codeReview/blocked")).GetProperty("workspacePath").GetString()!;
        await File.WriteAllTextAsync(Path.Combine(workspace, "one", "a.txt"), "changed by the user");

        // The change is noticed, and the tests come first again.
        await WaitAsync(env, "testing/awaitingUser");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/runTests");
        await WaitAsync(env, "done/idle");
        Assert.Equal([2, 2, 3, 1], TurnCounts(env, "review-split", "reviewer-1", "reviewer-2", "review"));
    }

    [Fact]
    public async Task A_reviewer_that_leaves_out_its_criterion_is_asked_once_more()
    {
        await using var env = await SetupAsync();
        Script(env.Claude,
            Implement,
            TeamScript.ReviewSplit(Scopes),
            TeamScript.CodeReview(TeamScript.PartReview("AC-1"), reviewer: 1),
            TeamScript.CodeReview(TeamScript.PartReview("AC-1"), reviewer: 2, times: 1),
            TeamScript.CodeReview(TeamScript.PartReview("AC-2"), reviewer: 2),
            Final());

        await StartAsync(env, TeamScript.Manual("claudeCode", "claudeCode"));
        await WaitAsync(env, "done/idle");
        var failed = (await TeamScript.AgentsAsync(env)).Single(a => a.GetProperty("status").GetString() == "failed");
        Assert.Equal(("Reviewer 2", "It did not judge AC-2."), (failed.GetProperty("label").GetString(), failed.GetProperty("detail").GetString()));
    }

    [Fact]
    public async Task A_blocker_that_the_lead_reviewer_rejects_is_a_question_for_the_user()
    {
        await using var env = await SetupAsync();
        var security = TeamScript.Finding("X1", "blocker", "Password in the log");
        Script(env.Claude,
            Implement,
            TeamScript.ReviewSplit(Scopes),
            TeamScript.CodeReview(TeamScript.PartReview("AC-1", "met", security), reviewer: 1),
            TeamScript.CodeReview(TeamScript.PartReview("AC-2"), reviewer: 2),
            // The first answer keeps quiet about the blocker, so it is not accepted.
            TeamScript.CodeReview(TeamScript.FinalReview("approved", [], []), times: 1),
            TeamScript.CodeReview(TeamScript.FinalReview("approved", [], [TeamScript.Reply("R1-1", "rejected", null, "The log line has no password.")])));

        await StartAsync(env, TeamScript.Manual("claudeCode", "claudeCode"));
        var w = await WaitAsync(env, "codeReview/awaitingUser");
        Assert.Equal("reviewQuestion", w.GetProperty("reason").GetString());
        var text = Reviews(w)[0].GetRawText();
        Assert.Contains("Password in the log", text, StringComparison.Ordinal);
        Assert.Contains("The log line has no password.", text, StringComparison.Ordinal);
        Assert.Equal([1, 1, 1, 2], TurnCounts(env, "review-split", "reviewer-1", "reviewer-2", "review"));
    }

    [Fact]
    public async Task A_confirmed_blocker_sends_the_lead_back_and_the_next_round_is_new()
    {
        await using var env = await SetupAsync();
        var missing = TeamScript.Finding("N1", "major", "Wrong password path missing");
        Script(env.Claude,
            TeamScript.ReviewSplit(Scopes),
            TeamScript.CodeReview(TeamScript.PartReview("AC-1"), reviewer: 1),
            TeamScript.CodeReview(TeamScript.FinalReview("changes_requested", [missing], [TeamScript.Reply("R2-1", "confirmed", "N1")], second: "not_met"), times: 1),
            Final(),
            new
            {
                match = "Wrong password path missing",
                name = "rework",
                structured = new { summary = "Added the error.", filesChanged = new[] { "two/error.txt" }, findingResponses = Responses },
                writeFiles = new Dictionary<string, string> { ["two/error.txt"] = "from the lead" },
            },
            Implement);
        Script(env.Codex,
            TeamScript.CodeReview(TeamScript.PartReview("AC-2", "not_met", missing), reviewer: 2, times: 1),
            TeamScript.CodeReview(TeamScript.PartReview("AC-2"), reviewer: 2));

        await StartAsync(env, TeamScript.Manual("claudeCode", "codex"));
        var done = await WaitAsync(env, "done/idle");
        var reviews = Reviews(done);
        Assert.Equal(["passed", "rejected"], reviews.Select(r => r.GetProperty("effective").GetString()));
        Assert.Equal("Reviewer 2", Assert.Single(Assert.Single(reviews[1].GetProperty("findings").EnumerateArray()).GetProperty("reviewers").EnumerateArray()).GetString());
        Assert.Equal(1, done.GetProperty("budget").GetProperty("codeReviewUsed").GetInt32());
        Assert.Equal([2, 2, 2, 2, 1], TurnCounts(env, "review-split", "reviewer-1", "reviewer-2", "review", "rework"));
        await TeamScript.AssertNothingLeftAsync(env);
    }

    // ------------------------------------------------------------------ the rules of the merge, without a ticket

    private static ReviewFindingDto Item(string id, string severity) => new(id, severity, "a.cs", 3, "Title " + id, "Detail " + id);

    private static StepContracts.ReviewOutput Review(params ReviewFindingDto[] findings) =>
        StepContracts.ParseReview(JsonNode.Parse("""{"verdict":"approved","summary":"","findings":[],"acceptanceCriteria":[],"previousFindings":[]}"""))! with { Findings = findings, Questions = null };

    [Fact]
    public void Every_serious_finding_needs_a_decision()
    {
        var findings = TeamReviewMerge.Number(1, "Reviewer 1", [Item("a", "blocker"), Item("b", "major"), Item("c", "minor"), Item("d", "question")]);
        Assert.Equal(["R1-1", "R1-2", "R1-3", "R1-4"], findings.Select(f => f.Id));
        Assert.Equal(["R1-1 needs one entry in reviewerFindings.", "R1-2 needs one entry in reviewerFindings.", "R1-4 needs one entry in reviewerFindings."],
            TeamReviewMerge.Problems(findings, [], []));
        Assert.Equal(["R1-1 was rejected without a reason.", "R1-2 needs the id of the finding that covers it."],
            TeamReviewMerge.Problems(findings, [new("r1-1", "rejected", null, ""), new("R1-2", "confirmed", "N9", ""), new("R1-4", "duplicate", "n1", "")], ["N1"]));
        Assert.Null(TeamReviewMerge.ParseReplies(JsonNode.Parse("""{"reviewerFindings":[{"id":"R1-1","status":"ignored","findingId":null,"note":""}]}""")));
        Assert.Null(TeamReviewMerge.ParseReplies(JsonNode.Parse("{}")));
    }

    [Fact]
    public void A_finding_keeps_its_highest_severity_and_everyone_who_found_it()
    {
        var findings = new[] { ("Reviewer 1", 1, "major"), ("Reviewer 2", 2, "blocker"), ("Reviewer 3", 3, "minor") }
            .SelectMany(r => TeamReviewMerge.Number(r.Item2, r.Item1, [Item("x", r.Item3)])).ToList();
        var merged = TeamReviewMerge.Apply(Review(Item("N1", "minor"), Item("N2", "nit")), findings,
            [new("R1-1", "confirmed", "N1", ""), new("R2-1", "duplicate", "N1", ""), new("R3-1", "rejected", null, "Not true.")], "Lead reviewer");
        Assert.Equal([("N1", "blocker", "Reviewer 1, Reviewer 2"), ("N2", "nit", "Lead reviewer")],
            merged.Findings.Select(f => (f.Id, f.Severity, string.Join(", ", f.Reviewers!))));
    }

    [Fact]
    public void A_rejected_blocker_becomes_a_question_with_both_opinions()
    {
        var findings = TeamReviewMerge.Number(2, "Reviewer 2", [Item("x", "blocker")]);
        var merged = TeamReviewMerge.Apply(Review(Item("N1", "nit")), findings, [new("R2-1", "rejected", null, "It is a test value.")], "Lead reviewer");
        Assert.Equal(["N1", "R2-1"], merged.Findings.Select(f => f.Id));
        Assert.Equal("question", merged.Findings[1].Severity);
        Assert.Contains("Detail x", merged.Findings[1].Detail, StringComparison.Ordinal);
        Assert.Equal(2, merged.Questions!.Count);
        Assert.Contains("It is a test value.", merged.Questions[1]!.Rationale, StringComparison.Ordinal);
    }
}
