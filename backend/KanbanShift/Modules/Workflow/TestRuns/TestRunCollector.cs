using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow.TestRuns;

internal sealed class TestRunCollector : ITestRunCollector
{
    public Task<PreparedTestCommand> PrepareAsync(TestRunContext run, VerificationCommandDto command, int index, CancellationToken ct) =>
        Task.FromResult(new PreparedTestCommand(command.Command, null,
            Path.Combine(run.EvidenceRoot, index.ToString(System.Globalization.CultureInfo.InvariantCulture))));

    public Task<CollectedTests> CollectAsync(TestRunContext run, VerificationCommandDto command, PreparedTestCommand prepared, string output,
        CancellationToken ct) =>
        Task.FromResult(CollectedTests.Empty);
}
