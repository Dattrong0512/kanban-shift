using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Modules.Git;
using Microsoft.Extensions.Logging.Abstractions;

namespace KanbanShift.Tests;

public class PullRequestTests
{
    private sealed class FakeGh : IGitHubCommand
    {
        public List<string[]> Calls { get; } = [];
        public Queue<string> Responses { get; } = new();
        public Task<string> RunAsync(string[] args, CancellationToken ct)
        {
            Calls.Add(args);
            return Task.FromResult(Responses.Dequeue());
        }
    }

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
    [InlineData("rate limit reached", 1, "rate limit")]
    [InlineData("", 4, "gh auth login")]
    [InlineData("network unreachable", 1, "connectivity")]
    public void Cli_errors_have_actionable_redacted_messages(string stderr, int code, string expected) =>
        Assert.Contains(expected, GitHubCommand.Error(stderr, code));

    [Fact]
    public async Task Tracker_discovers_once_persists_latest_head_and_backs_off_after_failures()
    {
        await using var test = await TestDb.CreateAsync();
        await test.Db.WriteAsync((c, tx) => c.ExecuteAsync("""
            INSERT INTO tickets (id,project_id,issue_key,title,last_activity_at,created_at)
            VALUES ('ticket','project','KS-123','Title',0,0)
            """, transaction: tx));
        var gh = new FakeGh();
        using var signal = new OutboxSignal();
        using var tracker = new PullRequestTracker(test.Db, new GitHubCli(gh), signal, NullLogger<PullRequestTracker>.Instance);
        Task<PullSnapshot?> Refresh(bool create = false, bool scheduled = false) =>
            tracker.RefreshAsync("ticket", "project", "feature/test", "owner/repo", create, "Title", scheduled, default);

        gh.Responses.Enqueue("""[{"state":"open","number":12}]""");
        gh.Responses.Enqueue("""
            {"state":"OPEN","isDraft":true,"number":12,"headRefOid":"a","reviewDecision":"REVIEW_REQUIRED",
             "statusCheckRollup":[{"name":"unit","status":"COMPLETED","conclusion":"FAILURE","detailsUrl":"https://example.com/log"}]}
            """);
        var first = await Refresh(create: true);
        Assert.Equal("Draft", first!.State);
        Assert.Equal("Review Required", first.Review);
        Assert.Equal("Failed", first.Checks);
        Assert.Equal(new FailedCheck("unit", "https://example.com/log"), Assert.Single(first.Failed!));
        Assert.DoesNotContain(gh.Calls, args => args.Contains("create"));
        Assert.Null(await Refresh(scheduled: true));
        Assert.Equal(2, gh.Calls.Count);

        gh.Responses.Enqueue("""
            {"state":"OPEN","isDraft":false,"number":12,"headRefOid":"b","reviewDecision":"APPROVED",
             "statusCheckRollup":[{"context":"CI","state":"PENDING"}]}
            """);
        var next = await Refresh();
        Assert.Equal("Pending", next!.Checks);
        Assert.Empty(next.Failed!);
        Assert.Equal("b", next.Head);
        Assert.Equal("Approved", next.Review);
        Assert.Equal("Open", next.State);
        Assert.Equal("b", (await tracker.CachedAsync("ticket", "feature/test", default))!.Head);

        gh.Responses.Enqueue("offline");
        var offline = await Refresh();
        Assert.Equal("Unknown", offline!.Checks);
        Assert.NotNull(offline.Error);
        using var read = await test.Db.OpenReadAsync();
        Assert.True(await read.ExecuteScalarAsync<long>("SELECT next_poll FROM ticket_pull_requests") >
            DateTimeOffset.UtcNow.AddSeconds(90).ToUnixTimeMilliseconds());
        Assert.Equal(3, await read.ExecuteScalarAsync<int>("SELECT count(*) FROM events WHERE type='PullRequestChanged'"));
    }

    [Theory]
    [InlineData("COMPLETED", "CANCELLED", "Cancelled")]
    [InlineData("COMPLETED", "SUCCESS", "Passed")]
    [InlineData("IN_PROGRESS", "", "Running")]
    [InlineData("OTHER", "", "Unknown")]
    public async Task Creates_draft_only_after_empty_discovery_and_maps_check_state(string status, string conclusion, string expected)
    {
        var gh = new FakeGh();
        gh.Responses.Enqueue("[]");
        gh.Responses.Enqueue("https://github.com/o/r/pull/7");
        gh.Responses.Enqueue($$"""
            {"number":7,"state":"MERGED","headRefOid":"test","reviewDecision":"CHANGES_REQUESTED",
             "statusCheckRollup":[{"status":"{{status}}","conclusion":"{{conclusion}}"}]}
            """);
        var result = await new GitHubCli(gh).FetchAsync(new("o/r", "feature"), true, "Title", default);
        Assert.Contains("--draft", gh.Calls[1]);
        Assert.Contains("--head", gh.Calls[1]);
        Assert.Equal("Merged", result.State);
        Assert.Equal("Changes Requested", result.Review);
        Assert.Equal(expected, result.Checks);
    }
}
