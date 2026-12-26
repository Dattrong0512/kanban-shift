using System.Text.Json;
using KanbanShift.Infrastructure.Redaction;
using static KanbanShift.Modules.Git.PullRequestOperationData;

namespace KanbanShift.Modules.Git;

internal sealed class GitHubOperations(IRemoteCliCommand cli, SecretRedactor redactor) : IPullRequestOperations
{
    private const string Host = "github.com";
    private const int PageLimit = 10;

    private const string FactsQuery = """
        query($owner: String!, $repo: String!, $number: Int!, $checks: Boolean!,
              $threads: Boolean!, $checkCursor: String, $threadCursor: String) {
          repository(owner: $owner, name: $repo) {
            viewerPermission mergeCommitAllowed squashMergeAllowed rebaseMergeAllowed
            pullRequest(number: $number) {
              url state headRefOid isDraft mergeable mergeStateStatus reviewDecision
              isInMergeQueue isMergeQueueEnabled
              baseRef {
                branchProtectionRule {
                  requiresStatusChecks requiresStrictStatusChecks
                  requiredStatusChecks { context app { databaseId } }
                  requiresApprovingReviews requiredApprovingReviewCount requiresConversationResolution
                }
                rules(first: 100) {
                  pageInfo { hasNextPage }
                  nodes {
                    type
                    parameters {
                      ... on RequiredStatusChecksParameters {
                        strictRequiredStatusChecksPolicy
                        requiredStatusChecks { context integrationId }
                      }
                      ... on PullRequestParameters {
                        requiredApprovingReviewCount requiredReviewThreadResolution
                      }
                    }
                  }
                }
              }
              latestOpinionatedReviews(first: 100, writersOnly: true) {
                pageInfo { hasNextPage }
                nodes { author { login } state commit { oid } }
              }
              commits(last: 1) @include(if: $checks) {
                nodes {
                  commit {
                    oid
                    statusCheckRollup {
                      contexts(first: 100, after: $checkCursor) {
                        pageInfo { hasNextPage endCursor }
                        nodes {
                          ... on CheckRun {
                            name status conclusion isRequired(pullRequestNumber: $number)
                            checkSuite { app { databaseId } }
                          }
                          ... on StatusContext { context state isRequired(pullRequestNumber: $number) }
                        }
                      }
                    }
                  }
                }
              }
              reviewThreads(first: 100, after: $threadCursor) @include(if: $threads) {
                pageInfo { hasNextPage endCursor }
                nodes { isResolved }
              }
            }
          }
        }
        """;

    private const string ThreadsQuery = """
        query($owner: String!, $repo: String!, $number: Int!, $cursor: String) {
          repository(owner: $owner, name: $repo) {
            pullRequest(number: $number) {
              reviewThreads(first: 100, after: $cursor) {
                pageInfo { hasNextPage endCursor }
                nodes {
                  id path line originalLine diffSide isResolved isOutdated
                  comments(first: 100) {
                    pageInfo { hasNextPage endCursor }
                    nodes { id author { login } body createdAt url }
                  }
                }
              }
            }
          }
        }
        """;

    private const string CommentsQuery = """
        query($id: ID!, $cursor: String!) {
          node(id: $id) {
            ... on PullRequestReviewThread {
              comments(first: 100, after: $cursor) {
                pageInfo { hasNextPage endCursor }
                nodes { id author { login } body createdAt url }
              }
            }
          }
        }
        """;

    public string Kind => "github";

