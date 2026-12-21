using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using KanbanShift.Modules.Workflow;
using KanbanShift.Modules.Workflow.Contracts;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

/// <summary>
/// D11 review dialogue: stable finding ids, producer responses, reviewer re-checks, and questions / disagreements that wait for the user.
/// Agents never talk to each other; KanbanShift carries structured findings between steps and the gate is code.
/// </summary>
public sealed class ReviewDialogueTest
{
    private static ReviewFindingDto Finding(string id, string severity, string title = "Title") => new(id, severity, null, null, title, "Detail.");

    private static FindingThreadDto Thread(string id, string severity, string? response = null, string note = "Because.") =>
        new(Finding(id, severity), response is null ? null : new FindingResponseDto(id, response, note));

    // ------------------------------------------------------------------ pure logic

    [Fact]
    public void Findings_get_ticket_wide_ids_after_the_highest_one_used()
    {
        var renumbered = ReviewDialogue.Renumber([Finding("A", "major"), Finding("whatever", "nit")], ReviewDialogue.LastNumber(["F-2", "F-10", "x", "F-"]));

        Assert.Equal(["F-11", "F-12"], renumbered.Select(f => f.Id));
        Assert.Equal(0, ReviewDialogue.LastNumber([]));
    }

    [Fact]
    public void Open_set_carries_still_open_rechecks_and_new_findings_but_not_questions()
    {
        FindingFollowupDto[] followups =
        [
            new("F-1", "still_open", "No.", "major", "Old", "d", null, null),
            new("F-2", "resolved", "Ok.", "major", "Done", "d", null, null),
            new("F-3", "accepted", "Fine.", "minor", "Kept", "d", null, null),
        ];

        var open = ReviewDialogue.OpenSet([Finding("F-4", "minor"), Finding("F-5", "question")], followups);

        Assert.Equal(["F-1", "F-4"], open.Select(f => f.Id));
        Assert.Equal("Old", open[0].Title);
    }

    [Fact]
    public void Producer_must_answer_every_blocker_and_major_finding_with_a_valid_response()
    {
        Assert.Empty(ReviewDialogue.ParseResponses(new JsonObject())!);
        Assert.Null(ReviewDialogue.ParseResponses(JsonNode.Parse("""{"findingResponses":[{"id":"F-1","status":"maybe","note":""}]}""")));
        Assert.Null(ReviewDialogue.ParseResponses(JsonNode.Parse("""{"findingResponses":"F-1"}""")));

        var responses = ReviewDialogue.ParseResponses(JsonNode.Parse("""{"findingResponses":[{"id":" f-1 ","status":"wont_fix","note":" Out of scope. "}]}"""))!;
        Assert.Equal(new FindingResponseDto("f-1", "wont_fix", "Out of scope."), Assert.Single(responses));

        var missing = ReviewDialogue.MissingResponses([Thread("F-1", "major"), Thread("F-2", "blocker"), Thread("F-3", "minor")], responses);
        Assert.Equal(["F-2"], missing);
    }

    [Fact]
    public void Later_responses_win()
    {
        var merged = ReviewDialogue.Merge([[new("F-1", "wont_fix", "a"), new("F-2", "fixed", "b")], [new("f-1", "fixed", "c")]]);

        Assert.Equal("c", merged.Single(r => r.Id.Equals("F-1", StringComparison.OrdinalIgnoreCase)).Note);
        Assert.Equal(2, merged.Count);
    }

    [Fact]
    public void Recheck_keeps_only_open_ids_and_gates_blocker_and_major_ones()
    {
        FindingThreadDto[] recheck = [Thread("F-1", "major"), Thread("F-2", "blocker"), Thread("F-3", "major"), Thread("F-4", "nit")];
        var output = JsonNode.Parse("""
            {"previousFindings":[
              {"id":"F-1","status":"resolved","note":"Fixed in Auth.cs."},
              {"id":"F-2","status":"still_open","note":"Still crashes."},
              {"id":"F-9","status":"resolved","note":"Not ours."},
              {"id":"F-1","status":"still_open","note":"Duplicate ignored."}]}
            """);

        var followups = ReviewDialogue.ParseFollowups(output, recheck)!;
        var problems = ReviewDialogue.RecheckProblems(recheck, followups);

        Assert.Equal(["F-1", "F-2"], followups.Select(f => f.Id));
        Assert.Equal("blocker", followups[1].Severity);
        Assert.Equal(["F-2 [blocker] is still open: Title", "F-3 was not re-checked."], problems);
        Assert.Null(ReviewDialogue.ParseFollowups(JsonNode.Parse("""{"previousFindings":[{"id":"F-1","status":"gone","note":""}]}"""), recheck));
    }

