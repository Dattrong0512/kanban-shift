using System.Text;
using System.Text.Json;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Git;

namespace KanbanShift.Tests;

public sealed class PullRequestOperationsTests
{
    private const string Head = "1111111111111111111111111111111111111111";
    private const string OldHead = "2222222222222222222222222222222222222222";

    private static readonly RemoteTarget GitHub = new("github", "github.com", "owner/repo");
    private static readonly RemoteTarget GitLab = new("gitlab", "gitlab.example.com", "group/subgroup/repo");

    [Fact]
    public async Task GitHubMergesThroughRestWithTheExpectedSha()
    {
        var cli = new FakeRemoteCli();
        cli.Ok(GitHubFacts());
        cli.Ok("""{"merged":true}""");

        await new GitHubOperations(cli, new SecretRedactor()).MergeAsync(GitHub, 7, "squash", Head, TestContext.Current.CancellationToken);

        Assert.Equal(["api", "graphql", "--hostname", "github.com", "--input", "-"], cli.Calls[0].Args);
        var merge = cli.Calls[1];
        Assert.Contains("repos/owner/repo/pulls/7/merge", merge.Args);
        Assert.Contains("PUT", merge.Args);
        using var body = JsonDocument.Parse(Assert.IsType<string>(merge.Stdin));
        Assert.Equal(Head, body.RootElement.GetProperty("sha").GetString());
        Assert.Equal("squash", body.RootElement.GetProperty("merge_method").GetString());
    }

    [Fact]
    public async Task GitLabMergesThroughRestWithTheExpectedShaAndSquash()
    {
        var cli = new FakeRemoteCli();
        GitLabFacts(cli);
        cli.Ok("""{"state":"merged"}""");

        await new GitLabOperations(cli, new SecretRedactor()).MergeAsync(GitLab, 7, "squash", Head, TestContext.Current.CancellationToken);

        var merge = cli.Calls[^1];
        Assert.Equal("glab", merge.Cli);
        Assert.Contains("projects/group%2Fsubgroup%2Frepo/merge_requests/7/merge", merge.Args);
        Assert.Contains("PUT", merge.Args);
        Assert.Contains("gitlab.example.com", merge.Args);
        using var body = JsonDocument.Parse(Assert.IsType<string>(merge.Stdin));
        Assert.Equal(Head, body.RootElement.GetProperty("sha").GetString());
        Assert.True(body.RootElement.GetProperty("squash").GetBoolean());
    }

    [Fact]
    public async Task MergeReadsTheHeadAgainBeforeSendingAMutation()
    {
        var cli = new FakeRemoteCli();
        cli.Ok(GitHubFacts());
        cli.Ok(GitHubFacts(head: OldHead));
        var operations = new GitHubOperations(cli, new SecretRedactor());
        var ct = TestContext.Current.CancellationToken;

        var state = await operations.MergeStateAsync(GitHub, 7, ct);
        var error = await Assert.ThrowsAsync<GitOperationException>(() =>
            operations.MergeAsync(GitHub, 7, "merge", Assert.IsType<string>(state.Head), ct));

        Assert.Contains("head changed", error.Message);
        Assert.Equal(2, cli.Calls.Count);
        Assert.All(cli.Calls, call => Assert.Contains("graphql", call.Args));
    }

    [Theory]
    [InlineData("gh: Conflict (HTTP 409)")]
    [InlineData("Head branch was modified")]
    public async Task ProviderHeadMismatchHasTheSameMessageAsALocalMismatch(string stderr)
    {
        var cli = new FakeRemoteCli();
        cli.Ok(GitHubFacts());
        cli.Fail(stderr);
        var ct = TestContext.Current.CancellationToken;

        var error = await Assert.ThrowsAsync<GitOperationException>(() =>
            new GitHubOperations(cli, new SecretRedactor()).MergeAsync(GitHub, 7, "merge", Head, ct));

        Assert.Contains("head changed", error.Message);
        Assert.Equal(2, cli.Calls.Count);
    }

