using KanbanShift.Infrastructure;

namespace KanbanShift.Modules.Workflow.TestRuns;

/// <summary>Where evidence files live: artifacts\evidence\&lt;ticket&gt;\&lt;test result&gt;\.</summary>
internal sealed class EvidencePaths(AppPaths paths)
{
    public string Root => Path.Combine(paths.Artifacts, "evidence");

    public string ForRun(string ticketId, string resultId) => Path.Combine(Root, ticketId, resultId);
}