    [Fact]
    public void Questions_and_disagreements_go_to_the_user()
    {
        FindingThreadDto[] recheck = [Thread("F-1", "major", "wont_fix", "Out of scope."), Thread("F-2", "major", "fixed")];
        FindingFollowupDto[] followups =
        [
            new("F-1", "still_open", "It is in AC-2.", "major", "Lockout", "d", null, null),
            new("F-2", "still_open", "Not fixed.", "major", "Other", "d", null, null),
        ];

        var questions = ReviewDialogue.Questions([Finding("F-3", "question", "How many attempts?"), Finding("F-4", "major")], recheck, followups);

        Assert.Equal([("F-3", "question"), ("F-1", "disagreement")], questions.Select(q => (q.Id, q.Kind)));
        Assert.Contains("Out of scope.", questions[1].Text, StringComparison.Ordinal);
        Assert.Contains("It is in AC-2.", questions[1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_open_question_needs_an_answer()
    {
        ReviewQuestionDto[] questions = [new("F-1", "question", "How many?"), new("F-2", "disagreement", "Fix?")];

        Assert.Equal("invalid_answer", Assert.Throws<WorkflowException>(() => ReviewDialogue.ValidateAnswers(questions, [new("F-1", "3")])).Code);
        Assert.Equal("invalid_answer", Assert.Throws<WorkflowException>(() =>
            ReviewDialogue.ValidateAnswers(questions, [new("F-1", "3"), new("F-2", "Keep"), new("F-7", "?")])).Code);
        var valid = ReviewDialogue.ValidateAnswers(questions, [new("F-2", " Keep it "), new("F-1", "3")]);
        Assert.Equal([new ReviewAnswerDto("F-1", "3"), new ReviewAnswerDto("F-2", "Keep it")], valid);
    }

    [Fact]
    public void Decider_waits_for_answers_without_spending_budget_then_reruns_the_producer()
    {
        var limits = new DecideContext(true, new RetryLimits(), true);
        foreach (var (review, producer) in new[] { (Column.PlanReview, Column.Plan), (Column.CodeReview, Column.Implement) })
        {
            var running = WorkflowState.New with { Column = review, Substate = Substate.Running };

            var waiting = WorkflowDecider.Decide(running, new StepCompletedCommand(review, 1, new StepOutcome(OutcomeKind.NeedsAnswer, null, "Q?")), limits);
            Assert.Equal((review, Substate.AwaitingUser, WorkflowReasons.ReviewQuestion), (waiting.State.Column, waiting.State.Substate, waiting.State.Reason));
            Assert.Contains("answer", WorkflowDecider.AllowedActions(waiting.State));
            Assert.Empty(waiting.Effects);

            var answered = WorkflowDecider.Decide(waiting.State, new AnswerCommand("feedback"), limits);
            Assert.Equal((producer, Substate.Running, 1), (answered.State.Column, answered.State.Substate, answered.State.Revision));
            Assert.Equal(Budget.Fresh, answered.State.Used);
            Assert.Equal(new StartStepEffect(producer, "feedback"), Assert.Single(answered.Effects));
        }

        var idle = WorkflowDecider.Decide(WorkflowState.New with { Column = Column.Implement, Substate = Substate.Blocked }, new AnswerCommand("x"), limits);
        Assert.Equal("not_awaiting_answer", idle.Error);
    }

    [Fact]
    public void Briefs_list_findings_with_ids_and_keep_user_decisions_outside_untrusted_blocks()
    {
        var input = new BriefInput("PROJ-1", "Sign in", "Body", 1, 1, [new AcItemDto("AC-1", "Works")], true, null, null)
        {
            OpenFindings = [Thread("F-1", "major", "wont_fix", "Out of scope.")],
            Decisions = [new UserDecision("F-2", "How many attempts?", "Lock after 3 attempts.")],
        };

        var implement = StepContracts.Brief(StepContracts.Spec(Column.Implement), input);
        var review = StepContracts.Brief(StepContracts.Spec(Column.CodeReview), input);

        Assert.Contains("Answer each one in findingResponses", implement, StringComparison.Ordinal);
        Assert.Contains("- F-1 [major] Title: Detail.", implement, StringComparison.Ordinal);
        Assert.DoesNotContain("Implementer: wont_fix", implement, StringComparison.Ordinal);
        Assert.Contains("give it a previousFindings entry", review, StringComparison.Ordinal);
        Assert.Contains("Implementer: wont_fix — Out of scope.", review, StringComparison.Ordinal);
        Assert.Contains("severity \"question\"", review, StringComparison.Ordinal);

        // The answer is an instruction from the user; the agent-written question stays untrusted.
        var decisions = implement[implement.IndexOf("Decisions by the user", StringComparison.Ordinal)..];
        var untrusted = decisions.IndexOf("<<<UNTRUSTED review-questions", StringComparison.Ordinal);
        Assert.InRange(decisions.IndexOf("- F-2: Lock after 3 attempts.", StringComparison.Ordinal), 0, untrusted);
        Assert.True(decisions.IndexOf("- F-2: How many attempts?", StringComparison.Ordinal) > untrusted);
    }

    // ------------------------------------------------------------------ end to end with the fake agent (Plan Review)

    private static object Explain => new
    {
        match = "Current step: Explain.",
        structured = new { summary = "x", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() },
    };

    private static object Implement => new
    {
        match = "Current step: Implement.",
        delayMs = 30_000,
        structured = new { summary = "Done.", filesChanged = Array.Empty<string>(), findingResponses = Array.Empty<object>() },
    };

    private static object PlanWith(string match, string markdown, params object[] responses) => new
    {
        match,
        structured = new
        {
            markdown,
            acMapping = new[] { new { criterionId = "AC-1", approach = "Form" }, new { criterionId = "AC-2", approach = "Banner" } },
            findingResponses = responses,
        },
    };

    private static object ReviewWith(string match, string verdict, object[] findings, object[] previous) => new
    {
        match,
        structured = new
        {
            verdict,
            summary = verdict == "approved" ? "Looks good." : "Needs work.",
            findings,
            acceptanceCriteria = new[] { new { criterionId = "AC-1", status = "met", evidence = "e" }, new { criterionId = "AC-2", status = "met", evidence = "e" } },
            previousFindings = previous,
        },
    };

    private static object Major(string title) => new { id = "x", severity = "major", title, detail = "See AC-2." };

    private static Task<JsonElement> AnswerAsync(SessionsTests.Env env, object answers, HttpStatusCode expected = HttpStatusCode.OK) =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/answer", new
        {
            answers,
        }, expected);

    private static JsonElement Latest(JsonElement w, string step) =>
        w.GetProperty("steps").EnumerateArray().First(s => s.GetProperty("step").GetString() == step);

    [Fact]
    public async Task Reviewer_question_waits_for_the_user_and_the_answer_reaches_the_planner_and_the_next_review()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude,
            Explain,
            ReviewWith("Plan to review v2", "approved", [], [new { id = "F-1", status = "resolved", note = "Lockout is in step 3." }]),
            ReviewWith("Current step: PlanReview.", "changes_requested",
                [Major("No lockout"), new { id = "q", severity = "question", title = "How many failed attempts lock the account?", detail = "AC-2 does not say." }], []),
            // Only matches when the user's decision is in the brief.
            PlanWith("- F-2: Lock after 3 attempts.", "## Plan\n3. Lock after 3 attempts", new { id = "F-1", status = "fixed", note = "Added step 3." }),
            PlanWith("Current step: Plan.", "## Plan\n1. Form"),
            Implement);

        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);
        var w = await WaitAsync(env, "planReview/awaitingUser");
        Assert.Equal("reviewQuestion", w.GetProperty("reason").GetString());
        Assert.Contains("How many failed attempts", w.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Contains("answer", w.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));
        var review = w.GetProperty("reviews")[0];
        Assert.Equal(["F-1", "F-2"], review.GetProperty("findings").EnumerateArray().Select(f => f.GetProperty("id").GetString()));
        Assert.Equal(("F-2", "question"), (review.GetProperty("questions")[0].GetProperty("id").GetString(), review.GetProperty("questions")[0].GetProperty("kind").GetString()));
        Assert.Equal(0, w.GetProperty("budget").GetProperty("planReviewUsed").GetInt32());