    [Fact]
    public async Task GitHubMergeQueueBlocksTheRestMerge()
    {
        var cli = new FakeRemoteCli();
        cli.Ok(GitHubFacts(queue: true));
        var ct = TestContext.Current.CancellationToken;

        var error = await Assert.ThrowsAsync<GitOperationException>(() =>
            new GitHubOperations(cli, new SecretRedactor()).MergeAsync(GitHub, 7, "merge", Head, ct));

        Assert.Equal("This branch uses a merge queue. Merge it on GitHub.", error.Message);
        Assert.Single(cli.Calls);
    }

    [Fact]
    public async Task GitLabMergeTrainBlocksTheRestMerge()
    {
        var cli = new FakeRemoteCli();
        GitLabFacts(cli, train: true);

        var state = await new GitLabOperations(cli, new SecretRedactor()).MergeStateAsync(GitLab, 7, TestContext.Current.CancellationToken);

        Assert.False(state.CanMerge);
        Assert.Contains(state.Requirements, requirement => requirement is { Key: "mergeQueue", State: "unmet" });
    }

    [Fact]
    public async Task MergeRejectsAMethodTheRepositoryDisallows()
    {
        var cli = new FakeRemoteCli();
        cli.Ok(GitHubFacts());
        var ct = TestContext.Current.CancellationToken;

        var error = await Assert.ThrowsAsync<GitOperationException>(() =>
            new GitHubOperations(cli, new SecretRedactor()).MergeAsync(GitHub, 7, "rebase", Head, ct));

        Assert.Contains("does not allow the selected merge method", error.Message);
        Assert.Single(cli.Calls);
    }

    [Fact]
    public async Task UnreadableProtectionDoesNotSilentlyRemoveRequirements()
    {
        var cli = new FakeRemoteCli();
        cli.Ok(GitHubFacts(readable: false));

        var state = await new GitHubOperations(cli, new SecretRedactor()).MergeStateAsync(GitHub, 7, TestContext.Current.CancellationToken);

        Assert.False(state.CanMerge);
        Assert.Contains(state.Requirements, requirement => requirement is { Key: "checks", State: "met" });
        Assert.Contains(state.Requirements, requirement => requirement is { Key: "approvals", State: "unknown" });
        Assert.Contains(state.Requirements, requirement => requirement is { Key: "threads", State: "unknown" });
        Assert.Contains(state.Requirements, requirement => requirement is { Key: "upToDate", State: "unknown" });
    }

    [Theory]
    [InlineData("APPROVED", OldHead)]
    [InlineData("DISMISSED", Head)]
    public async Task GitHubDoesNotCountAnOldOrDismissedApproval(string reviewState, string reviewHead)
    {
        var cli = new FakeRemoteCli();
        cli.Ok(GitHubFacts(requiredApprovals: 1, reviewState: reviewState, reviewHead: reviewHead));

        var state = await new GitHubOperations(cli, new SecretRedactor()).MergeStateAsync(GitHub, 7, TestContext.Current.CancellationToken);

        Assert.False(state.CanMerge);
        Assert.Contains(state.Requirements, requirement => requirement is { Key: "approvals", State: "unmet" });
    }

    [Fact]
    public async Task GitLabDoesNotCountAnApprovalWithoutCommitEvidence()
    {
        var cli = new FakeRemoteCli();
        GitLabFacts(cli, approvals: """{"rules":[{"approvals_required":1,"approved":true,"approved_by":[{"id":42}]}]}""");

        var state = await new GitLabOperations(cli, new SecretRedactor()).MergeStateAsync(GitLab, 7, TestContext.Current.CancellationToken);

        Assert.False(state.CanMerge);
        Assert.Contains(state.Requirements, requirement => requirement is { Key: "approvals", State: "unknown" });
    }

