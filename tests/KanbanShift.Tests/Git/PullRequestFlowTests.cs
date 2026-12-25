using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Git;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.Logging.Abstractions;

namespace KanbanShift.Tests;

public class PullRequestFlowTests
{
    private static readonly byte[] TinyPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D];

    private sealed class FakeRemoteCli : IRemoteCliCommand
    {
        public List<(string Cli, string[] Args, string? Stdin)> Calls { get; } = [];

        public Queue<RemoteCliResult> Responses { get; } = new();

        public Task<RemoteCliResult> RunAsync(string cli, string[] args, string? stdin = null, CancellationToken ct = default)
        {
            Calls.Add((cli, args, stdin));
            return Task.FromResult(Responses.Dequeue());
        }
    }

    private sealed class FakeCheckoutTickets : ICheckoutTickets, IAsyncDisposable
    {
        public Task<IReadOnlyList<CheckoutUse>> DescribeAsync(string projectId, IReadOnlyList<CheckoutPlace> places, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<CheckoutUse>>([.. places.Select(_ => new CheckoutUse(TicketId: "ticket", TicketKey: "KS-10"))]);

        public Task<IAsyncDisposable> HoldAsync(string projectId, IReadOnlyList<CheckoutHold> folders, CancellationToken ct = default) =>
            Task.FromResult<IAsyncDisposable>(this);

        public Task DeliveryChangedAsync(string ticketId, bool? merged, CancellationToken ct = default) => Task.CompletedTask;

        public Task WorktreeRemovedAsync(string ticketId, bool branchDeleted, CancellationToken ct = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeEvidenceStore(string root) : IEvidenceStore
    {
        public string Root { get; } = root;

        public string DirectoryOf(string ticketId, string runId) => Path.Combine(Root, ticketId, runId);
    }

    private sealed class FakeEvidenceSource(string kind, string ticketId, string runId, string fileId, string relativePath) : IEvidenceSource
    {
        public string Kind => kind;

        public Task<IReadOnlyList<EvidenceRun>> ListRunsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<EvidenceRun>>([new EvidenceRun(runId, ticketId, "project", 1, "passed", 1000, false)]);

        public Task<IReadOnlyList<EvidenceFileRecord>> ListFilesAsync(string id, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<EvidenceFileRecord>>(id == runId ? [new EvidenceFileRecord(fileId, relativePath)] : []);

        public Task MarkDeletedAsync(IReadOnlyList<string> fileIds, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed record FlowRun(Dictionary<string, PullRequestStepResult> Steps, PullRequestStepResult Last);

    /// <summary>Runs the steps in their order like the page does: the first failed one ends the run.</summary>
    private static async Task<FlowRun> RunFlowAsync(PullRequestFlowService flow, ProjectDto project, GitCheckout checkout, PullRequestFlowRequest request,
        string start = PullRequestSteps.Commit)
    {
        var steps = new Dictionary<string, PullRequestStepResult>(StringComparer.Ordinal);
        PullRequestStepResult? last = null;
        foreach (var step in PullRequestSteps.Ordered.SkipWhile(s => s != start))
        {
            last = await flow.ExecuteStepAsync(project, checkout, SampleTicket(), step, request, TestContext.Current.CancellationToken);
            steps.Add(step, last);
            request = request with { UploadedImages = last.UploadedImages ?? request.UploadedImages };
            if (last.Status == "failed")
            {
                break;
            }
        }

        return new FlowRun(steps, last!);
    }

    private static TicketDetailDto SampleTicket() => new(
        "ticket",
        "project",
        "KS-10",
        "Add pull request view",
        "Story",
        "Medium",
        [],
        "In Progress",
        "https://jira.example/browse/KS-10",
        "done",
        "idle",
        1,
        "Full description",
        true,
        [new AcDto("AC-1", "Shows GitHub and GitLab views", "active")],
        [],
        null,
        0);

    [Fact]
    public async Task Flow_commits_publishes_checks_sync_creates_pr_and_tracks_snapshot()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.GitAsync("switch", "-c", "feature/ks-10");
        repo.Write("feature.txt", "new feature\n");

        // Configure origin URL to look like GitHub while using local bare repo via url.insteadOf!
        await repo.GitAsync("config", $"url.{repo.RemotePath.Replace('\\', '/')}.insteadOf", "https://github.com/owner/repo.git");
        await repo.GitAsync("remote", "set-url", "origin", "https://github.com/owner/repo.git");

        var db = await TestDb.CreateAsync();
        await using var _db = db;
        await db.Db.WriteAsync((c, tx) => c.ExecuteAsync("""
            INSERT INTO tickets (id,project_id,issue_key,title,last_activity_at,created_at)
            VALUES ('ticket','project','KS-10','Add pull request view',0,0)
            """, transaction: tx));

        var git = new GitService(new SecretRedactor());
        var tickets = new FakeCheckoutTickets();
        var cli = new FakeRemoteCli();
        var registry = new PullRequestProviderRegistry([new GitHubCli(cli), new GitLabProvider(cli)]);
        using var signal = new OutboxSignal();
        using var tracker = new PullRequestTracker(db.Db, registry, signal, NullLogger<PullRequestTracker>.Instance);
        var evidence = new PullRequestEvidence([], new FakeEvidenceStore(Path.GetTempPath()));
        var flow = new PullRequestFlowService(git, tickets, cli, registry, tracker, evidence);
        var project = new ProjectDto("project", "Repo", repo.Path, "main", false, 0, null, "main");
        var checkout = (await new CheckoutService(git, new WorktreeService(git), new GitDiffService(), tickets).ListAsync(project, default)).Single();

        // PR creation response + PR view response.
        cli.Responses.Enqueue(new RemoteCliResult(0, """{"number":55,"html_url":"https://github.com/owner/repo/pull/55"}""", ""));
        cli.Responses.Enqueue(new RemoteCliResult(0, """
            {"number":55,"url":"https://github.com/owner/repo/pull/55","title":"KS-10: Add PR view","body":"Body","state":"OPEN","isDraft":false,
             "author":{"login":"dev"},"headRefName":"feature/ks-10","baseRefName":"main","headRefOid":"abc","statusCheckRollup":[]}
            """, ""));

        var result = await RunFlowAsync(flow, project, checkout, new PullRequestFlowRequest(checkout.Id, "KS-10: Add feature", "KS-10: Add PR view", "Body", "main", false));

        Assert.Equal((PullRequestSteps.Create, "done"), (result.Last.Step, result.Last.Status));
        Assert.Equal("done", result.Steps[PullRequestSteps.Commit].Status);
        Assert.Equal("done", result.Steps[PullRequestSteps.Track].Status);
        Assert.Equal("done", result.Steps[PullRequestSteps.Sync].Status);
        Assert.Equal("done", result.Steps[PullRequestSteps.Push].Status);
        Assert.Equal("skipped", result.Steps[PullRequestSteps.Upload].Status);
        Assert.Equal("done", result.Steps[PullRequestSteps.Create].Status);
        Assert.Equal(55, result.Last.Snapshot!.Number);

        var cached = await tracker.CachedAsync("ticket", "feature/ks-10", default);
        Assert.Equal(55, cached!.Number);
        Assert.True((await git.GetStatusAsync(repo.Path)).IsClean);
        Assert.Equal("origin/feature/ks-10", (await git.GetStatusAsync(repo.Path)).Upstream);
    }

    [Fact]
    public async Task Flow_tracks_existing_remote_branch_and_stops_when_diverged_without_force_push()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.GitAsync("switch", "-c", "feature/existing");
        repo.Write("a.txt", "base\n");
        await repo.GitAsync("add", "a.txt");
        await repo.GitAsync("commit", "-m", "shared");
        await repo.GitAsync("push", "origin", "feature/existing");

        // Advance remote from another clone inside repo.Root (so GitTestRepo.Dispose clears read-only .git/objects).
        var otherDir = Path.Combine(repo.Root, "other-" + Guid.NewGuid().ToString("N")[..6]);
        await GitRunner.RunCheckedAsync(repo.Root, ["clone", repo.RemotePath, otherDir], "clone_failed");
        await GitRunner.RunCheckedAsync(otherDir, ["config", "user.email", "t@test"], "cfg");
        await GitRunner.RunCheckedAsync(otherDir, ["config", "user.name", "Test"], "cfg");
        await GitRunner.RunCheckedAsync(otherDir, ["switch", "feature/existing"], "sw");
        await File.WriteAllTextAsync(Path.Combine(otherDir, "remote.txt"), "remote\n");
        await GitRunner.RunCheckedAsync(otherDir, ["add", "remote.txt"], "add");
        await GitRunner.RunCheckedAsync(otherDir, ["commit", "-m", "remote commit"], "commit");
        await GitRunner.RunCheckedAsync(otherDir, ["push", "origin", "feature/existing"], "push");

        // Local commit causes divergence.
        repo.Write("local.txt", "local\n");
        await repo.GitAsync("add", "local.txt");
        await repo.GitAsync("commit", "-m", "local commit");

        await repo.GitAsync("config", $"url.{repo.RemotePath.Replace('\\', '/')}.insteadOf", "https://github.com/owner/repo.git");
        await repo.GitAsync("remote", "set-url", "origin", "https://github.com/owner/repo.git");

        await using var db = await TestDb.CreateAsync();
        var git = new GitService(new SecretRedactor());
        var tickets = new FakeCheckoutTickets();
        var cli = new FakeRemoteCli();
        var registry = new PullRequestProviderRegistry([new GitHubCli(cli), new GitLabProvider(cli)]);
        using var signal = new OutboxSignal();
        using var tracker = new PullRequestTracker(db.Db, registry, signal, NullLogger<PullRequestTracker>.Instance);
        var flow = new PullRequestFlowService(git, tickets, cli, registry, tracker, new PullRequestEvidence([], new FakeEvidenceStore(Path.GetTempPath())));
        var project = new ProjectDto("project", "Repo", repo.Path, "main", false, 0, null, "main");
        var checkout = (await new CheckoutService(git, new WorktreeService(git), new GitDiffService(), tickets).ListAsync(project, default)).Single();

        var result = await RunFlowAsync(flow, project, checkout, new PullRequestFlowRequest(checkout.Id, null, "Diverged PR", "Body", "main", false));

        Assert.Equal("failed", result.Last.Status);
        Assert.Equal("done", result.Steps[PullRequestSteps.Track].Status);
        Assert.Equal(PullRequestSteps.Sync, result.Last.Step);
        Assert.Equal("branch_diverged", result.Last.ErrorCode);
        Assert.True(result.Last.Diverged);
        Assert.Equal(1, result.Last.Ahead);
        Assert.Equal(1, result.Last.Behind);
        // Never called gh to create PR.
        Assert.Empty(cli.Calls);
    }

    [Fact]
    public async Task Upload_failure_blocks_pr_creation_and_retry_resumes_at_upload_step()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.GitAsync("switch", "-c", "feature/images");
        repo.Write("img-change.txt", "ok\n");
        await repo.GitAsync("add", "img-change.txt");
        await repo.GitAsync("commit", "-m", "work");
        await repo.GitAsync("push", "-u", "origin", "feature/images");

        await repo.GitAsync("config", $"url.{repo.RemotePath.Replace('\\', '/')}.insteadOf", "https://github.com/owner/repo.git");
        await repo.GitAsync("remote", "set-url", "origin", "https://github.com/owner/repo.git");

        var evRoot = Path.Combine(Path.GetTempPath(), "ks-ev-flow-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(evRoot, "ticket", "run-1"));
        var evRel = Path.Combine("ticket", "run-1", "qa-shot.png");
        await File.WriteAllBytesAsync(Path.Combine(evRoot, evRel), TinyPng);

        try
        {
            await using var db = await TestDb.CreateAsync();
            await db.Db.WriteAsync((c, tx) => c.ExecuteAsync("""
                INSERT INTO tickets (id,project_id,issue_key,title,last_activity_at,created_at)
                VALUES ('ticket','project','KS-10','Add pull request view',0,0)
                """, transaction: tx));

            var git = new GitService(new SecretRedactor());
            var tickets = new FakeCheckoutTickets();
            var cli = new FakeRemoteCli();
            var registry = new PullRequestProviderRegistry([new GitHubCli(cli), new GitLabProvider(cli)]);
            using var signal = new OutboxSignal();
            using var tracker = new PullRequestTracker(db.Db, registry, signal, NullLogger<PullRequestTracker>.Instance);
            var evidence = new PullRequestEvidence(
                [new FakeEvidenceSource("qa", "ticket", "run-1", "ev-1", evRel)],
                new FakeEvidenceStore(evRoot));
            var flow = new PullRequestFlowService(git, tickets, cli, registry, tracker, evidence);
            var project = new ProjectDto("project", "Repo", repo.Path, "main", false, 0, null, "main");
            var checkout = (await new CheckoutService(git, new WorktreeService(git), new GitDiffService(), tickets).ListAsync(project, default)).Single();

            var req = new PullRequestFlowRequest(
                checkout.Id,
                null,
                "KS-10: With image",
                "Body text",
                "main",
                false,
                [new PullRequestImageInput("qa-shot.png", "QA screenshot", EvidenceId: "ev-1")]);

            // Attempt 1: upload fails on ref check (500). PR must NOT be created!
            cli.Responses.Enqueue(new RemoteCliResult(1, "", "500 Internal Server Error"));
            var failed = await RunFlowAsync(flow, project, checkout, req);
            Assert.Equal("failed", failed.Last.Status);
            Assert.Equal(PullRequestSteps.Upload, failed.Last.Step);
            Assert.Equal("image_upload_failed", failed.Last.ErrorCode);
            Assert.Null(failed.Last.Snapshot);
            Assert.Single(cli.Calls);

            // Attempt 2: Retry starting from upload -> uploads to kanbanshift-assets and creates PR!
            cli.Calls.Clear();
            cli.Responses.Enqueue(new RemoteCliResult(1, "", "HTTP 404: Not Found"));
            cli.Responses.Enqueue(new RemoteCliResult(0, """{"sha":"b1"}""", ""));
            cli.Responses.Enqueue(new RemoteCliResult(0, """{"sha":"t1"}""", ""));
            cli.Responses.Enqueue(new RemoteCliResult(0, """{"sha":"c1"}""", ""));
            cli.Responses.Enqueue(new RemoteCliResult(0, """{"ref":"refs/heads/kanbanshift-assets"}""", ""));
            cli.Responses.Enqueue(new RemoteCliResult(0, """{"number":77}""", ""));
            cli.Responses.Enqueue(new RemoteCliResult(0, """
                {"number":77,"url":"https://github.com/owner/repo/pull/77","title":"KS-10: With image","body":"Body text\n\n![QA screenshot](https://github.com/owner/repo/blob/c1/images/KS-10/img.png?raw=true)","state":"OPEN","isDraft":false,"headRefOid":"abc","statusCheckRollup":[]}
                """, ""));

            var retried = await RunFlowAsync(flow, project, checkout, req, PullRequestSteps.Upload);

            Assert.Equal((PullRequestSteps.Create, "done"), (retried.Last.Step, retried.Last.Status));
            Assert.Equal(77, retried.Last.Snapshot!.Number);
            Assert.Single(retried.Steps[PullRequestSteps.Upload].UploadedImages!);
            Assert.Contains("![QA screenshot](https://github.com/owner/repo/blob/c1/", cli.Calls[5].Stdin!);
            // Local worktree branch stayed untouched on feature/images.
            Assert.Equal("feature/images", (await git.GetStatusAsync(repo.Path)).Branch);
        }
        finally
        {
            if (Directory.Exists(evRoot))
            {
                Directory.Delete(evRoot, true);
            }
        }
    }
}
