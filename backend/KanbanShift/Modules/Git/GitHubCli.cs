using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KanbanShift.Modules.Git;

internal sealed record FailedCheck(string Name, string? Url);

internal sealed record PullReviewer(string Name, string? Login, string State);

internal sealed record PullCommit(string Sha, string ShortSha, string Title, string? Author, string? CommittedAt, string? Url);

internal sealed record PullCheckRun(
    string Name,
    string? Workflow,
    string Status,
    string? StartedAt,
    string? CompletedAt,
    string? Url);

internal sealed record PullSnapshot(
    string Repository,
    string Branch,
    int? Number = null,
    string? Url = null,
    string? State = null,
    string? Review = null,
    string? Head = null,
    string Checks = "Unknown",
    FailedCheck[]? Failed = null,
    string? Error = null)
{
    public string Provider { get; init; } = "github";

    public string Host { get; init; } = "github.com";

    public string? Title { get; init; }

    public string? Body { get; init; }

    public bool Draft { get; init; }

    public string? Author { get; init; }

    public string? SourceBranch { get; init; }

    public string? TargetBranch { get; init; }

    public string? CreatedAt { get; init; }

    public string? UpdatedAt { get; init; }

    public int CommitCount { get; init; }

    public int Additions { get; init; }

    public int Deletions { get; init; }

    public int ChangedFiles { get; init; }

    public string[] Labels { get; init; } = [];

    public string[] Assignees { get; init; } = [];

    public PullReviewer[] Reviewers { get; init; } = [];

    public string? Mergeable { get; init; }

    public bool HasConflicts { get; init; }

    public PullCheckRun[] CheckRuns { get; init; } = [];

    public PullCommit[] Commits { get; init; } = [];

    public string? PipelineStatus { get; init; }

    public string? PipelineUrl { get; init; }
}

internal sealed partial class GitHubCli(IRemoteCliCommand cli) : IPullRequestProvider
{
    private const string Fields =
        "number,url,title,body,state,isDraft,author,headRefName,baseRefName,headRefOid,createdAt,updatedAt,"
        + "additions,deletions,changedFiles,labels,assignees,reviewRequests,reviews,reviewDecision,mergeable,commits,statusCheckRollup";

    private static readonly string[] CheckPriority = ["Failed", "Cancelled", "Running", "Pending", "Unknown", "Passed"];

