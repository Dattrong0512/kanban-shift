using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow.TestRuns;

internal sealed class TestFailureTriage : ITestFailureTriage
{
    public Task<TriageResult> TriageAsync(TestRunContext run, IReadOnlyList<TriagedCommand> commands, IReadOnlyList<TestCaseDto> cases,
        StepOutcome judged, CancellationToken ct) =>
        Task.FromResult(new TriageResult(judged, null, null, new Dictionary<string, CaseCause>()));
}
