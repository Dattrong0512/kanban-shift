using System.Globalization;
using System.Text;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.FormalVerification.Contracts;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow.TestRuns;

internal sealed record ReportFile(byte[] Content, string Name);

/// <summary>
/// The report a user shares (D34): tests, review, acceptance criteria and changed files. It holds text only. Screenshots, videos and
/// traces can show secrets, so they stay on this computer.
/// </summary>
internal sealed class VerificationReport(WorkflowEngine engine, ITickets tickets, IFormalVerification formal, SqliteDatabase db, SecretRedactor redactor, TimeProvider time)
{
    private const int MaxFailures = 100;
    private const int MaxRows = 1_000;
    private const int MaxFiles = 300;
    private const int MaxError = 3_000;

    public async Task<ReportFile?> BuildAsync(string ticketId, bool html, bool withJiraText, CancellationToken ct)
    {
        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false);
        var workflow = ticket is null ? null : await engine.GetAsync(ticketId, ct).ConfigureAwait(false);
        if (ticket is null || workflow is null)
        {
            return null;
        }

        var d = new ReportDocument(html);
        d.Title($"Verification report {ticket.IssueKey}");
        if (withJiraText)
        {
            d.Paragraph(ticket.Title);
        }

        d.Paragraph($"Created {time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC by KanbanShift. "
            + "Screenshots, videos and traces are not included.");
        AddAgents(d, workflow);
        await AddTestsAsync(d, ticketId, workflow, ct).ConfigureAwait(false);
        AddReview(d, workflow);
        AddFormal(d, await formal.GetAsync(ticketId, ct).ConfigureAwait(false));
        AddCriteria(d, workflow, withJiraText);
        await AddChangesAsync(d, ticketId, ct).ConfigureAwait(false);