        Assert.Equal("invalid_answer", (await AnswerAsync(env, Array.Empty<object>(), HttpStatusCode.BadRequest)).GetProperty("code").GetString());
        await AnswerAsync(env, new[] { new { findingId = "F-2", answer = "Lock after 3 attempts." } });

        w = await WaitAsync(env, "implement/running");
        Assert.Contains("Lock after 3 attempts", w.GetProperty("plan").GetProperty("markdown").GetString(), StringComparison.Ordinal);
        Assert.Equal(0, w.GetProperty("budget").GetProperty("planReviewUsed").GetInt32());
        var plan = Latest(w, "plan");
        Assert.Equal(("F-1", "fixed"), (plan.GetProperty("findingResponses")[0].GetProperty("id").GetString(),
            plan.GetProperty("findingResponses")[0].GetProperty("status").GetString()));
        var recheck = Latest(w, "planReview").GetProperty("openFindings");
        Assert.Equal(("F-1", "fixed"), (recheck[0].GetProperty("finding").GetProperty("id").GetString(),
            recheck[0].GetProperty("response").GetProperty("status").GetString()));
        var passed = w.GetProperty("reviews")[0];
        Assert.Equal("passed", passed.GetProperty("effective").GetString());
        Assert.Equal(("F-1", "resolved"), (passed.GetProperty("followups")[0].GetProperty("id").GetString(),
            passed.GetProperty("followups")[0].GetProperty("status").GetString()));
        Assert.Equal("Lock after 3 attempts.", w.GetProperty("reviews")[1].GetProperty("answers")[0].GetProperty("answer").GetString());

