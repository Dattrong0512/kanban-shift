using System.Text.Json;
using System.Text.RegularExpressions;
using KanbanShift.Infrastructure.Redaction;
using static KanbanShift.Modules.Git.PullRequestOperationData;

namespace KanbanShift.Modules.Git;

internal sealed partial class GitLabOperations(IRemoteCliCommand cli, SecretRedactor redactor) : IPullRequestOperations
{
    private const int PageSize = 100;
    private const string PipelineCheck = "Head pipeline";

    [GeneratedRegex(@"\A(?:(?:draft|wip):\s*|\[(?:draft|wip)\]\s*|\((?:draft|wip)\)\s*)+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DraftPrefix();

    public string Kind => "gitlab";

    public async Task EditAsync(RemoteTarget remote, int number, PullRequestEdit edit, CancellationToken ct)
    {
        ValidateEdit(edit);
        var path = PullPath(remote, number);
        var changes = new Dictionary<string, object>();
        var title = edit.Title;

        if (edit.Draft is bool draft)
        {
            if (title is null)
            {
                var pull = await ReadAsync(remote, path, true, ct).ConfigureAwait(false);
                title = Text(pull, "title") ?? throw Unavailable();
            }

            if (draft && !DraftPrefix().IsMatch(title))
            {
                title = $"Draft: {title}";
            }
            else if (!draft)
            {
                title = DraftPrefix().Replace(title, "");
            }
        }

        if (title is not null)
        {
            changes["title"] = title;
        }

        if (edit.Body is not null)
        {
            changes["description"] = edit.Body;
        }

        if (edit.State is not null)
        {
            changes["state_event"] = edit.State == "open" ? "reopen" : "close";
        }

        if (edit.Reviewers is not null)
        {
            List<long> reviewerIds = [];
            foreach (var login in edit.Reviewers.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var endpoint = $"users?username={Uri.EscapeDataString(login)}";
                var response = await ReadAsync(remote, endpoint, true, ct).ConfigureAwait(false);
                var users = Items(response) ?? throw Unavailable();
                var user = users.FirstOrDefault(item => string.Equals(Text(item, "username"), login, StringComparison.OrdinalIgnoreCase));
                var id = NumericId(user, "id");
                if (id is null)
                {
                    throw new GitOperationException("invalid_reviewer", "A reviewer login could not be found on GitLab.");
                }

                reviewerIds.Add(long.Parse(id, System.Globalization.CultureInfo.InvariantCulture));
            }

            changes["reviewer_ids"] = reviewerIds;
        }

        if (changes.Count > 0)
        {
            await CheckedAsync(remote, "PUT", path, changes, ct).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<PullRequestThread>> ThreadsAsync(RemoteTarget remote, int number, CancellationToken ct)
    {
        var path = PullPath(remote, number);
        var pull = await ReadAsync(remote, path, true, ct).ConfigureAwait(false);
        var head = Text(pull, "sha");
        var url = PullRequestRemote.SafeProviderUrl(Text(pull, "web_url"), remote.Host);
        var discussions = await ReadListAsync(remote, $"{path}/discussions", ct).ConfigureAwait(false) ?? throw Unavailable();
        List<PullRequestThread> threads = [];

        foreach (var discussion in discussions)
        {
            var notes = Items(Property(discussion, "notes")) ?? throw Unavailable();
            var root = notes.FirstOrDefault();
            if (root.ValueKind == JsonValueKind.Undefined || Boolean(root, "system") == true)
            {
                continue;
            }

            var position = Property(root, "position");
            var original = Property(root, "original_position");
            if (position.ValueKind != JsonValueKind.Object)
            {
                position = original;
            }

            var positionHead = Text(position, "head_sha");
            var newLine = Integer(position, "new_line");
            var noteId = NumericId(root, "id");
            var link = url is not null && noteId is not null
                ? PullRequestRemote.SafeProviderUrl($"{url}#note_{noteId}", remote.Host)
                : url;
            var comments = notes.Where(note => Boolean(note, "system") != true)
                .Select(note => new PullRequestComment(
                    NumericId(note, "id") ?? throw Unavailable(),
                    Text(Property(note, "author"), "username") ?? "Unknown",
                    Text(note, "body") ?? "",
                    Text(note, "created_at"))).ToArray();

            threads.Add(new PullRequestThread(
                NodeId(Text(discussion, "id") ?? throw Unavailable()),
                Text(position, "new_path") ?? Text(position, "old_path"),
                newLine ?? Integer(position, "old_line"),
                newLine is null && Integer(position, "old_line") is not null ? "old" : "new",
                Boolean(root, "resolved") == true,
                positionHead is not null && head is not null && !SameHead(positionHead, head),
                link,
                comments));
        }

        return threads;
    }

    public Task ReplyAsync(RemoteTarget remote, int number, string threadId, string body, CancellationToken ct) =>
        CheckedAsync(remote, "POST", $"{DiscussionPath(remote, number, threadId)}/notes", new { body }, ct);

    public Task ResolveAsync(RemoteTarget remote, int number, string threadId, bool resolved, CancellationToken ct) =>
        CheckedAsync(remote, "PUT", DiscussionPath(remote, number, threadId), new { resolved }, ct);

    public async Task<PullRequestCheckLog> CheckLogAsync(RemoteTarget remote, int number, string checkId, CancellationToken ct)
    {
        Number(number);
        var project = ProjectPath(remote);
        if (!IsNumericId(checkId))
        {
            throw NoLogException();
        }

        var job = $"{project}/jobs/{checkId}";
        var result = await RestAsync(remote, "GET", $"{job}/trace", null, ct).ConfigureAwait(false);
        if (!result.Ok && HasStatus(result, 404))
        {
            throw NoLogException();
        }

        EnsureSuccess(remote, result);
        var details = await ReadAsync(remote, job, false, ct).ConfigureAwait(false);
        return Log(Text(details, "name") ?? $"Job {checkId}", result.Stdout, redactor);
    }

    public async Task RerunFailedAsync(RemoteTarget remote, int number, CancellationToken ct)
    {
        var path = PullPath(remote, number);
        var pull = await ReadAsync(remote, path, true, ct).ConfigureAwait(false);
        var pipeline = Property(pull, "head_pipeline");
        var id = NumericId(pipeline, "id");
        var head = Text(pull, "sha");
        if (id is null || !IsCommit(head) || !SameHead(Text(pipeline, "sha"), head))
        {
            throw new GitOperationException("requirements", "The current head has no pipeline to retry.");
        }

        await CheckedAsync(remote, "POST", $"{ProjectPath(remote)}/pipelines/{id}/retry", new { }, ct).ConfigureAwait(false);
    }

    public Task<PullRequestMergeState> MergeStateAsync(RemoteTarget remote, int number, CancellationToken ct) =>
        MergeStateAsync(remote, number, 0, ct);

    public async Task<PullRequestMergeState> MergeStateAsync(
        RemoteTarget remote,
        int number,
        int unpushedCommits,
        CancellationToken ct)
    {
        var projectPath = ProjectPath(remote);
        var path = PullPath(remote, number);
        var pull = await ReadAsync(remote, path, false, ct).ConfigureAwait(false);
        var head = Text(pull, "sha");
        var url = PullRequestRemote.SafeProviderUrl(Text(pull, "web_url"), remote.Host);
        if (pull.ValueKind != JsonValueKind.Object)
        {
            return MergeRequirements.Evaluate(new MergeFacts(), unpushedCommits);
        }

        var project = await ReadAsync(remote, projectPath, false, ct).ConfigureAwait(false);
        var approvalState = await ReadAsync(remote, $"{path}/approval_state", false, ct).ConfigureAwait(false);
        var reviewers = await ReadListAsync(remote, $"{path}/reviewers", ct).ConfigureAwait(false);
        var status = Text(pull, "detailed_merge_status");
        var pipelineRequired = Boolean(project, "only_allow_merge_if_pipeline_succeeds");
        var externalRequired = Boolean(project, "only_allow_merge_if_all_status_checks_passed");
        var external = externalRequired == false && pipelineRequired is not null
            ? []
            : await ReadListAsync(remote, $"{path}/status_checks", ct).ConfigureAwait(false);
        var provisional = status is null or "checking" or "unchecked" or "preparing" or "approvals_syncing";
        var mergeMethod = Text(project, "merge_method");

        var facts = new MergeFacts
        {
            Head = IsCommit(head) ? head : null,
            Url = url,
            Methods = ReadMethods(mergeMethod, Text(project, "squash_option")),
            Open = Text(pull, "state") switch { "opened" or "reopened" => true, "closed" or "merged" or "locked" => false, _ => null },
            MayMerge = Boolean(Property(pull, "user"), "can_merge"),
            ProviderReportsMergeable = status == "mergeable",
            ProviderAllowsMerge = provisional ? null : status == "mergeable",
            RequiredChecks = RequiredChecks(pipelineRequired, externalRequired, external),
            Checks = ReadChecks(pull, project, external, externalRequired),
            ApprovalsMet = ReadApprovals(approvalState, status),
            NoChangesRequested = NoChangesRequested(reviewers, status),
            NoConflicts = status == "conflict" ? false : provisional ? null : !Boolean(pull, "has_conflicts"),
            IsDraft = Boolean(pull, "draft") ?? Boolean(pull, "work_in_progress"),
            ThreadsRequired = Boolean(project, "only_allow_merge_if_all_discussions_are_resolved"),
            ThreadsResolved = Boolean(pull, "blocking_discussions_resolved"),
            UpToDateRequired = mergeMethod switch { "merge" => false, "ff" or "rebase_merge" => true, _ => null },
            UpToDate = status switch
            {
                "need_rebase" => false,
                "mergeable" => true,
                _ => Integer(pull, "diverged_commits_count") is int behind ? behind == 0 : null,
            },
            UsesMergeQueue = Boolean(project, "merge_trains_enabled"),
        };

        return MergeRequirements.Evaluate(facts, unpushedCommits);
    }

    public async Task MergeAsync(RemoteTarget remote, int number, string method, string expectedHead, CancellationToken ct)
    {
        var state = await MergeStateAsync(remote, number, ct).ConfigureAwait(false);
        EnsureMerge(state, method, expectedHead);

        var result = await RestAsync(remote, "PUT", $"{PullPath(remote, number)}/merge", new
        {
            sha = expectedHead,
            squash = method == "squash",
        }, ct).ConfigureAwait(false);
        if (!result.Ok && HeadMoved(result))
        {
            throw MovedHeadException();
        }

        EnsureSuccess(remote, result);
        if (Text(ReadJson(result.Stdout), "state") != "merged")
        {
            if (HeadMoved(result))
            {
                throw MovedHeadException();
            }

            throw new GitOperationException("requirements", "GitLab did not merge the merge request.");
        }
    }

    private static string[]? ReadMethods(string? mergeMethod, string? squashOption)
    {
        var regular = mergeMethod switch
        {
            "merge" or "rebase_merge" => "merge",
            "ff" => "rebase",
            _ => null,
        };
        if (regular is null)
        {
            return null;
        }

        return squashOption switch
        {
            "never" => [regular],
            "always" => ["squash"],
            "default_on" or "default_off" => [regular, "squash"],
            _ => null,
        };
    }

    private static RequiredMergeCheck[]? RequiredChecks(bool? pipeline, bool? external, JsonElement[]? statusChecks)
    {
        if (pipeline is null || external is null || (external == true && statusChecks is null))
        {
            return null;
        }

        List<RequiredMergeCheck> checks = [];
        if (pipeline == true)
        {
            checks.Add(new RequiredMergeCheck(PipelineCheck));
        }

        if (external == true)
        {
            foreach (var check in statusChecks!)
            {
                var id = NumericId(check, "id");
                if (id is null)
                {
                    return null;
                }

                checks.Add(new RequiredMergeCheck($"External status check {id}"));
            }
        }

        return [.. checks];
    }

    private static MergeCheck[]? ReadChecks(JsonElement pull, JsonElement project, JsonElement[]? external, bool? externalRequired)
    {
        var pipeline = Property(pull, "head_pipeline");
        var status = Text(pipeline, "status");
        if (external is null || pipeline.ValueKind == JsonValueKind.Undefined)
        {
            return null;
        }

        List<MergeCheck> checks = [];
        if (pipeline.ValueKind == JsonValueKind.Object)
        {
            var passed = status switch
            {
                "success" => true,
                "skipped" => Boolean(project, "allow_merge_on_skipped_pipeline"),
                null => (bool?)null,
                _ => false,
            };
            if (!IsCommit(Text(pipeline, "sha")))
            {
                return null;
            }

            checks.Add(new MergeCheck(PipelineCheck, Text(pipeline, "sha"), passed));
        }

        foreach (var check in external)
        {
            var id = NumericId(check, "id");
            var head = Text(check, "sha");
            if (id is null)
            {
                return null;
            }

            if (!IsCommit(head))
            {
                // A status response without a SHA cannot certify this head.
                return null;
            }

            var passed = Text(check, "status") switch { "passed" => true, null => (bool?)null, _ => false };
            checks.Add(new MergeCheck($"External status check {id}", head, passed, IsRequired: externalRequired));
        }

        return [.. checks];
    }

    private static bool? ReadApprovals(JsonElement approvalState, string? status)
    {
        if (status == "not_approved")
        {
            return false;
        }

        var rules = Items(Property(approvalState, "rules"));
        if (rules is null || status == "approvals_syncing")
        {
            return null;
        }

        var unknown = false;
        foreach (var rule in rules)
        {
            var required = Integer(rule, "approvals_required");
            if (required == 0)
            {
                continue;
            }

            var approvedBy = Items(Property(rule, "approved_by"));
            if (required is > 0 && approvedBy is not null)
            {
                var count = approvedBy.Select(user => NumericId(user, "id") ?? NumericId(Property(user, "user"), "id"))
                    .OfType<string>().Distinct(StringComparer.Ordinal).Count();
                if (Boolean(rule, "approved") == false
                    || (count < required.Value && approvedBy.All(user =>
                        NumericId(user, "id") is not null || NumericId(Property(user, "user"), "id") is not null)))
                {
                    return false;
                }
            }

            // GitLab approval-state entries do not identify the approved commit.
            unknown = true;
        }

        return unknown ? null : true;
    }

    private static bool? NoChangesRequested(JsonElement[]? reviewers, string? status)
    {
        if (status == "requested_changes" || reviewers?.Any(reviewer => Text(reviewer, "state") == "requested_changes") == true)
        {
            return false;
        }

        return reviewers is not null && reviewers.All(reviewer => Text(reviewer, "state") is
            "unreviewed" or "reviewed" or "approved" or "review_started" or "review_requested") ? true : null;
    }

    private async Task<JsonElement[]?> ReadListAsync(RemoteTarget remote, string path, CancellationToken ct)
    {
        List<JsonElement> items = [];
        for (var page = 1; ; page++)
        {
            var endpoint = FormattableString.Invariant($"{path}?per_page={PageSize}&page={page}");
            var data = await ReadAsync(remote, endpoint, false, ct).ConfigureAwait(false);
            var batch = Items(data);
            if (batch is null)
            {
                return null;
            }

            items.AddRange(batch);
            if (batch.Length < PageSize)
            {
                return [.. items];
            }
        }
    }

    private async Task<JsonElement> ReadAsync(RemoteTarget remote, string path, bool required, CancellationToken ct)
    {
        var result = await RestAsync(remote, "GET", path, null, ct).ConfigureAwait(false);
        if (required)
        {
            EnsureSuccess(remote, result);
        }

        return result.Ok ? ReadJson(result.Stdout) : default;
    }

    private async Task CheckedAsync(RemoteTarget remote, string method, string path, object body, CancellationToken ct)
    {
        var result = await RestAsync(remote, method, path, body, ct).ConfigureAwait(false);
        EnsureSuccess(remote, result);
    }

    private Task<RemoteCliResult> RestAsync(RemoteTarget remote, string method, string path, object? body, CancellationToken ct) =>
        body is null
            ? cli.RunAsync("glab", ["api", path, "--hostname", remote.Host, "--method", method], ct: ct)
            : cli.RunAsync("glab", ["api", path, "--hostname", remote.Host, "--method", method, "--input", "-"], JsonSerializer.Serialize(body), ct);

    private static void EnsureSuccess(RemoteTarget remote, RemoteCliResult result)
    {
        if (!result.Ok)
        {
            throw new GitOperationException("gitlab_unavailable", GitLabProvider.FormatError(remote.Host, result.Stderr, result.ExitCode));
        }
    }

    private static GitOperationException Unavailable() =>
        new("gitlab_unavailable", "GitLab did not return the information needed for this request.");

    private static string ProjectPath(RemoteTarget remote) => $"projects/{Uri.EscapeDataString(Repository(remote))}";

    private static string PullPath(RemoteTarget remote, int number) =>
        $"{ProjectPath(remote)}/merge_requests/{Number(number)}";

    private static string DiscussionPath(RemoteTarget remote, int number, string threadId) =>
        $"{PullPath(remote, number)}/discussions/{Uri.EscapeDataString(NodeId(threadId))}";
}
