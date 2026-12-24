using System.Text;
using System.Text.Json;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow.TestRuns;

/// <summary>
/// D35: rules first, then one read-only agent for what is left. Anything unclear, unavailable or invalid is unknown, and unknown waits
/// for the user. Failure text is untrusted: at worst it can start one of the limited automatic fixes, never a pass.
/// </summary>
internal sealed class TestFailureTriage(SecretRedactor redactor) : ITestFailureTriage
{
    private const int MaxAsked = 30;
    private const int MaxFailureText = 16_000;
    private const int MaxReason = 600;
    private const string RestId = "REST";

    private static readonly string[] DependencyLists = ["dependencies", "devDependencies", "optionalDependencies"];

    private sealed record Failure(string Id, TriagedCommand Command, TestCaseDto? Case)
    {
        public string Text => Case is null ? Command.Output : string.Join('\n', Case.Error, Case.Expected, Case.Actual);
    }

    public async Task<TriageResult> TriageAsync(TestRunContext run, IReadOnlyList<TriagedCommand> commands, IReadOnlyList<TestCaseDto> cases,
        StepOutcome judged, CancellationToken ct)
    {
        if (judged.Kind != OutcomeKind.Rejected)
        {
            return Blocked(run, commands, judged);
        }

        var failures = Failures(commands, cases);
        var causes = new Dictionary<string, CaseCause>(StringComparer.Ordinal);
        foreach (var failure in failures)
        {
            var cause = TestFailureRules.Environment(failure.Text, failure.Case is null ? failure.Command.ExitCode : null,
                            name => IsMissingPackage(run.Workspace, failure.Command.Command.Cwd, name))
                        ?? (failure.Case is null ? TestFailureRules.Build(failure.Text) : null);
            if (cause is not null)
            {
                causes[failure.Id] = cause;
            }
        }

        // An environment error stops the ticket whatever the other failures are, so there is nothing to ask yet.
        var open = failures.Where(f => !causes.ContainsKey(f.Id)).ToList();
        if (open.Count > 0 && !causes.Values.Any(c => c.Cause == TestCauses.Environment))
        {
            await AskAsync(run, open, causes, ct).ConfigureAwait(false);
        }

        var known = failures.Where(f => causes.ContainsKey(f.Id)).Select(f => causes[f.Id]).ToList();
        var (outcome, winner) = Decide(known, run.Settings.AutoFix);
        var caseCauses = failures.Where(f => f.Case is not null && causes.ContainsKey(f.Id)).ToDictionary(f => f.Case!.Id, f => causes[f.Id]);
        if (outcome.Kind == OutcomeKind.Rejected)
        {
            outcome = outcome with
            {
                Detail = TestNotes.Build(TestNotes.FixCode,
                    [.. commands.Where(c => IsFailed(c)).Select(c => new FailedCommand(c.Command.Name, c.Command.Command, c.ExitCode, c.Output))],
                    [.. failures.Where(f => f.Case is not null).Select(f => f.Case! with { CauseDetail = causes.GetValueOrDefault(f.Id)?.Detail })]),
            };
        }

        return new TriageResult(outcome, winner.Cause, winner.Detail, caseCauses)
        {
            CauseSource = winner.Source,
            CommandCauses = failures.Where(f => f.Case is null && causes.ContainsKey(f.Id)).ToDictionary(f => f.Command.Command.Name, f => causes[f.Id]),
        };
    }

    /// <summary>
    /// The next step for a mix of causes: environment first, then whatever the user must decide, and an automatic fix only when every
    /// failure is caused by the code.
    /// </summary>
    public static (StepOutcome Outcome, CaseCause Winner) Decide(IReadOnlyList<CaseCause> causes, bool autoFix)
    {
        CaseCause? Merge(string cause)
        {
            var matches = causes.Where(c => c.Cause == cause).ToList();
            if (matches.Count == 0)
            {
                return null;
            }

            var detail = string.Join(' ', matches.Select(m => m.Detail).Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.Ordinal));
            var source = matches.Any(m => m.Source == "user") ? "user" : matches[0].Source;
            return new CaseCause(cause, detail.Length == 0 ? null : TestNotes.Cut(detail, MaxReason * 2), source);
        }