    [GeneratedRegex(@"^(?:https://github\.com/|git@github\.com:|ssh://git@github\.com/)([A-Z0-9_-]+/[A-Z0-9_.-]+?)(?:\.git)?/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RemotePattern();

    public string Kind => "github";

    internal static string Repository(string remote)
    {
        var match = RemotePattern().Match(remote.Trim());
        return match.Success
            ? match.Groups[1].Value
            : throw new GitOperationException("github_remote", "Configure a github.com origin remote for this branch.");
    }

    internal static string Error(string message, int? exit)
    {
        if (message.Contains("rate limit", StringComparison.OrdinalIgnoreCase))
        {
            return "GitHub rate limit reached. Refresh later.";
        }

        if (exit == 4
            || message.Contains("gh auth login", StringComparison.OrdinalIgnoreCase)
            || message.Contains("401", StringComparison.Ordinal))
        {
            return "Sign in using gh auth login, then refresh.";
        }

        return "GitHub request failed. Check connectivity, repository access and the published branch, then refresh.";
    }

    public async Task<PullSnapshot> FetchAsync(RemoteTarget remote, PullSnapshot previous, CancellationToken ct)
    {
        var repository = remote.Repository;
        var branch = previous.Branch;
        var number = previous.Number;

        if (number is null)
        {
            var owner = repository.Split('/')[0];
            var head = Uri.EscapeDataString(owner + ":" + branch);
            var path = $"repos/{repository}/pulls?head={head}&state=all&sort=created&direction=desc&per_page=100";
            var listJson = await RunCheckedAsync(["api", "--hostname", "github.com", path], ct).ConfigureAwait(false);
            using var list = JsonDocument.Parse(listJson);
            var entries = list.RootElement.EnumerateArray().ToArray();

            if (entries.Length > 0)
            {
                var open = entries.FirstOrDefault(e => String(e, "state") == "open");
                number = (open.ValueKind == JsonValueKind.Undefined ? entries[0] : open).GetProperty("number").GetInt32();
            }
            else
            {
                return new PullSnapshot(repository, branch)
                {
                    Provider = Kind,
                    Host = "github.com",
                    SourceBranch = branch,
                };
            }
        }

        var json = await RunCheckedAsync(
            ["pr", "view", number.Value.ToString(CultureInfo.InvariantCulture), "--repo", "github.com/" + repository, "--json", Fields],
            ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var pr = doc.RootElement;

        var runs = new List<PullCheckRun>();
        if (pr.TryGetProperty("statusCheckRollup", out var rollup) && rollup.ValueKind == JsonValueKind.Array)
        {
            foreach (var check in rollup.EnumerateArray())
            {
                var status = CheckState(check);
                var rawUrl = String(check, "detailsUrl") ?? String(check, "targetUrl");
                var safeUrl = PullRequestRemote.SafeProviderUrl(rawUrl, remote.Host);
                runs.Add(new PullCheckRun(
                    String(check, "name") ?? String(check, "context") ?? "Check",
                    String(check, "workflowName"),
                    status,
                    String(check, "startedAt"),
                    String(check, "completedAt"),
                    safeUrl));
            }
        }

        var orderedRuns = SortChecks(runs);
        var statuses = orderedRuns.Select(r => r.Status).ToHashSet(StringComparer.Ordinal);
        var failed = orderedRuns
            .Where(r => r.Status == "Failed")
            .Select(r => new FailedCheck(r.Name, r.Url))
            .ToArray();

        var isDraft = Bool(pr, "isDraft");
        var state = String(pr, "state") switch
        {
            "OPEN" => isDraft ? "Draft" : "Open",
            "MERGED" => "Merged",
            "CLOSED" => "Closed",
            _ => "Unknown",
        };

        var review = String(pr, "reviewDecision") switch
        {
            "APPROVED" => "Approved",
            "CHANGES_REQUESTED" => "Changes Requested",
            "REVIEW_REQUIRED" => "Review Required",
            _ => null,
        };

        var prNumber = pr.GetProperty("number").GetInt32();
        var prUrl = PullRequestRemote.SafeProviderUrl(String(pr, "url"), remote.Host)
            ?? $"https://github.com/{repository}/pull/{prNumber.ToString(CultureInfo.InvariantCulture)}";

        var author = pr.TryGetProperty("author", out var authorEl) && authorEl.ValueKind == JsonValueKind.Object
            ? String(authorEl, "login") ?? String(authorEl, "name")
            : null;

        var commits = ParseCommits(pr, repository, remote.Host);
        var reviewers = ParseReviewers(pr);
        var rawMergeable = String(pr, "mergeable");
        var hasConflicts = string.Equals(rawMergeable, "CONFLICTING", StringComparison.OrdinalIgnoreCase);
        var mergeable = rawMergeable switch
        {
            "MERGEABLE" => "Mergeable",
            "CONFLICTING" => "Conflicting",
            _ => "Unknown",
        };

        return new PullSnapshot(
            repository,
            branch,
            prNumber,
            prUrl,
            state,
            review,
            String(pr, "headRefOid"),
            CheckPriority.FirstOrDefault(statuses.Contains) ?? "Unknown",
            failed)
        {
            Provider = Kind,
            Host = "github.com",
            Title = String(pr, "title"),
            Body = String(pr, "body"),
            Draft = isDraft,
            Author = author,
            SourceBranch = String(pr, "headRefName") ?? branch,
            TargetBranch = String(pr, "baseRefName"),
            CreatedAt = String(pr, "createdAt"),
            UpdatedAt = String(pr, "updatedAt"),
            CommitCount = commits.Length,
            Additions = Int(pr, "additions"),
            Deletions = Int(pr, "deletions"),
            ChangedFiles = Int(pr, "changedFiles"),
            Labels = ReadNamedField(pr, "labels", "name"),
            Assignees = ReadNamedField(pr, "assignees", "login"),
            Reviewers = reviewers,
            Mergeable = mergeable,
            HasConflicts = hasConflicts,
            CheckRuns = orderedRuns,
            Commits = commits,
        };
    }

    public async Task<PullSnapshot> CreateAsync(RemoteTarget remote, CreatePullRequestInput input, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            head = input.SourceBranch,
            @base = input.TargetBranch,
            title = input.Title.Trim(),
            body = input.Body,
            draft = input.Draft,
        });

        var json = await RunCheckedAsync(
            ["api", "--hostname", "github.com", "--method", "POST", $"repos/{remote.Repository}/pulls", "--input", "-"],
            ct,
            payload).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("number", out var numberEl) || !numberEl.TryGetInt32(out var number))
        {
            throw new GitOperationException("pr_failed", "GitHub did not return a pull request number.");
        }

        var seed = new PullSnapshot(remote.Repository, input.SourceBranch, number)
        {
            Provider = Kind,
            Host = remote.Host,
        };
        return await FetchAsync(remote, seed, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Stores PR images on a separate orphan branch <c>kanbanshift-assets</c> via the GitHub Git Data API,
    /// never touching the ticket's branch, worktree, or index.
    /// </summary>
    public async Task<IReadOnlyList<UploadedImage>> UploadImagesAsync(
        RemoteTarget remote,
        IReadOnlyList<ValidatedImage> images,
        string ticketKey,
        CancellationToken ct)
    {
        if (images.Count == 0)
        {
            return [];
        }

        PullRequestImages.ValidateCount(images.Count);
        var repo = remote.Repository;
        string? parentSha = null;
        string? baseTreeSha = null;

        var refRes = await cli.RunAsync(
            "gh",
            ["api", "--hostname", "github.com", $"repos/{repo}/git/ref/heads/{PullRequestImages.AssetBranch}"],
            ct: ct).ConfigureAwait(false);

        if (refRes.Ok)
        {
            using var refDoc = JsonDocument.Parse(refRes.Stdout);
            parentSha = refDoc.RootElement.TryGetProperty("object", out var obj) ? String(obj, "sha") : null;
            if (!string.IsNullOrWhiteSpace(parentSha))
            {
                var commitJson = await RunUploadAsync(
                    ["api", "--hostname", "github.com", $"repos/{repo}/git/commits/{parentSha}"],
                    ct).ConfigureAwait(false);
                using var commitDoc = JsonDocument.Parse(commitJson);
                baseTreeSha = commitDoc.RootElement.TryGetProperty("tree", out var treeObj) ? String(treeObj, "sha") : null;
            }
        }
        else if (!IsNotFound(refRes.Stderr))
        {
            throw new GitOperationException("image_upload_failed", Error(refRes.Stderr, refRes.ExitCode));
        }

        var safeKey = PullRequestImages.SanitizeFileName(ticketKey);
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var treeEntries = new List<object>(images.Count);
        var planned = new List<(ValidatedImage Image, string RepoPath)>(images.Count);

        for (var i = 0; i < images.Count; i++)
        {
            var image = images[i];
            var blobPayload = JsonSerializer.Serialize(new
            {
                content = Convert.ToBase64String(image.Data),
                encoding = "base64",
            });
            var blobJson = await RunUploadAsync(
                ["api", "--hostname", "github.com", "--method", "POST", $"repos/{repo}/git/blobs", "--input", "-"],
                ct,
                blobPayload).ConfigureAwait(false);
            using var blobDoc = JsonDocument.Parse(blobJson);
            var blobSha = String(blobDoc.RootElement, "sha")
                ?? throw new GitOperationException("image_upload_failed", "GitHub did not return a blob SHA for the uploaded image.");

            var repoPath = $"images/{safeKey}/{stamp}-{(i + 1).ToString(CultureInfo.InvariantCulture)}-{image.FileName}";
            planned.Add((image, repoPath));
            treeEntries.Add(new
            {
                path = repoPath,
                mode = "100644",
                type = "blob",
                sha = blobSha,
            });
        }

        var treePayload = baseTreeSha is null
            ? JsonSerializer.Serialize(new { tree = treeEntries })
            : JsonSerializer.Serialize(new { base_tree = baseTreeSha, tree = treeEntries });

        var treeJson = await RunUploadAsync(
            ["api", "--hostname", "github.com", "--method", "POST", $"repos/{repo}/git/trees", "--input", "-"],
            ct,
            treePayload).ConfigureAwait(false);
        using var treeDoc = JsonDocument.Parse(treeJson);
        var treeSha = String(treeDoc.RootElement, "sha")
            ?? throw new GitOperationException("image_upload_failed", "GitHub did not return a tree SHA for the uploaded images.");

        var commitPayload = JsonSerializer.Serialize(new
        {
            message = $"Add pull request images for {safeKey}",
            tree = treeSha,
            parents = parentSha is null ? Array.Empty<string>() : new[] { parentSha },
        });
        var newCommitJson = await RunUploadAsync(
            ["api", "--hostname", "github.com", "--method", "POST", $"repos/{repo}/git/commits", "--input", "-"],
            ct,
            commitPayload).ConfigureAwait(false);
        using var newCommitDoc = JsonDocument.Parse(newCommitJson);
        var commitSha = String(newCommitDoc.RootElement, "sha")
            ?? throw new GitOperationException("image_upload_failed", "GitHub did not return a commit SHA for the uploaded images.");

        if (parentSha is null)
        {
            var createRefPayload = JsonSerializer.Serialize(new
            {
                @ref = $"refs/heads/{PullRequestImages.AssetBranch}",
                sha = commitSha,
            });
            await RunUploadAsync(
                ["api", "--hostname", "github.com", "--method", "POST", $"repos/{repo}/git/refs", "--input", "-"],
                ct,
                createRefPayload).ConfigureAwait(false);
        }
        else
        {
            var updateRefPayload = JsonSerializer.Serialize(new
            {
                sha = commitSha,
                force = false,
            });
            await RunUploadAsync(
                ["api", "--hostname", "github.com", "--method", "PATCH", $"repos/{repo}/git/refs/heads/{PullRequestImages.AssetBranch}", "--input", "-"],
                ct,
                updateRefPayload).ConfigureAwait(false);
        }

        var uploaded = new List<UploadedImage>(planned.Count);
        foreach (var (image, repoPath) in planned)
        {
            var url = $"https://github.com/{repo}/blob/{commitSha}/{repoPath}?raw=true";
            uploaded.Add(new UploadedImage(image.FileName, image.Alt, url, $"![{image.Alt}]({url})"));
        }

        return uploaded;
    }

    private async Task<string> RunCheckedAsync(string[] args, CancellationToken ct, string? stdin = null)
    {
        var result = await cli.RunAsync("gh", args, stdin, ct).ConfigureAwait(false);
        if (!result.Ok)
        {
            throw new GitOperationException("github_unavailable", Error(result.Stderr, result.ExitCode));
        }

        return result.Stdout;
    }

    private async Task<string> RunUploadAsync(string[] args, CancellationToken ct, string? stdin = null)
    {
        var result = await cli.RunAsync("gh", args, stdin, ct).ConfigureAwait(false);
        if (!result.Ok)
        {
            throw new GitOperationException("image_upload_failed", Error(result.Stderr, result.ExitCode));
        }

        return result.Stdout;
    }

    private static bool IsNotFound(string stderr) =>
        stderr.Contains("404", StringComparison.Ordinal)
        || stderr.Contains("Not Found", StringComparison.OrdinalIgnoreCase);

    private static PullCheckRun[] SortChecks(List<PullCheckRun> runs) =>
        [.. runs.OrderBy(r => PriorityOf(r.Status)).ThenBy(r => r.Workflow ?? "", StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)];

    private static int PriorityOf(string status)
    {
        var index = Array.IndexOf(CheckPriority, status);
        return index >= 0 ? index : CheckPriority.Length;
    }

    private static PullCommit[] ParseCommits(JsonElement pr, string repository, string host)
    {
        if (!pr.TryGetProperty("commits", out var commitsEl) || commitsEl.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<PullCommit>();
        foreach (var item in commitsEl.EnumerateArray())
        {
            var sha = String(item, "oid") ?? "";
            if (sha.Length == 0)
            {
                continue;
            }

            var shortSha = sha.Length > 7 ? sha[..7] : sha;
            string? author = null;
            if (item.TryGetProperty("authors", out var authors) && authors.ValueKind == JsonValueKind.Array)
            {
                var first = authors.EnumerateArray().FirstOrDefault();
                if (first.ValueKind == JsonValueKind.Object)
                {
                    author = String(first, "login") ?? String(first, "name");
                }
            }

            var url = PullRequestRemote.SafeProviderUrl($"https://github.com/{repository}/commit/{sha}", host);
            list.Add(new PullCommit(
                sha,
                shortSha,
                String(item, "messageHeadline") ?? "",
                author,
                String(item, "committedDate"),
                url));
        }

        return [.. list];
    }

    private static PullReviewer[] ParseReviewers(JsonElement pr)
    {
        var byLogin = new Dictionary<string, PullReviewer>(StringComparer.OrdinalIgnoreCase);

        if (pr.TryGetProperty("reviews", out var reviewsEl) && reviewsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var rev in reviewsEl.EnumerateArray())
            {
                if (!rev.TryGetProperty("author", out var authorEl) || authorEl.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var login = String(authorEl, "login");
                var name = String(authorEl, "name") ?? login;
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var state = String(rev, "state") switch
                {
                    "APPROVED" => "Approved",
                    "CHANGES_REQUESTED" => "Changes Requested",
                    "COMMENTED" => "Commented",
                    "DISMISSED" => "Commented",
                    _ => "Pending",
                };

                var key = login ?? name;
                // Keep decisive reviews (Approved / Changes Requested) over later plain comments.
                if (byLogin.TryGetValue(key, out var existing)
                    && state == "Commented"
                    && existing.State is "Approved" or "Changes Requested")
                {
                    continue;
                }

                byLogin[key] = new PullReviewer(name, login, state);
            }
        }

        if (pr.TryGetProperty("reviewRequests", out var reqEl) && reqEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var req in reqEl.EnumerateArray())
            {
                var login = String(req, "login") ?? String(req, "slug");
                var name = String(req, "name") ?? login;
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var key = login ?? name;
                if (!byLogin.ContainsKey(key))
                {
                    byLogin[key] = new PullReviewer(name, login, "Pending");
                }
            }
        }

        return [.. byLogin.Values];
    }

    private static string[] ReadNamedField(JsonElement pr, string propertyName, string fieldName)
    {
        if (!pr.TryGetProperty(propertyName, out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<string>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object && String(item, fieldName) is { Length: > 0 } value)
            {
                list.Add(value);
            }
        }

        return [.. list];
    }

    private static string CheckState(JsonElement check)
    {
        var status = String(check, "status");
        return (status == "COMPLETED" ? String(check, "conclusion") : status ?? String(check, "state")) switch
        {
            "FAILURE" or "ERROR" or "TIMED_OUT" or "ACTION_REQUIRED" or "STARTUP_FAILURE" => "Failed",
            "CANCELLED" or "STALE" => "Cancelled",
            "IN_PROGRESS" => "Running",
            "QUEUED" or "PENDING" or "WAITING" or "REQUESTED" or "EXPECTED" => "Pending",
            "SUCCESS" or "SKIPPED" or "NEUTRAL" => "Passed",
            _ => "Unknown",
        };
    }

    private static string? String(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static bool Bool(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind is JsonValueKind.True or JsonValueKind.False && property.GetBoolean();

    private static int Int(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var n) ? n : 0;
}
