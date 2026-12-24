using KanbanShift.Infrastructure;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow.TestRuns;

/// <summary>Where evidence files live: artifacts\evidence\&lt;ticket&gt;\&lt;test result&gt;\.</summary>
internal sealed class EvidencePaths(AppPaths paths) : IEvidenceStore
{
    public string Root => Path.Combine(paths.Artifacts, "evidence");

    public string ForRun(string ticketId, string resultId) => Path.Combine(Root, ticketId, resultId);

    string IEvidenceStore.DirectoryOf(string ticketId, string runId) => ForRun(ticketId, runId);
}