        if (Merge(TestCauses.Environment) is { } environment)
        {
            return (new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.TestEnvironment, environment.Detail), environment);
        }

        var unknown = Merge(TestCauses.Unknown);
        if (unknown is not null || causes.Count == 0)
        {
            unknown ??= new CaseCause(TestCauses.Unknown, null, "rule");
            return (new StepOutcome(OutcomeKind.NeedsDecision, WorkflowReasons.TestCauseUnknown,
                unknown.Detail ?? "KanbanShift cannot tell why the tests failed."), unknown);
        }

        if (Merge(TestCauses.TestOutdated) is { } outdated)
        {
            return (new StepOutcome(OutcomeKind.NeedsDecision, WorkflowReasons.TestOutdated,
                outdated.Detail ?? "A test expects behaviour that this ticket changes."), outdated);
        }

        var code = Merge(TestCauses.Regression) ?? Merge(TestCauses.CodeBug)!;
        return (autoFix
            ? new StepOutcome(OutcomeKind.Rejected, WorkflowReasons.TestsFailed, code.Detail)
            : new StepOutcome(OutcomeKind.NeedsDecision, WorkflowReasons.TestsFailed, code.Detail ?? "The code does not pass the tests."), code);
    }

    /// <summary>Flaky tests passed after a retry: a warning, never a reason to stop.</summary>
    public static IEnumerable<KeyValuePair<string, CaseCause>> Flaky(IEnumerable<TestCaseDto> cases) =>
        cases.Where(c => c.Status == "flaky")
            .Select(c => KeyValuePair.Create(c.Id, new CaseCause(TestCauses.Flaky, "Failed at first, then passed when it ran again.", "rule")));

    /// <summary>A command that could not run or timed out keeps its outcome; only the cause is added.</summary>
    private static TriageResult Blocked(TestRunContext run, IReadOnlyList<TriagedCommand> commands, StepOutcome judged)
    {
        var none = new Dictionary<string, CaseCause>();
        if (commands.Any(c => c.SpawnError is not null))
        {
            return new TriageResult(judged, TestCauses.Environment, judged.Detail, none) { CauseSource = "rule" };
        }

        foreach (var command in commands.Where(c => c.TimedOut && c.Command.Required))
        {
            if (TestFailureRules.Environment(command.Output, null, name => IsMissingPackage(run.Workspace, command.Command.Cwd, name)) is { } cause)
            {
                return new TriageResult(judged, cause.Cause, cause.Detail, none) { CauseSource = "rule" };
            }
        }

        return new TriageResult(judged, TestCauses.Unknown, judged.Detail, none) { CauseSource = "rule" };
    }

    private static bool IsFailed(TriagedCommand command) => command.Command.Required && command.ExitCode != 0;

    /// <summary>The failed tests of each failed required command, or the command itself when it left no report.</summary>
    private static List<Failure> Failures(IReadOnlyList<TriagedCommand> commands, IReadOnlyList<TestCaseDto> cases)
    {
        var result = new List<Failure>();
        foreach (var command in commands.Where(IsFailed))
        {
            var failed = cases.Where(c => c.Status == "failed" && c.CommandName == command.Command.Name).ToList();
            if (failed.Count == 0)
            {
                result.Add(new Failure($"C{result.Count + 1}", command, null));
            }

            foreach (var test in failed)
            {
                result.Add(new Failure($"T{result.Count + 1}", command, test));
            }
        }

        return result;
    }

    private async Task AskAsync(TestRunContext run, List<Failure> open, Dictionary<string, CaseCause> causes, CancellationToken ct)
    {
        var answer = run.AskAgent is null
            ? new AgentAnswer(null, "No AI agent is available to find the cause.")
            : await run.AskAgent(Describe(open), ct).ConfigureAwait(false);
        var parsed = TriageContract.Parse(answer.Output);
        var problem = answer.Problem ?? (parsed is null ? "The AI answer could not be used." : "The AI did not say why this test failed.");
        for (var i = 0; i < open.Count; i++)
        {
            var failure = open[i];
            if (parsed is null || !parsed.TryGetValue(i < MaxAsked ? failure.Id : RestId, out var found))
            {
                causes[failure.Id] = new CaseCause(TestCauses.Unknown, problem, "agent");
                continue;
            }

            // A test that passed in the previous run and fails now is a regression, whatever word the agent chose for the bug.
            var cause = found.Cause == TestCauses.CodeBug && failure.Case?.Regression == true ? TestCauses.Regression : found.Cause;
            causes[failure.Id] = new CaseCause(cause, TestNotes.Cut(redactor.Redact(found.Reason), MaxReason), "agent");
        }
    }

    private static string Describe(List<Failure> open)
    {
        var text = new StringBuilder();
        var each = Math.Max(400, MaxFailureText / Math.Min(open.Count, MaxAsked));
        foreach (var failure in open.Take(MaxAsked))
        {
            text.Append("id: ").AppendLine(failure.Id);
            if (failure.Case is not { } test)
            {
                var output = failure.Command.Output;
                text.Append("command without a test report: ").AppendLine(failure.Command.Command.Command);
                text.AppendLine(output.Length > each ? output[^each..] : output);
                continue;
            }

            text.Append("test: ").AppendLine(TestNotes.Name(test));
            if (test.Regression)
            {
                text.AppendLine("this test passed in the previous run");
            }

            if (test.CriterionIds.Count > 0)
            {
                text.Append("criteria: ").AppendLine(string.Join(", ", test.CriterionIds));
            }

            text.AppendLine(TestNotes.Cut($"expected: {test.Expected}\nactual: {test.Actual}\nerror: {test.Error}", each));
        }

        if (open.Count > MaxAsked)
        {
            text.Append("id: ").AppendLine(RestId);
            text.Append(open.Count - MaxAsked).AppendLine(" more failing tests. Give one cause for all of them, or unknown when they differ:");
            text.AppendLine(string.Join('\n', open.Skip(MaxAsked).Take(100).Select(f => f.Case is null ? f.Command.Command.Name : TestNotes.Name(f.Case))));
        }

        return text.ToString();
    }

    /// <summary>
    /// True when a Node package is not installed although it should be: there is no node_modules at all, or package.json names the package.
    /// A missing own file, or a package nobody declared, is a mistake in the code.
    /// </summary>
    private static bool IsMissingPackage(string workspace, string cwd, string name)
    {
        if (name.StartsWith('.') || name.StartsWith('/') || Path.IsPathRooted(name) || name.StartsWith("node:", StringComparison.Ordinal)
            || !PathContainment.TryResolveInsideRoot(workspace, cwd.Length == 0 ? "." : cwd, out var folder, allowRoot: true))
        {
            return false;
        }

        var parts = name.Split('/');
        var package = name.StartsWith('@') && parts.Length > 1 ? parts[0] + "/" + parts[1] : parts[0];
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        var declared = false;
        var hasModules = false;
        for (var current = folder; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            var modules = Path.Combine(current, "node_modules");
            if (Directory.Exists(Path.Combine(modules, package)))
            {
                return false;
            }

            hasModules |= Directory.Exists(modules);
            declared |= Declares(Path.Combine(current, "package.json"), package);
            if (string.Equals(Path.TrimEndingDirectorySeparator(current), root, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
        }

        return !hasModules || declared;
    }

    private static bool Declares(string packageJson, string package)
    {
        try
        {
            if (!File.Exists(packageJson))
            {
                return false;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(packageJson));
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && DependencyLists.Any(key =>
                       document.RootElement.TryGetProperty(key, out var list) && list.ValueKind == JsonValueKind.Object && list.TryGetProperty(package, out _));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }
}