        var key = string.Concat(ticket.IssueKey.Select(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-' ? ch : '_'));
        return new ReportFile(Encoding.UTF8.GetBytes(redactor.Redact(d.ToString())), $"verification-{key}.{(html ? "html" : "md")}");
    }

    private static void AddAgents(ReportDocument d, WorkflowDto w)
    {
        d.Heading(2, "Agents");
        var reviewer = w.ReviewProvider ?? w.CodeProvider;
        var reviewModel = w.ReviewModel ?? (w.ReviewProvider is null ? w.CodeModel : null);
        var lines = new List<string>
        {
            "Code: " + Agent(w.CodeProvider, w.CodeModel),
            "Review: " + (w.Reviews.Any(r => r.Kind == "code") ? Agent(reviewer, reviewModel) : "not reviewed yet"),
        };
        if (w.CodeProvider is not null && reviewer == w.CodeProvider)
        {
            lines.Add(string.Equals(reviewModel, w.CodeModel, StringComparison.OrdinalIgnoreCase)
                ? "Reviewed by the same agent."
                : "Reviewed by the same agent with another model.");
        }

        d.List(lines);
    }

    private static string Agent(ProviderKind? kind, string? model) => kind switch
    {
        ProviderKind.ClaudeCode => "Claude Code",
        ProviderKind.Codex => "Codex",
        ProviderKind.GeminiCli => "Gemini CLI",
        _ => "not set",
    } + (string.IsNullOrWhiteSpace(model) ? "" : $" ({model})");

    private async Task AddTestsAsync(ReportDocument d, string ticketId, WorkflowDto w, CancellationToken ct)
    {
        d.Heading(2, "Tests");
        if (w.Tests.FirstOrDefault(t => t.Status != "running") is not { } run)
        {
            d.Paragraph("No finished test run.");
            return;
        }

        var totals = run.Commands.Select(c => c.Tests).OfType<TestSummaryDto>().ToList();
        d.Paragraph($"Run #{run.RunNumber}: {run.Status}.{(run.Detail is null ? "" : " " + run.Detail)}");
        if (totals.Sum(t => t.Total) > 0)
        {
            d.Paragraph($"{totals.Sum(t => t.Passed)} passed, {totals.Sum(t => t.Failed)} failed, {totals.Sum(t => t.Flaky)} flaky, {totals.Sum(t => t.Skipped)} skipped.");
        }

        if (totals.Any(t => t.Flaky > 0))
        {
            d.Paragraph("A flaky test failed first and passed when it ran again. It does not count as a clean pass.");
        }

        d.Table(["Command", "Result", "Required", "Duration"], run.Commands.Select(c => new[]
        {
            $"{c.Name}: {c.Command}",
            c.TimedOut ? "timed out" : c.ExitCode is { } code ? $"exit {code}" : "did not finish",
            c.Required ? "yes" : "no",
            Duration(c.DurationMs),
        }));
        foreach (var note in totals.SelectMany(t => t.Notes).Distinct(StringComparer.Ordinal))
        {
            d.Paragraph(note);
        }

        var cases = await TestReportQueries.ListAsync(db, ticketId, run.Id, ct).ConfigureAwait(false) ?? [];
        if (cases.Count == 0)
        {
            return;
        }

        var failed = cases.Where(c => c.Status is ParsedTest.Failed or ParsedTest.Flaky).ToList();
        foreach (var row in failed.Take(MaxFailures))
        {
            if (await TestReportQueries.DetailAsync(db, ticketId, row.Id, ct).ConfigureAwait(false) is not { } detail)
            {
                continue;
            }

            var c = detail.Case;
            d.Heading(3, $"{(c.Status == ParsedTest.Flaky ? "Flaky" : c.Regression ? "Regression" : "Failed")}: {Name(row)}");
            var facts = new List<string>();
            if (c.File is not null)
            {
                facts.Add($"Location: {c.File}{(c.Line is null ? "" : ":" + c.Line)}");
            }

            if (c.Regression && detail.History.Skip(1).FirstOrDefault(h => h.Status == ParsedTest.Passed) is { } before)
            {
                facts.Add($"Previously passed in run #{before.RunNumber}");
            }

            if (c.Expected is not null)
            {
                facts.Add("Expected: " + c.Expected);
            }

            if (c.Actual is not null)
            {
                facts.Add("Actual: " + c.Actual);
            }

            if (facts.Count > 0)
            {
                d.List(facts);
            }

            if (c.Error is not null)
            {
                d.Code(c.Error.Length > MaxError ? c.Error[..MaxError] + "…" : c.Error);
            }
        }

        if (failed.Count > MaxFailures)
        {
            d.Paragraph($"{failed.Count - MaxFailures} more failed or flaky tests are only listed below.");
        }

        d.Heading(3, "All tests");
        d.Table(["Test", "Status", "Duration", "Criteria"], cases.Take(MaxRows).Select(c => new[]
        {
            Name(c), c.Regression ? "failed (regression)" : c.Status, Duration(c.DurationMs), string.Join(", ", c.CriterionIds),
        }));
        if (cases.Count > MaxRows)
        {
            d.Paragraph($"{cases.Count - MaxRows} more tests are not listed.");
        }
    }

    private static string Name(TestCaseRowDto c) => string.Join(" › ", new[] { c.Suite, c.Title }.Where(t => !string.IsNullOrWhiteSpace(t)))
        + (c.Browser is null ? "" : $" [{c.Browser}]");

    private static string Duration(long ms) => ms < 1_000
        ? $"{ms} ms"
        : string.Create(CultureInfo.InvariantCulture, $"{ms / 1000d:0.0} s");

    private static void AddReview(ReportDocument d, WorkflowDto w)
    {
        d.Heading(2, "Code review");
        if (w.Reviews.FirstOrDefault(r => r.Kind == "code") is not { } review)
        {
            d.Paragraph("No code review yet.");
            return;
        }

        d.Paragraph(review.Effective switch
        {
            "passed" => "Result: passed.",
            "rejected" => "Result: changes requested.",
            "stale" => "Result: out of date. The code or the tests changed after this review.",
            _ => "Result: not valid.",
        });
        if (!string.IsNullOrWhiteSpace(review.Summary))
        {
            d.Paragraph(review.Summary);
        }

        if (review.Findings.Count > 0)
        {
            d.Table(["Severity", "Finding", "Location"], review.Findings.Select(f => new[]
            {
                f.Severity, $"{f.Title}. {f.Detail}", f.File is null ? "" : f.Line is null ? f.File : $"{f.File}:{f.Line}",
            }));
        }
    }

    /// <summary>D37: a proof is about the model that an agent wrote, and the report says so.</summary>
    private static void AddFormal(ReportDocument d, FormalVerificationDto formal)
    {
        d.Heading(2, "Formal verification");
        d.Paragraph(formal.State switch
        {
            FormalStates.Passed => "Result: every rule holds in the model. Z3 checks a model of the rules that an agent wrote, not the running app.",
            FormalStates.Counterexample => "Result: a case breaks a rule in the model.",
            FormalStates.Waived => $"Does not apply. The user's reason: {formal.Waiver?.Reason}",
            FormalStates.NoRules => "The agent found no rule that Z3 can check.",
            FormalStates.Running => "Still running.",
            FormalStates.Unchecked => "Result: the rules could not be checked.",
            _ => "The code as it is now was not checked.",
        });
        if (formal.Run is not { Stale: false, Checks.Count: > 0 } run)
        {
            return;
        }

        d.Table(["Rule", "Result", "Case that breaks it"], run.Checks.Select(c => new[]
        {
            c.Title, c.Result, string.Join(", ", c.Counterexample.Select(v => $"{v.Name} = {v.Value}")),
        }));
    }

    private static void AddCriteria(ReportDocument d, WorkflowDto w, bool withJiraText)
    {
        d.Heading(2, "Acceptance criteria");
        if (w.AcceptanceCriteria is not { Items.Count: > 0 } criteria)
        {
            d.Paragraph("This ticket has no acceptance criteria.");
            return;
        }

        var results = w.Reviews.FirstOrDefault(r => r.Kind == "code")?.AcceptanceCriteria ?? [];
        string[] headers = withJiraText ? ["Criterion", "Text", "Review"] : ["Criterion", "Review"];
        d.Table(headers, criteria.Items.Select(item =>
        {
            var result = results.FirstOrDefault(r => r.CriterionId == item.Key);
            var text = result is null ? "not reviewed" : $"{result.Status.Replace('_', ' ')}: {result.Evidence}";
            return withJiraText ? new[] { item.Key, item.Text, text } : [item.Key, text];
        }));
    }

    private async Task AddChangesAsync(ReportDocument d, string ticketId, CancellationToken ct)
    {
        d.Heading(2, "Changed files");
        DiffSummary diff;
        try
        {
            diff = await engine.WorkspaceSummaryAsync(ticketId, "base", null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WorkflowException or WorkspaceException or IOException)
        {
            d.Paragraph("The list of changed files is not available: the ticket has no readable workspace.");
            return;
        }

        var files = diff.Files.Select(f => new[] { f.Path, f.Binary ? "binary" : $"+{f.Additions} -{f.Deletions}" })
            .Concat(diff.Untracked.Select(path => new[] { path, "new" })).ToList();
        if (files.Count == 0)
        {
            d.Paragraph("No changes.");
            return;
        }

        d.Paragraph($"{files.Count} {(files.Count == 1 ? "file" : "files")}, +{diff.Files.Sum(f => f.Additions)} -{diff.Files.Sum(f => f.Deletions)} compared with {diff.BaseRef}.");
        d.Table(["File", "Change"], files.Take(MaxFiles));
        if (files.Count > MaxFiles)
        {
            d.Paragraph($"{files.Count - MaxFiles} more files are not listed.");
        }
    }
}
