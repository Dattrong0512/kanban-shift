using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Modules.Git;
using Microsoft.Extensions.Logging.Abstractions;

namespace KanbanShift.Tests;

public class PullRequestTests
{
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

    private static readonly byte[] TinyPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D];
    private static readonly byte[] TinyJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];
    private static readonly byte[] TinyGif = [(byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a', 0x01, 0x00];
    private static readonly byte[] TinyWebp = [(byte)'R', (byte)'I', (byte)'F', (byte)'F', 0x10, 0x00, 0x00, 0x00, (byte)'W', (byte)'E', (byte)'B', (byte)'P'];

    [Theory]
    [InlineData("git@github.com:owner/repo.git")]
    [InlineData("https://github.com/owner/repo")]
    [InlineData("ssh://git@github.com/owner/repo.git")]
    public void Github_remote_maps_to_repository(string url) => Assert.Equal("owner/repo", GitHubCli.Repository(url));

    [Theory]
    [InlineData("https://github.com.example/owner/repo")]
    [InlineData("https://example.test/owner/repo")]
    [InlineData("https://password@github.com/owner/repo")]
    public void Refuses_unsupported_remotes(string url) =>
        Assert.Throws<GitOperationException>(() => GitHubCli.Repository(url));

    [Theory]
    [InlineData("https://github.com/owner/repo.git", "github", "github.com", "owner/repo")]
    [InlineData("git@gitlab.com:group/sub/app.git", "gitlab", "gitlab.com", "group/sub/app")]
    [InlineData("https://gitlab.company.internal/team/service", "gitlab", "gitlab.company.internal", "team/service")]
    [InlineData("ssh://git@gitlab.corp.local:2222/org/api.git", "gitlab", "gitlab.corp.local", "org/api")]
    public async Task Resolves_github_and_gitlab_remotes_without_probing_cli(string url, string provider, string host, string repo)
    {
        var cli = new FakeRemoteCli();
        var remote = await PullRequestRemote.ResolveAsync(url, cli, default);
        Assert.Equal(provider, remote.Provider);
        Assert.Equal(host, remote.Host);
        Assert.Equal(repo, remote.Repository);
        Assert.Empty(cli.Calls);
    }

    [Fact]
    public async Task Resolves_self_hosted_gitlab_via_glab_auth_status()
    {
        var cli = new FakeRemoteCli();
        cli.Responses.Enqueue(new RemoteCliResult(0, "Logged in to code.corp.internal", ""));
        var remote = await PullRequestRemote.ResolveAsync("https://code.corp.internal/platform/web.git", cli, default);
        Assert.Equal("gitlab", remote.Provider);
        Assert.Equal("code.corp.internal", remote.Host);
        Assert.Equal("platform/web", remote.Repository);
        var call = Assert.Single(cli.Calls);
        Assert.Equal("glab", call.Cli);
        Assert.Equal(["auth", "status", "--hostname", "code.corp.internal"], call.Args);
    }

    [Fact]
    public async Task Rejects_unknown_host_when_glab_does_not_know_it()
    {
        var cli = new FakeRemoteCli();
        cli.Responses.Enqueue(new RemoteCliResult(1, "", "not logged in"));
        var ex = await Assert.ThrowsAsync<GitOperationException>(() =>
            PullRequestRemote.ResolveAsync("https://code.unknown.example/team/repo", cli, default));
        Assert.Equal("unsupported_remote", ex.Code);
        Assert.Contains("glab auth login --hostname code.unknown.example", ex.Message);
    }

    [Theory]
    [InlineData("https://github.com/owner/repo/actions/runs/1", "github.com", true)]
    [InlineData("http://github.com/owner/repo", "github.com", false)]
    [InlineData("https://evil.example/owner/repo", "github.com", false)]
    [InlineData("javascript:alert(1)", "github.com", false)]
    public void Safe_provider_url_allows_only_https_on_known_host(string raw, string host, bool allowed)
    {
        var result = PullRequestRemote.SafeProviderUrl(raw, host);
        if (allowed)
        {
            Assert.Equal(raw, result);
        }
        else
        {
            Assert.Null(result);
        }
    }

    [Theory]
    [InlineData("rate limit reached", 1, "rate limit")]
    [InlineData("", 4, "gh auth login")]
    [InlineData("network unreachable", 1, "connectivity")]
    public void Github_cli_errors_have_actionable_redacted_messages(string stderr, int code, string expected) =>
        Assert.Contains(expected, GitHubCli.Error(stderr, code));

    [Theory]
    [InlineData("gitlab.company.internal", "401 Unauthorized", 1, "glab auth login --hostname gitlab.company.internal")]
    [InlineData("gitlab.com", "429 Too Many Requests", 1, "rate limit")]
    [InlineData("gitlab.com", "timeout", 1, "connectivity")]
    public void Gitlab_cli_errors_have_actionable_redacted_messages(string host, string stderr, int code, string expected) =>
        Assert.Contains(expected, GitLabProvider.FormatError(host, stderr, code));

    [Fact]
    public void Old_stored_snapshots_still_deserialize_with_defaults()
    {
        const string legacyJson = """
            {"Repository":"owner/repo","Branch":"feat/old","Number":9,"Url":"https://github.com/owner/repo/pull/9","State":"Open","Review":"Approved","Head":"abc","Checks":"Failed","Failed":[{"Name":"ci","Url":"https://github.com/owner/repo/runs/1"}],"Error":null}
            """;

        var snapshot = PullRequestTracker.Deserialize(legacyJson);
        Assert.Equal("github", snapshot.Provider);
        Assert.Equal("github.com", snapshot.Host);
        Assert.Equal("owner/repo", snapshot.Repository);
        Assert.Equal(9, snapshot.Number);
        Assert.Equal("Failed", snapshot.Checks);
        Assert.Single(snapshot.Failed!);
        Assert.Empty(snapshot.CheckRuns);
        Assert.Empty(snapshot.Labels);
        Assert.Empty(snapshot.Reviewers);
    }

    [Fact]
    public async Task Parses_full_github_pull_request_and_filters_untrusted_links()
    {
        var cli = new FakeRemoteCli();
        var remote = new RemoteTarget("github", "github.com", "owner/repo");
        cli.Responses.Enqueue(new RemoteCliResult(0, """[{"state":"open","number":42}]""", ""));
        cli.Responses.Enqueue(new RemoteCliResult(0, """
            {
              "number": 42,
              "url": "https://github.com/owner/repo/pull/42",
              "title": "KS-10: Add PR view",
              "body": "## Summary\nLooks good",
              "state": "OPEN",
              "isDraft": false,
              "author": {"login": "alice"},
              "headRefName": "feature/pr-view",
              "baseRefName": "main",
              "headRefOid": "deadbeef1234",
              "createdAt": "2026-12-20T10:00:00Z",
              "updatedAt": "2026-12-20T11:00:00Z",
              "additions": 120,
              "deletions": 15,
              "changedFiles": 6,
              "labels": [{"name": "frontend"}, {"name": "git"}],
              "assignees": [{"login": "alice"}],
              "reviews": [{"author": {"login": "bob", "name": "Bob"}, "state": "APPROVED"}],
              "reviewRequests": [{"login": "carol", "name": "Carol"}],
              "reviewDecision": "APPROVED",
              "mergeable": "CONFLICTING",
              "commits": [{"oid": "1234567890abcdef", "messageHeadline": "Add view", "authors": [{"login": "alice"}], "committedDate": "2026-12-20T10:15:00Z"}],
              "statusCheckRollup": [
                {"name": "lint", "workflowName": "CI", "status": "COMPLETED", "conclusion": "SUCCESS", "startedAt": "2026-12-20T10:20:00Z", "completedAt": "2026-12-20T10:21:00Z", "detailsUrl": "https://github.com/owner/repo/runs/10"},
                {"name": "unit-tests", "workflowName": "CI", "status": "COMPLETED", "conclusion": "FAILURE", "startedAt": "2026-12-20T10:20:00Z", "completedAt": "2026-12-20T10:22:30Z", "detailsUrl": "https://github.com/owner/repo/runs/11"},
                {"name": "foreign-link", "status": "COMPLETED", "conclusion": "FAILURE", "detailsUrl": "https://untrusted.example/log"}
              ]
            }
            """, ""));

        var gh = new GitHubCli(cli);
        var snapshot = await gh.FetchAsync(remote, new PullSnapshot("owner/repo", "feature/pr-view"), default);

        Assert.Equal("github", snapshot.Provider);
        Assert.Equal(42, snapshot.Number);
        Assert.Equal("KS-10: Add PR view", snapshot.Title);
        Assert.Equal("alice", snapshot.Author);
        Assert.Equal("main", snapshot.TargetBranch);
        Assert.Equal(120, snapshot.Additions);
        Assert.Equal(15, snapshot.Deletions);
        Assert.Equal(6, snapshot.ChangedFiles);
        Assert.Equal(["frontend", "git"], snapshot.Labels);
        Assert.Equal(["alice"], snapshot.Assignees);
        Assert.True(snapshot.HasConflicts);
        Assert.Equal("Conflicting", snapshot.Mergeable);
        Assert.Equal(2, snapshot.Reviewers.Length);
        Assert.Contains(snapshot.Reviewers, r => r.Login == "bob" && r.State == "Approved");
        Assert.Contains(snapshot.Reviewers, r => r.Login == "carol" && r.State == "Pending");
        Assert.Single(snapshot.Commits);
        Assert.Equal("Failed", snapshot.Checks);
        Assert.Equal("Failed", snapshot.CheckRuns[0].Status);
        Assert.Equal("https://github.com/owner/repo/runs/11", snapshot.CheckRuns.Single(c => c.Name == "unit-tests").Url);
        Assert.Null(snapshot.CheckRuns.Single(c => c.Name == "foreign-link").Url);
    }

    [Fact]
    public async Task Parses_full_gitlab_merge_request_with_stages_and_approvals()
    {
        var cli = new FakeRemoteCli();
        var remote = new RemoteTarget("gitlab", "gitlab.corp.test", "team/sub/app");
        cli.Responses.Enqueue(new RemoteCliResult(0, """[{"iid":17,"state":"opened"}]""", ""));
        cli.Responses.Enqueue(new RemoteCliResult(0, """
            {
              "iid": 17,
              "web_url": "https://gitlab.corp.test/team/sub/app/-/merge_requests/17",
              "title": "Draft: KS-22: GitLab support",
              "description": "MR body",
              "state": "opened",
              "draft": true,
              "author": {"username": "dana"},
              "source_branch": "feature/gl",
              "target_branch": "main",
              "sha": "cafebabe",
              "created_at": "2026-12-20T09:00:00Z",
              "updated_at": "2026-12-20T09:30:00Z",
              "labels": ["backend"],
              "assignees": [{"username": "dana"}],
              "reviewers": [{"username": "erin", "name": "Erin"}],
              "has_conflicts": false,
              "detailed_merge_status": "mergeable",
              "changes_count": "4",
              "head_pipeline": {"id": 901, "status": "failed", "web_url": "https://gitlab.corp.test/team/sub/app/-/pipelines/901"}
            }
            """, ""));
        cli.Responses.Enqueue(new RemoteCliResult(0, """{"approved":true,"approved_by":[{"user":{"username":"erin"}}]}""", ""));
        cli.Responses.Enqueue(new RemoteCliResult(0, """[{"id":"abcdef123456","short_id":"abcdef1","title":"Add glab","author_name":"Dana","committed_date":"2026-12-20T09:10:00Z","web_url":"https://gitlab.corp.test/team/sub/app/-/commit/abcdef123456"}]""", ""));
        cli.Responses.Enqueue(new RemoteCliResult(0, """
            [
              {"name":"build","stage":"build","status":"success","started_at":"2026-12-20T09:11:00Z","finished_at":"2026-12-20T09:12:00Z","web_url":"https://gitlab.corp.test/team/sub/app/-/jobs/1"},
              {"name":"e2e","stage":"test","status":"failed","started_at":"2026-12-20T09:12:00Z","finished_at":"2026-12-20T09:14:00Z","web_url":"https://gitlab.corp.test/team/sub/app/-/jobs/2"}
            ]
            """, ""));

        var gl = new GitLabProvider(cli);
        var snapshot = await gl.FetchAsync(remote, new PullSnapshot("team/sub/app", "feature/gl"), default);

        Assert.Equal("gitlab", snapshot.Provider);
        Assert.Equal("gitlab.corp.test", snapshot.Host);
        Assert.Equal(17, snapshot.Number);
        Assert.Equal("Draft", snapshot.State);
        Assert.Equal("Approved", snapshot.Review);
        Assert.Equal(4, snapshot.ChangedFiles);
        Assert.Equal("Mergeable", snapshot.Mergeable);
        Assert.False(snapshot.HasConflicts);
        Assert.Equal("Failed", snapshot.Checks);
        Assert.Equal("e2e", snapshot.CheckRuns[0].Name);
        Assert.Equal("test", snapshot.CheckRuns[0].Workflow);
        Assert.Equal("https://gitlab.corp.test/team/sub/app/-/pipelines/901", snapshot.PipelineUrl);
        Assert.All(cli.Calls, c => Assert.Equal("glab", c.Cli));
        Assert.Contains("projects/team%2Fsub%2Fapp/merge_requests/17", cli.Calls[1].Args);
    }

    [Fact]
    public void Validates_images_by_magic_bytes_size_and_count()
    {
        Assert.Equal(".png", PullRequestImages.Validate(TinyPng, "shot.bin", "My [shot]").Extension);
        Assert.Equal(".jpg", PullRequestImages.Validate(TinyJpeg, "photo.unknown", null).Extension);
        Assert.Equal(".gif", PullRequestImages.Validate(TinyGif, "anim", null).Extension);
        Assert.Equal(".webp", PullRequestImages.Validate(TinyWebp, "pic", null).Extension);

        // Escapes brackets in alt text so Markdown links cannot be broken.
        Assert.Equal(@"My \[shot\]", PullRequestImages.Validate(TinyPng, "shot.png", "My [shot]\n").Alt);

        // Spoofed extension is rejected.
        var bad = Assert.Throws<GitOperationException>(() => PullRequestImages.Validate("<svg></svg>"u8.ToArray(), "fake.png", "fake"));
        Assert.Equal("invalid_image", bad.Code);

        // Over 10 MB is rejected.
        var huge = new byte[PullRequestImages.MaxImageBytes + 1];
        TinyPng.CopyTo(huge, 0);
        var tooLarge = Assert.Throws<GitOperationException>(() => PullRequestImages.Validate(huge, "huge.png", "huge"));
        Assert.Equal("image_too_large", tooLarge.Code);

        // Over 10 images is rejected.
        var tooMany = Assert.Throws<GitOperationException>(() => PullRequestImages.ValidateCount(11));
        Assert.Equal("too_many_images", tooMany.Code);
    }

    [Fact]
    public async Task Github_uploads_images_to_orphan_asset_branch_and_updates_when_branch_exists()
    {
        var cli = new FakeRemoteCli();
        var remote = new RemoteTarget("github", "github.com", "owner/repo");
        var gh = new GitHubCli(cli);

        // Without images, nothing is called.
        Assert.Empty(await gh.UploadImagesAsync(remote, [], "KS-1", default));
        Assert.Empty(cli.Calls);

        // First upload: branch does not exist -> creates orphan commit (parents: []) and POSTs ref.
        cli.Responses.Enqueue(new RemoteCliResult(1, "", "HTTP 404: Not Found"));
        cli.Responses.Enqueue(new RemoteCliResult(0, """{"sha":"blob1"}""", ""));
        cli.Responses.Enqueue(new RemoteCliResult(0, """{"sha":"tree1"}""", ""));
        cli.Responses.Enqueue(new RemoteCliResult(0, """{"sha":"commit1"}""", ""));
        cli.Responses.Enqueue(new RemoteCliResult(0, """{"ref":"refs/heads/kanbanshift-assets"}""", ""));

        var image = PullRequestImages.Validate(TinyPng, "qa-home.png", "Home screen");
        var uploaded = await gh.UploadImagesAsync(remote, [image], "KS-5", default);
        var item = Assert.Single(uploaded);
        Assert.StartsWith("https://github.com/owner/repo/blob/commit1/images/KS-5/", item.Url, StringComparison.Ordinal);
        Assert.EndsWith("?raw=true", item.Url, StringComparison.Ordinal);
        Assert.Equal($"![Home screen]({item.Url})", item.Markdown);

        using var commitPayload = JsonDocument.Parse(cli.Calls[3].Stdin!);
        Assert.Empty(commitPayload.RootElement.GetProperty("parents").EnumerateArray());
        Assert.Contains("repos/owner/repo/git/refs", cli.Calls[4].Args);

        // Second upload: branch exists -> fetches commit tree, attaches parent, PATCHes ref with force: false.
        cli.Calls.Clear();
        cli.Responses.Enqueue(new RemoteCliResult(0, """{"object":{"sha":"commit1"}}""", ""));
        cli.Responses.Enqueue(new RemoteCliResult(0, """{"tree":{"sha":"tree1"}}""", ""));
        cli.Responses.Enqueue(new RemoteCliResult(0, """{"sha":"blob2"}""", ""));
        cli.Responses.Enqueue(new RemoteCliResult(0, """{"sha":"tree2"}""", ""));
        cli.Responses.Enqueue(new RemoteCliResult(0, """{"sha":"commit2"}""", ""));
        cli.Responses.Enqueue(new RemoteCliResult(0, """{"ref":"refs/heads/kanbanshift-assets"}""", ""));

        var second = await gh.UploadImagesAsync(remote, [image], "KS-5", default);
        Assert.Contains("/blob/commit2/", second[0].Url);
        using var patchPayload = JsonDocument.Parse(cli.Calls[5].Stdin!);
        Assert.False(patchPayload.RootElement.GetProperty("force").GetBoolean());
        Assert.Contains("PATCH", cli.Calls[5].Args);
    }

    [Fact]
    public async Task Gitlab_uploads_images_through_project_uploads_api()
    {
        var cli = new FakeRemoteCli();
        var remote = new RemoteTarget("gitlab", "gitlab.com", "group/project");
        var gl = new GitLabProvider(cli);

        cli.Responses.Enqueue(new RemoteCliResult(0, """{"alt":"login","url":"/uploads/abc123/login.png","markdown":"![login](/uploads/abc123/login.png)"}""", ""));
        var image = PullRequestImages.Validate(TinyPng, "login.png", "Login page");
        var uploaded = await gl.UploadImagesAsync(remote, [image], "KS-8", default);

        var item = Assert.Single(uploaded);
        Assert.Equal("![Login page](/uploads/abc123/login.png)", item.Markdown);
        Assert.Equal("https://gitlab.com/group/project/uploads/abc123/login.png", item.Url);
        var call = Assert.Single(cli.Calls);
        Assert.Equal("glab", call.Cli);
        Assert.Contains("--form", call.Args);
        Assert.Contains("projects/group%2Fproject/uploads", call.Args);
    }

    [Fact]
    public async Task Tracker_polls_every_20s_while_running_and_backs_off_on_errors()
    {
        await using var test = await TestDb.CreateAsync();
        await test.Db.WriteAsync((c, tx) => c.ExecuteAsync("""
            INSERT INTO tickets (id,project_id,issue_key,title,last_activity_at,created_at)
            VALUES ('ticket','project','KS-123','Title',0,0)
            """, transaction: tx));

        var cli = new FakeRemoteCli();
        var gh = new GitHubCli(cli);
        var gl = new GitLabProvider(cli);
        var registry = new PullRequestProviderRegistry([gh, gl]);
        using var signal = new OutboxSignal();
        using var tracker = new PullRequestTracker(test.Db, registry, signal, NullLogger<PullRequestTracker>.Instance);

        var remote = new RemoteTarget("github", "github.com", "owner/repo");

        // Running check -> next_poll ~ 20 seconds.
        cli.Responses.Enqueue(new RemoteCliResult(0, """[{"state":"open","number":12}]""", ""));
        cli.Responses.Enqueue(new RemoteCliResult(0, """
            {"state":"OPEN","isDraft":false,"number":12,"headRefOid":"a","reviewDecision":"REVIEW_REQUIRED",
             "statusCheckRollup":[{"name":"build","status":"IN_PROGRESS","detailsUrl":"https://github.com/owner/repo/runs/1"}]}
            """, ""));
        var beforeRunning = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var first = await tracker.RefreshAsync("ticket", "project", "feature/test", remote, false, "Title", "main", false, default);
        Assert.Equal("Running", first!.Checks);

        using (var read = await test.Db.OpenReadAsync())
        {
            var nextPoll = await read.ExecuteScalarAsync<long>("SELECT next_poll FROM ticket_pull_requests");
            Assert.InRange(nextPoll - beforeRunning, 15_000, 26_000);
        }

        // Scheduled refresh before due time is skipped.
        Assert.Null(await tracker.RefreshAsync("ticket", "project", "feature/test", remote, false, "Title", "main", true, default));

        // Failure backs off beyond 90 seconds.
        cli.Responses.Enqueue(new RemoteCliResult(1, "", "offline"));
        var offline = await tracker.RefreshAsync("ticket", "project", "feature/test", remote, false, "Title", "main", false, default);
        Assert.NotNull(offline!.Error);
        using (var read = await test.Db.OpenReadAsync())
        {
            Assert.True(await read.ExecuteScalarAsync<long>("SELECT next_poll FROM ticket_pull_requests") >
                DateTimeOffset.UtcNow.AddSeconds(90).ToUnixTimeMilliseconds());
        }

        // Merged PR stops polling (next_poll IS NULL).
        cli.Responses.Enqueue(new RemoteCliResult(0, """
            {"state":"MERGED","isDraft":false,"number":12,"headRefOid":"b","reviewDecision":"APPROVED","statusCheckRollup":[]}
            """, ""));
        var merged = await tracker.RefreshAsync("ticket", "project", "feature/test", remote, false, "Title", "main", false, default);
        Assert.Equal("Merged", merged!.State);
        using (var read = await test.Db.OpenReadAsync())
        {
            Assert.Null(await read.ExecuteScalarAsync<long?>("SELECT next_poll FROM ticket_pull_requests"));
        }
    }
}