    [Fact]
    public async Task GitHubContinuesChecksAndThreadsWithSeparateCursors()
    {
        var cli = new FakeRemoteCli();
        cli.Ok(GitHubFacts(checkCursor: "checks-next", threadCursor: "threads-next", requireCheck: true));
        cli.Ok(GitHubFacts(includeCheck: true, requireCheck: true));

        var state = await new GitHubOperations(cli, new SecretRedactor()).MergeStateAsync(GitHub, 7, TestContext.Current.CancellationToken);

        Assert.True(state.CanMerge);
        Assert.Equal(2, cli.Calls.Count);
        using var body = JsonDocument.Parse(Assert.IsType<string>(cli.Calls[1].Stdin));
        var variables = body.RootElement.GetProperty("variables");
        Assert.Equal("checks-next", variables.GetProperty("checkCursor").GetString());
        Assert.Equal("threads-next", variables.GetProperty("threadCursor").GetString());
    }

    [Fact]
    public async Task GitHubStopsPagingAtTenAndReportsUnknownChecksAndThreads()
    {
        var cli = new FakeRemoteCli();
        for (var page = 0; page < 10; page++)
        {
            cli.Ok(GitHubFacts(checkCursor: $"checks-{page}", threadCursor: $"threads-{page}"));
        }

        var state = await new GitHubOperations(cli, new SecretRedactor()).MergeStateAsync(GitHub, 7, TestContext.Current.CancellationToken);

        Assert.False(state.CanMerge);
        Assert.Contains(state.Requirements, requirement => requirement is { Key: "checks", State: "unknown" });
        Assert.Contains(state.Requirements, requirement => requirement is { Key: "threads", State: "unknown" });
        Assert.Equal(10, cli.Calls.Count);
    }

    [Theory]
    [InlineData("github", "repos/owner/repo/actions/jobs/123/logs")]
    [InlineData("gitlab", "projects/group%2Fsubgroup%2Frepo/jobs/123/trace")]
    public async Task JobLogsKeepTheTailAndRedactSecrets(string provider, string endpoint)
    {
        const string token = "ghp_abcdefghijklmnopqrstuvwxyz0123456789";
        var cli = new FakeRemoteCli();
        cli.Ok("drop this\n" + new string('x', 210 * 1024) + $"\n\u001B[31m2026-01-01T00:00:00.000Z {token}\u001B[0m\nkeep this");
        cli.Ok("""{"name":"build"}""");
        IPullRequestOperations operations = provider == "github" ? new GitHubOperations(cli, new SecretRedactor()) : new GitLabOperations(cli, new SecretRedactor());
        var remote = provider == "github" ? GitHub : GitLab;

        var log = await operations.CheckLogAsync(remote, 7, "123", TestContext.Current.CancellationToken);

        Assert.Equal("build", log.Name);
        Assert.True(log.Truncated);
        Assert.True(Encoding.UTF8.GetByteCount(log.Text) <= 200 * 1024);
        Assert.DoesNotContain("drop this", log.Text);
        Assert.DoesNotContain(token, log.Text);
        Assert.DoesNotContain("2026-01-01T", log.Text);
        Assert.DoesNotContain("\u001B", log.Text, StringComparison.Ordinal);
        Assert.EndsWith("keep this", log.Text);
        Assert.Contains(endpoint, cli.Calls[0].Args);
    }

    [Fact]
    public async Task ACheckWithoutAJobIdHasNoLog()
    {
        var cli = new FakeRemoteCli();
        var ct = TestContext.Current.CancellationToken;

        var error = await Assert.ThrowsAsync<GitOperationException>(() =>
            new GitHubOperations(cli, new SecretRedactor()).CheckLogAsync(GitHub, 7, "../123", ct));

        Assert.Equal("This check has no log here. Open it on the web.", error.Message);
        Assert.Empty(cli.Calls);
    }