    public async Task EditAsync(RemoteTarget remote, int number, PullRequestEdit edit, CancellationToken ct)
    {
        ValidateEdit(edit);
        var path = PullPath(remote, number);
        var changes = new Dictionary<string, string>();

        if (edit.Title is not null)
        {
            changes["title"] = edit.Title;
        }

        if (edit.Body is not null)
        {
            changes["body"] = edit.Body;
        }

        if (edit.State is not null)
        {
            changes["state"] = edit.State;
        }

        if (changes.Count > 0)
        {
            await CheckedAsync("PATCH", path, changes, ct).ConfigureAwait(false);
        }

        if (edit.Reviewers is not null)
        {
            await EditReviewersAsync(path, edit.Reviewers, ct).ConfigureAwait(false);
        }

        if (edit.Draft is bool draft)
        {
            var pull = ReadJson(await CheckedAsync("GET", path, null, ct).ConfigureAwait(false));
            if (Boolean(pull, "draft") == draft)
            {
                return;
            }

            var id = Text(pull, "node_id") ?? throw Unavailable();
            var query = draft
                ? "mutation($id: ID!) { convertPullRequestToDraft(input: { pullRequestId: $id }) { pullRequest { id } } }"
                : "mutation($id: ID!) { markPullRequestReadyForReview(input: { pullRequestId: $id }) { pullRequest { id } } }";
            await MutateAsync(query, new { id = NodeId(id) }, ct).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<PullRequestThread>> ThreadsAsync(RemoteTarget remote, int number, CancellationToken ct)
    {
        var (owner, repo) = RepositoryParts(remote);
        Number(number);

        List<JsonElement> nodes = [];
        string? cursor = null;
        for (var page = 0; page < PageLimit; page++)
        {
            var response = await GraphAsync(ThreadsQuery, new { owner, repo, number, cursor }, ct).ConfigureAwait(false);
            var pull = PullFrom(response);
            if (!ReadPage(Property(pull, "reviewThreads"), nodes, out cursor))
            {
                throw Unavailable();
            }

            if (cursor is null)
            {
                List<PullRequestThread> threads = [];
                foreach (var node in nodes)
                {
                    threads.Add(await ReadThreadAsync(node, ct).ConfigureAwait(false));
                }

                return threads;
            }
        }

        throw new GitOperationException("github_unavailable", "There are more review threads. Open them on GitHub.");
    }

    public Task ReplyAsync(RemoteTarget remote, int number, string threadId, string body, CancellationToken ct)
    {
        PullPath(remote, number);
        const string query = """
            mutation($id: ID!, $body: String!) {
              addPullRequestReviewThreadReply(input: { pullRequestReviewThreadId: $id, body: $body }) {
                comment { id }
              }
            }
            """;
        return MutateAsync(query, new { id = NodeId(threadId), body }, ct);
    }

    public Task ResolveAsync(RemoteTarget remote, int number, string threadId, bool resolved, CancellationToken ct)
    {
        PullPath(remote, number);
        var query = resolved
            ? "mutation($id: ID!) { resolveReviewThread(input: { threadId: $id }) { thread { id } } }"
            : "mutation($id: ID!) { unresolveReviewThread(input: { threadId: $id }) { thread { id } } }";
        return MutateAsync(query, new { id = NodeId(threadId) }, ct);
    }

    public async Task<PullRequestCheckLog> CheckLogAsync(RemoteTarget remote, int number, string checkId, CancellationToken ct)
    {
        Number(number);
        var repository = RepositoryName(remote);
        if (!IsNumericId(checkId))
        {
            throw NoLogException();
        }

        var job = $"repos/{repository}/actions/jobs/{checkId}";
        var result = await RestAsync("GET", $"{job}/logs", null, ct).ConfigureAwait(false);
        if (HasStatus(result, 404) && !result.Ok)
        {
            throw NoLogException();
        }

        EnsureSuccess(result);
        var details = await RestAsync("GET", job, null, ct).ConfigureAwait(false);
        var name = details.Ok ? Text(ReadJson(details.Stdout), "name") : null;
        return Log(name ?? $"Job {checkId}", result.Stdout, redactor);
    }

    public async Task RerunFailedAsync(RemoteTarget remote, int number, CancellationToken ct)
    {
        var pull = ReadJson(await CheckedAsync("GET", PullPath(remote, number), null, ct).ConfigureAwait(false));
        var sha = Text(Property(pull, "head"), "sha");
        if (!IsCommit(sha))
        {
            throw new GitOperationException("requirements", "The current head commit could not be read.");
        }

        var path = $"repos/{RepositoryName(remote)}/actions/runs";
        HashSet<string> runs = [];
        for (var page = 1; ; page++)
        {
            var endpoint = FormattableString.Invariant($"{path}?head_sha={sha}&status=failure&per_page=100&page={page}");
            var response = ReadJson(await CheckedAsync("GET", endpoint, null, ct).ConfigureAwait(false));
            var items = Items(Property(response, "workflow_runs")) ?? throw Unavailable();

            foreach (var run in items)
            {
                if (SameHead(Text(run, "head_sha"), sha) && Text(run, "conclusion") == "failure")
                {
                    runs.Add(NumericId(run, "id") ?? throw Unavailable());
                }
            }

            if (items.Length < 100)
            {
                break;
            }
        }

        foreach (var id in runs)
        {
            await CheckedAsync("POST", $"{path}/{id}/rerun-failed-jobs", new { }, ct).ConfigureAwait(false);
        }
    }

    public Task<PullRequestMergeState> MergeStateAsync(RemoteTarget remote, int number, CancellationToken ct) =>
        MergeStateAsync(remote, number, 0, ct);

    public async Task<PullRequestMergeState> MergeStateAsync(
        RemoteTarget remote,
        int number,
        int unpushedCommits,
        CancellationToken ct)
    {
        var (owner, repo) = RepositoryParts(remote);
        Number(number);

        JsonElement repository = default;
        JsonElement pull = default;
        string? head = null;
        string? checkCursor = null;
        string? threadCursor = null;
        List<JsonElement> checkNodes = [];
        List<JsonElement> threadNodes = [];
        var readChecks = true;
        var readThreads = true;
        var checksComplete = false;
        var threadsComplete = false;
        var protectionReadable = false;

        for (var page = 0; page < PageLimit && (readChecks || readThreads); page++)
        {
            var response = await GraphAsync(FactsQuery, new
            {
                owner,
                repo,
                number,
                checks = readChecks,
                threads = readThreads,
                checkCursor,
                threadCursor,
            }, ct).ConfigureAwait(false);
            var current = PullFrom(response);

            if (page == 0)
            {
                repository = Property(Property(response, "data"), "repository");
                pull = current;
                head = Text(pull, "headRefOid");
                protectionReadable = !HasProtectionError(response);
            }
            else if (!SameHead(head, Text(current, "headRefOid")))
            {
                checksComplete = false;
                threadsComplete = false;
                break;
            }

            if (readChecks)
            {
                var readable = ReadCheckPage(current, head, checkNodes, out checkCursor);
                checksComplete = readable && checkCursor is null;
                readChecks = readable && checkCursor is not null;
            }

            if (readThreads)
            {
                var readable = ReadPage(Property(current, "reviewThreads"), threadNodes, out threadCursor);
                threadsComplete = readable && threadCursor is null;
                readThreads = readable && threadCursor is not null;
            }
        }

        var baseRef = Property(pull, "baseRef");
        var rule = Property(baseRef, "branchProtectionRule");
        var rules = Property(baseRef, "rules");
        var ruleNodes = Items(Property(rules, "nodes"));
        protectionReadable = protectionReadable
            && rule.ValueKind is JsonValueKind.Object or JsonValueKind.Null
            && ruleNodes is not null
            && Boolean(Property(rules, "pageInfo"), "hasNextPage") == false
            && ruleNodes.All(node => Text(node, "type") is not null);

        var checks = checksComplete ? ReadChecks(checkNodes, head) : null;
        var protection = protectionReadable ? ReadProtection(rule, ruleNodes!) : null;
        var status = Text(pull, "mergeStateStatus");
        var decision = Text(pull, "reviewDecision");
        var reviewNodes = ReadCompleteReviews(pull);
        var queueEnabled = Boolean(pull, "isMergeQueueEnabled");
        var inQueue = Boolean(pull, "isInMergeQueue");
        var queueRule = ruleNodes?.Any(node => Text(node, "type") == "MERGE_QUEUE") == true;
        var reportsMergeable = status is "CLEAN" or "HAS_HOOKS";

        var facts = new MergeFacts
        {
            Head = IsCommit(head) ? head : null,
            Url = PullRequestRemote.SafeProviderUrl(Text(pull, "url"), Host),
            Methods = ReadMethods(repository),
            Open = Text(pull, "state") switch { "OPEN" => true, "CLOSED" or "MERGED" => false, _ => null },
            MayMerge = Text(repository, "viewerPermission") switch
            {
                "ADMIN" or "MAINTAIN" or "WRITE" => true,
                "READ" or "TRIAGE" => false,
                _ => null,
            },
            ProviderReportsMergeable = reportsMergeable,
            ProviderAllowsMerge = status switch
            {
                "CLEAN" or "HAS_HOOKS" or "UNSTABLE" => true,
                "BLOCKED" or "BEHIND" or "DIRTY" or "DRAFT" => false,
                _ => null,
            },
            RequiredChecks = protection?.Checks,
            Checks = checks,
            ApprovalsMet = ApprovalsMet(protection?.Approvals, reviewNodes, decision, head),
            NoChangesRequested = NoChangesRequested(reviewNodes, decision),
            NoConflicts = Text(pull, "mergeable") switch { "MERGEABLE" => true, "CONFLICTING" => false, _ => null },
            IsDraft = Boolean(pull, "isDraft"),
            ThreadsRequired = threadsComplete ? protection?.Threads : null,
            ThreadsResolved = threadsComplete && threadNodes.All(node => Boolean(node, "isResolved") is not null)
                ? threadNodes.All(node => Boolean(node, "isResolved") == true)
                : null,
            UpToDateRequired = protection?.Strict,
            UpToDate = status switch
            {
                "BEHIND" => false,
                "CLEAN" or "HAS_HOOKS" or "UNSTABLE" => true,
                _ => null,
            },
            UsesMergeQueue = queueEnabled == true || inQueue == true || queueRule ? true : queueEnabled,
        };

        return MergeRequirements.Evaluate(facts, unpushedCommits);
    }

    public async Task MergeAsync(RemoteTarget remote, int number, string method, string expectedHead, CancellationToken ct)
    {
        var state = await MergeStateAsync(remote, number, ct).ConfigureAwait(false);
        EnsureMerge(state, method, expectedHead);

        var result = await RestAsync("PUT", $"{PullPath(remote, number)}/merge", new
        {
            sha = expectedHead,
            merge_method = method,
        }, ct).ConfigureAwait(false);
        if (!result.Ok && HeadMoved(result))
        {
            throw MovedHeadException();
        }

        EnsureSuccess(result);
        if (Boolean(ReadJson(result.Stdout), "merged") != true)
        {
            if (HeadMoved(result))
            {
                throw MovedHeadException();
            }

            throw new GitOperationException("requirements", "GitHub did not merge the pull request.");
        }
    }

    private async Task EditReviewersAsync(string path, string[] reviewers, CancellationToken ct)
    {
        var endpoint = $"{path}/requested_reviewers";
        var response = ReadJson(await CheckedAsync("GET", endpoint, null, ct).ConfigureAwait(false));
        var users = Items(Property(response, "users")) ?? throw Unavailable();
        var current = users.Select(user => Text(user, "login") ?? throw Unavailable())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var desired = reviewers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removed = current.Except(desired, StringComparer.OrdinalIgnoreCase).ToArray();
        var added = desired.Except(current, StringComparer.OrdinalIgnoreCase).ToArray();

        if (removed.Length > 0)
        {
            await CheckedAsync("DELETE", endpoint, new { reviewers = removed }, ct).ConfigureAwait(false);
        }

        if (added.Length > 0)
        {
            await CheckedAsync("POST", endpoint, new { reviewers = added }, ct).ConfigureAwait(false);
        }
    }

    private async Task<PullRequestThread> ReadThreadAsync(JsonElement node, CancellationToken ct)
    {
        var id = NodeId(Text(node, "id") ?? throw Unavailable());
        List<JsonElement> comments = [];
        var connection = Property(node, "comments");
        for (var page = 0; page < PageLimit; page++)
        {
            if (!ReadPage(connection, comments, out var cursor))
            {
                throw Unavailable();
            }

            if (cursor is null)
            {
                return new PullRequestThread(
                    id,
                    Text(node, "path"),
                    Integer(node, "line") ?? Integer(node, "originalLine"),
                    Text(node, "diffSide") == "LEFT" ? "old" : "new",
                    Boolean(node, "isResolved") ?? throw Unavailable(),
                    Boolean(node, "isOutdated") ?? throw Unavailable(),
                    PullRequestRemote.SafeProviderUrl(Text(comments.FirstOrDefault(), "url"), Host),
                    comments.Select(comment => new PullRequestComment(
                        Text(comment, "id") ?? throw Unavailable(),
                        Text(Property(comment, "author"), "login") ?? "Unknown",
                        Text(comment, "body") ?? "",
                        Text(comment, "createdAt"))).ToArray());
            }

            if (page + 1 < PageLimit)
            {
                var response = await GraphAsync(CommentsQuery, new { id, cursor }, ct).ConfigureAwait(false);
                connection = Property(Property(Property(response, "data"), "node"), "comments");
            }
        }

        throw new GitOperationException("github_unavailable", "There are more comments in this thread. Open it on GitHub.");
    }

    private static bool HasProtectionError(JsonElement response) =>
        Items(Property(response, "errors"))?.Any(error =>
        {
            var path = Items(Property(error, "path"));
            return path is null || path.Any(part => part.ValueKind == JsonValueKind.String && part.GetString() == "baseRef");
        }) == true;

    private static bool ReadCheckPage(JsonElement pull, string? head, List<JsonElement> nodes, out string? cursor)
    {
        cursor = null;
        var commits = Items(Property(Property(pull, "commits"), "nodes"));
        if (commits is not { Length: 1 })
        {
            return false;
        }

        var commit = Property(commits[0], "commit");
        if (!SameHead(head, Text(commit, "oid")))
        {
            return false;
        }

        var rollup = Property(commit, "statusCheckRollup");
        return rollup.ValueKind == JsonValueKind.Null
            || ReadPage(Property(rollup, "contexts"), nodes, out cursor);
    }

    private static bool ReadPage(JsonElement connection, List<JsonElement> destination, out string? cursor)
    {
        cursor = null;
        var nodes = Items(Property(connection, "nodes"));
        var info = Property(connection, "pageInfo");
        var more = Boolean(info, "hasNextPage");
        if (nodes is null || nodes.Any(node => node.ValueKind != JsonValueKind.Object) || more is null)
        {
            return false;
        }

        if (more == true)
        {
            cursor = Text(info, "endCursor");
            if (string.IsNullOrEmpty(cursor))
            {
                return false;
            }
        }

        destination.AddRange(nodes);
        return true;
    }

    private static MergeCheck[]? ReadChecks(List<JsonElement> nodes, string? head)
    {
        List<MergeCheck> checks = [];
        foreach (var node in nodes)
        {
            var name = Text(node, "name") ?? Text(node, "context");
            if (string.IsNullOrWhiteSpace(name))
            {
                return null;
            }

            var status = Text(node, "status");
            bool? passed = status == "COMPLETED"
                ? Text(node, "conclusion") is "SUCCESS" or "NEUTRAL" or "SKIPPED"
                : status is not null
                    ? false
                    : Text(node, "state") switch { "SUCCESS" => true, null => (bool?)null, _ => false };
            var app = Property(Property(node, "checkSuite"), "app");
            checks.Add(new MergeCheck(name, head, passed, NumericId(app, "databaseId"), Boolean(node, "isRequired")));
        }

        return [.. checks];
    }

    private static Protection? ReadProtection(JsonElement branch, JsonElement[] rules)
    {
        List<RequiredMergeCheck> checks = [];
        var classic = branch.ValueKind == JsonValueKind.Object;
        var requiresChecks = classic ? Boolean(branch, "requiresStatusChecks") : false;
        var requiresApprovals = classic ? Boolean(branch, "requiresApprovingReviews") : false;
        var approvals = requiresApprovals == true ? Integer(branch, "requiredApprovingReviewCount") : 0;
        var strict = classic ? Boolean(branch, "requiresStrictStatusChecks") : false;
        var threads = classic ? Boolean(branch, "requiresConversationResolution") : false;
        var checksReadable = requiresChecks is not null;

        if (requiresApprovals is null || approvals is < 0)
        {
            approvals = null;
        }

        if (requiresChecks == true)
        {
            checksReadable = AddRequiredChecks(Property(branch, "requiredStatusChecks"), true, checks);
        }

        foreach (var rule in rules)
        {
            var parameters = Property(rule, "parameters");
            switch (Text(rule, "type"))
            {
                case "REQUIRED_STATUS_CHECKS":
                    checksReadable &= AddRequiredChecks(Property(parameters, "requiredStatusChecks"), false, checks);
                    strict |= Boolean(parameters, "strictRequiredStatusChecksPolicy");
                    break;
                case "PULL_REQUEST":
                    var count = Integer(parameters, "requiredApprovingReviewCount");
                    approvals = approvals is int existing && count is >= 0 ? Math.Max(existing, count.Value) : null;
                    threads |= Boolean(parameters, "requiredReviewThreadResolution");
                    break;
            }
        }

        return new Protection(checksReadable ? [.. checks.Distinct()] : null, approvals, threads, strict);
    }

    private static bool AddRequiredChecks(JsonElement list, bool classic, List<RequiredMergeCheck> destination)
    {
        var nodes = Items(list);
        if (nodes is null)
        {
            return false;
        }

        foreach (var node in nodes)
        {
            var name = Text(node, "context");
            if (string.IsNullOrWhiteSpace(name))
            {
                return false;
            }

            var app = classic
                ? NumericId(Property(node, "app"), "databaseId")
                : NumericId(node, "integrationId");
            if (classic && Property(node, "app").ValueKind == JsonValueKind.Object && app is null)
            {
                return false;
            }

            destination.Add(new RequiredMergeCheck(name, app));
        }

        return true;
    }

    private static JsonElement[]? ReadCompleteReviews(JsonElement pull)
    {
        var reviews = Property(pull, "latestOpinionatedReviews");
        return Boolean(Property(reviews, "pageInfo"), "hasNextPage") == false
            ? Items(Property(reviews, "nodes"))
            : null;
    }

    private static bool? ApprovalsMet(int? required, JsonElement[]? reviews, string? decision, string? head)
    {
        if (decision == "REVIEW_REQUIRED")
        {
            return false;
        }

        if (required == 0)
        {
            return true;
        }

        if (required is null || reviews is null || head is null)
        {
            return null;
        }

        var approved = reviews.Where(review => Text(review, "state") == "APPROVED").ToArray();
        var logins = approved
            .Where(review => SameHead(Text(Property(review, "commit"), "oid"), head))
            .Select(review => Text(Property(review, "author"), "login"))
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        if (logins >= required)
        {
            return true;
        }

        return approved.Any(review => Text(Property(review, "commit"), "oid") is null) ? null : false;
    }

    private static bool? NoChangesRequested(JsonElement[]? reviews, string? decision)
    {
        if (decision == "CHANGES_REQUESTED" || reviews?.Any(review => Text(review, "state") == "CHANGES_REQUESTED") == true)
        {
            return false;
        }

        return reviews is not null && reviews.All(review => Text(review, "state") is not null) ? true : null;
    }

    private static string[]? ReadMethods(JsonElement repository)
    {
        var merge = Boolean(repository, "mergeCommitAllowed");
        var squash = Boolean(repository, "squashMergeAllowed");
        var rebase = Boolean(repository, "rebaseMergeAllowed");
        if (merge is null || squash is null || rebase is null)
        {
            return null;
        }

        return [.. new[] { (merge, "merge"), (squash, "squash"), (rebase, "rebase") }
            .Where(method => method.Item1 == true).Select(method => method.Item2)];
    }

    private async Task<JsonElement> GraphAsync(string query, object variables, CancellationToken ct)
    {
        var result = await cli.RunAsync(
            "gh", ["api", "graphql", "--hostname", Host, "--input", "-"],
            JsonSerializer.Serialize(new { query, variables }), ct).ConfigureAwait(false);
        return ReadJson(result.Stdout);
    }

    private async Task MutateAsync(string query, object variables, CancellationToken ct)
    {
        var response = await GraphAsync(query, variables, ct).ConfigureAwait(false);
        if (Property(response, "data").ValueKind != JsonValueKind.Object
            || Items(Property(response, "errors")) is { Length: > 0 })
        {
            throw Unavailable();
        }
    }

    private async Task<string> CheckedAsync(string method, string endpoint, object? body, CancellationToken ct)
    {
        var result = await RestAsync(method, endpoint, body, ct).ConfigureAwait(false);
        EnsureSuccess(result);
        return result.Stdout;
    }

    private Task<RemoteCliResult> RestAsync(string method, string endpoint, object? body, CancellationToken ct) =>
        body is null
            ? cli.RunAsync("gh", ["api", endpoint, "--hostname", Host, "--method", method], ct: ct)
            : cli.RunAsync("gh", ["api", endpoint, "--hostname", Host, "--method", method, "--input", "-"], JsonSerializer.Serialize(body), ct);

    private static void EnsureSuccess(RemoteCliResult result)
    {
        if (!result.Ok)
        {
            throw new GitOperationException("github_unavailable", GitHubCli.Error(result.Stderr, result.ExitCode));
        }
    }

    private static GitOperationException Unavailable() =>
        new("github_unavailable", "GitHub did not return the information needed for this request.");

    private static JsonElement PullFrom(JsonElement response) =>
        Property(Property(Property(response, "data"), "repository"), "pullRequest");

    private static string PullPath(RemoteTarget remote, int number) =>
        $"repos/{RepositoryName(remote)}/pulls/{Number(number)}";

    private static (string Owner, string Repo) RepositoryParts(RemoteTarget remote)
    {
        var parts = RepositoryName(remote).Split('/');
        return (parts[0], parts[1]);
    }

    private static string RepositoryName(RemoteTarget remote)
    {
        var repository = Repository(remote);
        if (!Host.Equals(remote.Host, StringComparison.OrdinalIgnoreCase) || repository.Count(character => character == '/') != 1)
        {
            throw new GitOperationException("unsupported_remote", "Use a GitHub.com owner/repository remote.");
        }

        return repository;
    }

    private sealed record Protection(RequiredMergeCheck[]? Checks, int? Approvals, bool? Threads, bool? Strict);
}
