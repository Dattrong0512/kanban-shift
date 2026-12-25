using KanbanShift.Modules.Git.Contracts;

namespace KanbanShift.Modules.Git;

internal sealed class TeamWorkspaces : ITeamWorkspaces
{
    public Task<TeamSnapshot> SnapshotAsync(string workspacePath, string runId, CancellationToken ct = default) =>
        throw new NotImplementedException();

    public Task<string> CreateWorkerAsync(string workspacePath, string runId, int position, string snapshotCommit, CancellationToken ct = default) =>
        throw new NotImplementedException();

    public Task<WorkerResult> CaptureAsync(string workerPath, string runId, int position, string snapshotCommit, CancellationToken ct = default) =>
        throw new NotImplementedException();

    public Task<IntegrationResult> IntegrateAsync(string workspacePath, string runId, string snapshotCommit, IReadOnlyList<string> resultCommits,
        CancellationToken ct = default) => throw new NotImplementedException();

    public Task<IReadOnlyList<string>> UnresolvedAsync(string workspacePath, IReadOnlyList<string> paths, CancellationToken ct = default) =>
        throw new NotImplementedException();

    public Task RemoveAsync(string repoPath, string runId, bool keepResults, CancellationToken ct = default) =>
        throw new NotImplementedException();

    public Task CleanUpAsync(string repoPath, IReadOnlyCollection<string> keepRunIds, CancellationToken ct = default) =>
        throw new NotImplementedException();
}