        // Nothing left to answer.
        Assert.Equal("not_awaiting_answer", (await AnswerAsync(env, Array.Empty<object>(), HttpStatusCode.Conflict)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Unanswered_finding_is_sent_back_and_a_wont_fix_the_reviewer_rejects_goes_to_the_user()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude,
            Explain,
            ReviewWith("Plan to review v3", "approved", [], [new { id = "F-1", status = "accepted", note = "The user decided." }]),
            ReviewWith("Plan to review v2", "changes_requested", [], [new { id = "F-1", status = "still_open", note = "AC-2 needs the lockout." }]),
            ReviewWith("Current step: PlanReview.", "changes_requested", [Major("No lockout")], []),
            PlanWith("- F-1: Keep it as is.", "## Plan\nv3", new { id = "F-1", status = "wont_fix", note = "The user accepted it." }),
            PlanWith("Missing: F-1.", "## Plan\nv2", new { id = "F-1", status = "wont_fix", note = "Lockout is out of scope." }),
            PlanWith("Current step: Plan.", "## Plan\nv1"),
            Implement);

        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);
        var w = await WaitAsync(env, "planReview/awaitingUser");

        // The planner first left F-1 unanswered: that answer was refused and retried with the reason.
        var plans = w.GetProperty("steps").EnumerateArray().Where(s => s.GetProperty("step").GetString() == "plan").ToList();
        Assert.Equal(["succeeded", "failed", "succeeded"], plans.Select(p => p.GetProperty("status").GetString()));
        Assert.Contains("Missing: F-1.", plans[1].GetProperty("outcomeDetail").GetString(), StringComparison.Ordinal);

        // Implementer wont_fix + reviewer still_open on a major finding: the user decides, no loop is spent on it.
        var question = w.GetProperty("reviews")[0].GetProperty("questions")[0];
        Assert.Equal(("F-1", "disagreement"), (question.GetProperty("id").GetString(), question.GetProperty("kind").GetString()));
        Assert.Contains("Lockout is out of scope.", question.GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Equal(1, w.GetProperty("budget").GetProperty("planReviewUsed").GetInt32());

        await AnswerAsync(env, new[] { new { findingId = "F-1", answer = "Keep it as is." } });
        w = await WaitAsync(env, "implement/running");
        Assert.Equal("## Plan\nv3", w.GetProperty("plan").GetProperty("markdown").GetString());
        Assert.Equal("accepted", w.GetProperty("reviews")[0].GetProperty("followups")[0].GetProperty("status").GetString());
    }
}