    [Fact]
    public async Task GitHubRerunsOnlyFailedRunsFromTheCurrentHead()
    {
        var cli = new FakeRemoteCli();
        cli.Ok($$$"""{"head":{"sha":"{{{Head}}}"}}""");
        cli.Ok($$"""
            {"workflow_runs":[
              {"id":21,"head_sha":"{{Head}}","conclusion":"failure"},
              {"id":22,"head_sha":"{{OldHead}}","conclusion":"failure"},
              {"id":23,"head_sha":"{{Head}}","conclusion":"success"}
            ]}
            """);
        cli.Ok("");

        await new GitHubOperations(cli, new SecretRedactor()).RerunFailedAsync(GitHub, 7, TestContext.Current.CancellationToken);

        Assert.Equal(3, cli.Calls.Count);
        Assert.Contains("repos/owner/repo/actions/runs/21/rerun-failed-jobs", cli.Calls[2].Args);
    }

    [Fact]
    public async Task GitLabRetriesTheCurrentPipeline()
    {
        var cli = new FakeRemoteCli();
        cli.Ok($$$"""{"sha":"{{{Head}}}","head_pipeline":{"id":12,"sha":"{{{Head}}}"}}""");
        cli.Ok("");

        await new GitLabOperations(cli, new SecretRedactor()).RerunFailedAsync(GitLab, 7, TestContext.Current.CancellationToken);

        Assert.Equal(2, cli.Calls.Count);
        Assert.Contains("projects/group%2Fsubgroup%2Frepo/pipelines/12/retry", cli.Calls[1].Args);
    }

    [Fact]
    public async Task DiscussionMutationsSendTheirBodiesThroughStdin()
    {
        var cli = new FakeRemoteCli();
        cli.Ok("""{"data":{"addPullRequestReviewThreadReply":{"comment":{"id":"comment"}}}}""");
        cli.Ok("""{"data":{"unresolveReviewThread":{"thread":{"id":"PRRT_test"}}}}""");
        cli.Ok("{}");
        cli.Ok("{}");
        var ct = TestContext.Current.CancellationToken;
        var github = new GitHubOperations(cli, new SecretRedactor());
        var gitlab = new GitLabOperations(cli, new SecretRedactor());

        await github.ReplyAsync(GitHub, 7, "PRRT_test", "A reply\nwith a second line", ct);
        await github.ResolveAsync(GitHub, 7, "PRRT_test", false, ct);
        await gitlab.ReplyAsync(GitLab, 7, "42abc", "A reply", ct);
        await gitlab.ResolveAsync(GitLab, 7, "42abc", true, ct);

        using var githubReply = JsonDocument.Parse(Assert.IsType<string>(cli.Calls[0].Stdin));
        Assert.Equal("A reply\nwith a second line", githubReply.RootElement.GetProperty("variables").GetProperty("body").GetString());
        using var githubResolve = JsonDocument.Parse(Assert.IsType<string>(cli.Calls[1].Stdin));
        Assert.Contains("unresolveReviewThread", Assert.IsType<string>(githubResolve.RootElement.GetProperty("query").GetString()));
        Assert.Contains("projects/group%2Fsubgroup%2Frepo/merge_requests/7/discussions/42abc/notes", cli.Calls[2].Args);
        using var gitlabResolve = JsonDocument.Parse(Assert.IsType<string>(cli.Calls[3].Stdin));
        Assert.True(gitlabResolve.RootElement.GetProperty("resolved").GetBoolean());
    }

    private static string GitHubFacts(
        string head = Head,
        bool queue = false,
        bool readable = true,
        int requiredApprovals = 0,
        string? reviewState = null,
        string? reviewHead = null,
        string? checkCursor = null,
        string? threadCursor = null,
        bool requireCheck = false,
        bool includeCheck = false)
    {
        return JsonSerializer.Serialize(new
        {
            data = new
            {
                repository = new
                {
                    viewerPermission = "WRITE",
                    mergeCommitAllowed = true,
                    squashMergeAllowed = true,
                    rebaseMergeAllowed = false,
                    pullRequest = new
                    {
                        url = "https://github.com/owner/repo/pull/7",
                        state = "OPEN",
                        headRefOid = head,
                        isDraft = false,
                        mergeable = "MERGEABLE",
                        mergeStateStatus = "CLEAN",
                        isInMergeQueue = false,
                        isMergeQueueEnabled = queue,
                        baseRef = readable ? new
                        {
                            branchProtectionRule = new
                            {
                                requiresStatusChecks = requireCheck,
                                requiredStatusChecks = requireCheck ? new[] { new { context = "build" } } : [],
                                requiresStrictStatusChecks = false,
                                requiresApprovingReviews = requiredApprovals > 0,
                                requiredApprovingReviewCount = requiredApprovals,
                                requiresConversationResolution = false,
                            },
                            rules = new { pageInfo = new { hasNextPage = false }, nodes = Array.Empty<object>() },
                        } : null,
                        latestOpinionatedReviews = new
                        {
                            pageInfo = new { hasNextPage = false },
                            nodes = reviewState is null ? [] : new[]
                            {
                                new { state = reviewState, author = new { login = "reviewer" }, commit = new { oid = reviewHead } },
                            },
                        },
                        commits = new
                        {
                            nodes = new[]
                            {
                                new
                                {
                                    commit = new
                                    {
                                        oid = head,
                                        statusCheckRollup = new
                                        {
                                            contexts = new
                                            {
                                                pageInfo = new { hasNextPage = checkCursor is not null, endCursor = checkCursor },
                                                nodes = includeCheck ? new[] { new { context = "build", state = "SUCCESS", isRequired = true } } : [],
                                            },
                                        },
                                    },
                                },
                            },
                        },
                        reviewThreads = new
                        {
                            pageInfo = new { hasNextPage = threadCursor is not null, endCursor = threadCursor },
                            nodes = Array.Empty<object>(),
                        },
                    },
                },
            },
        });
    }

    private static void GitLabFacts(FakeRemoteCli cli, bool train = false, string approvals = """{"rules":[]}""")
    {
        cli.Ok($$"""
            {
              "sha":"{{Head}}",
              "web_url":"https://gitlab.example.com/group/subgroup/repo/-/merge_requests/7",
              "state":"opened",
              "detailed_merge_status":"mergeable",
              "has_conflicts":false,
              "draft":false,
              "blocking_discussions_resolved":true,
              "head_pipeline":null,
              "user": {"can_merge":true}
            }
            """);
        cli.Ok(JsonSerializer.Serialize(new
        {
            merge_method = "merge",
            squash_option = "default_off",
            only_allow_merge_if_pipeline_succeeds = false,
            only_allow_merge_if_all_status_checks_passed = false,
            only_allow_merge_if_all_discussions_are_resolved = true,
            merge_trains_enabled = train,
        }));
        cli.Ok(approvals);
        cli.Ok("[]");
    }

    private sealed class FakeRemoteCli : IRemoteCliCommand
    {
        private readonly Queue<RemoteCliResult> _responses = new();

        public List<(string Cli, string[] Args, string? Stdin)> Calls { get; } = [];

        public void Ok(string stdout) => _responses.Enqueue(new RemoteCliResult(0, stdout, ""));

        public void Fail(string stderr) => _responses.Enqueue(new RemoteCliResult(1, "", stderr));

        public Task<RemoteCliResult> RunAsync(string cli, string[] args, string? stdin = null, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Assert.DoesNotContain(args, argument => argument is "--admin" or "--auto" or "--force");
            if (stdin is not null)
            {
                Assert.Contains("--input", args);
            }

            Calls.Add((cli, args, stdin));
            return Task.FromResult(_responses.Dequeue());
        }
    }
}
