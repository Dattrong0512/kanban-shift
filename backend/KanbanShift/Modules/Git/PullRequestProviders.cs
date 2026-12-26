using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KanbanShift.Infrastructure.Processes;

namespace KanbanShift.Modules.Git;

internal sealed record RemoteTarget(string Provider, string Host, string Repository);

internal sealed record RemoteCliResult(int ExitCode, string Stdout, string Stderr, bool TimedOut = false)
{
    public bool Ok => !TimedOut && ExitCode == 0;
}

internal interface IRemoteCliCommand
{
    Task<RemoteCliResult> RunAsync(string cli, string[] args, string? stdin = null, CancellationToken ct = default);
}

internal sealed class RemoteCliCommand(ProcessLauncher launcher) : IRemoteCliCommand
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(45);

    /// <summary>An image can have 10 MB, and the upload speed of a home connection is low.</summary>
    private static readonly TimeSpan UploadTimeout = TimeSpan.FromMinutes(5);

    public async Task<RemoteCliResult> RunAsync(string cli, string[] args, string? stdin = null, CancellationToken ct = default)
    {
        var timeout = stdin?.Length > 100_000 || args.Contains("--form") ? UploadTimeout : RequestTimeout;
        string executable;
        Dictionary<string, string> env;

        if (string.Equals(cli, "gh", StringComparison.OrdinalIgnoreCase))
        {
            executable = GitRunner.FindGitHubCli();
            env = new Dictionary<string, string>
            {
                ["GH_PROMPT_DISABLED"] = "1",
                ["GH_NO_UPDATE_NOTIFIER"] = "1",
            };
        }
        else if (string.Equals(cli, "glab", StringComparison.OrdinalIgnoreCase))
        {
            var host = HostFromArgs(args);
            executable = GitRunner.FindGitLabCli(host);
            env = new Dictionary<string, string>
            {
                ["GLAB_CHECK_UPDATE"] = "false",
                ["NO_PROMPT"] = "1",
                ["GITLAB_PROMPT_DISABLED"] = "1",
            };
        }
        else
        {
            throw new GitOperationException("invalid_cli", "Unsupported pull request CLI.");
        }

        var spec = new ProcessSpec(executable, args, AppContext.BaseDirectory, cli, env, RedirectStdin: stdin is not null);

        if (stdin is null)
        {
            var output = await launcher.RunToEndAsync(spec, timeout, ct).ConfigureAwait(false);
            return new RemoteCliResult(output.ExitCode ?? -1, output.Stdout, output.Stderr, output.TimedOut);
        }

        await using var managed = await launcher.StartAsync(spec, ct).ConfigureAwait(false);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        var stdoutTask = managed.Process.StandardOutput.ReadToEndAsync(cts.Token);
        var stderrTask = managed.Process.StandardError.ReadToEndAsync(cts.Token);

        try
        {
            var bytes = Encoding.UTF8.GetBytes(stdin);
            await managed.Process.StandardInput.BaseStream.WriteAsync(bytes, cts.Token).ConfigureAwait(false);
            await managed.Process.StandardInput.BaseStream.FlushAsync(cts.Token).ConfigureAwait(false);
            managed.Process.StandardInput.Close();
        }
        catch (IOException)
        {
            // Process exited early; exit code and stderr carry the reason.
        }

        try
        {
            await managed.Process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return new RemoteCliResult(
                managed.Process.ExitCode,
                await stdoutTask.ConfigureAwait(false),
                await stderrTask.ConfigureAwait(false),
                false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await managed.KillAsync().ConfigureAwait(false);
            return new RemoteCliResult(-1, "", "", true);
        }
    }

    private static string? HostFromArgs(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--hostname")
            {
                return args[i + 1];
            }
        }

        return null;
    }
}

internal sealed record CreatePullRequestInput(
    string SourceBranch,
    string TargetBranch,
    string Title,
    string Body,
    bool Draft);

internal interface IPullRequestProvider
{
    string Kind { get; }

    Task<PullSnapshot> FetchAsync(RemoteTarget remote, PullSnapshot previous, CancellationToken ct);

    Task<PullSnapshot> CreateAsync(RemoteTarget remote, CreatePullRequestInput input, CancellationToken ct);

    Task<IReadOnlyList<UploadedImage>> UploadImagesAsync(
        RemoteTarget remote,
        IReadOnlyList<ValidatedImage> images,
        string ticketKey,
        CancellationToken ct);
}

internal sealed class PullRequestProviderRegistry(IEnumerable<IPullRequestProvider> providers)
{
    private readonly Dictionary<string, IPullRequestProvider> _providers =
        providers.ToDictionary(p => p.Kind, StringComparer.OrdinalIgnoreCase);

    public IPullRequestProvider Get(string provider) =>
        _providers.TryGetValue(provider, out var found)
            ? found
            : throw new GitOperationException("unsupported_remote", $"Unsupported pull request provider '{provider}'.");
}

internal static partial class PullRequestRemote
{
    [GeneratedRegex(@"^https://([A-Za-z0-9.-]+)/(.+?)(?:\.git)?/?$", RegexOptions.CultureInvariant)]
    private static partial Regex HttpsPattern();

    [GeneratedRegex(@"^git@([A-Za-z0-9.-]+):(.+?)(?:\.git)?/?$", RegexOptions.CultureInvariant)]
    private static partial Regex ScpPattern();

    [GeneratedRegex(@"^ssh://git@([A-Za-z0-9.-]+)(?::\d+)?/(.+?)(?:\.git)?/?$", RegexOptions.CultureInvariant)]
    private static partial Regex SshPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex SegmentPattern();

    internal static (string Host, string Repository) ParseUrl(string remoteUrl)
    {
        var trimmed = remoteUrl.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new GitOperationException("unsupported_remote", "Configure a GitHub or GitLab origin remote for this branch.");
        }

        Match match;
        if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (trimmed.Contains('@', StringComparison.Ordinal))
            {
                throw new GitOperationException("unsupported_remote", "Use an HTTPS or SSH remote without embedded credentials.");
            }

            match = HttpsPattern().Match(trimmed);
        }
        else if (trimmed.StartsWith("git@", StringComparison.OrdinalIgnoreCase))
        {
            match = ScpPattern().Match(trimmed);
        }
        else if (trimmed.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase))
        {
            match = SshPattern().Match(trimmed);
        }
        else
        {
            throw new GitOperationException("unsupported_remote", "Use a GitHub or GitLab HTTPS or SSH remote without embedded credentials.");
        }

        if (!match.Success)
        {
            throw new GitOperationException("unsupported_remote", "Use a GitHub or GitLab HTTPS or SSH remote without embedded credentials.");
        }

        var host = match.Groups[1].Value.ToLowerInvariant();
        if (!host.Contains('.', StringComparison.Ordinal)
            || host.StartsWith('.')
            || host.EndsWith('.')
            || host.StartsWith('-')
            || host.EndsWith('-')
            || host.Contains("..", StringComparison.Ordinal))
        {
            throw new GitOperationException("unsupported_remote", "Remote host name is not valid.");
        }

        var path = match.Groups[2].Value.Trim('/');
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^4];
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2)
        {
            throw new GitOperationException("unsupported_remote", "Remote URL must include an owner and repository name.");
        }

        foreach (var segment in segments)
        {
            if (segment is "." or ".." || !SegmentPattern().IsMatch(segment))
            {
                throw new GitOperationException("unsupported_remote", "Remote repository path contains invalid characters.");
            }
        }

        return (host, string.Join('/', segments));
    }

    internal static async Task<RemoteTarget> ResolveAsync(string remoteUrl, IRemoteCliCommand cli, CancellationToken ct)
    {
        var (host, repository) = ParseUrl(remoteUrl);

        if (string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase))
        {
            if (repository.Split('/').Length != 2)
            {
                throw new GitOperationException("unsupported_remote", "Use a GitHub.com owner/repository remote.");
            }

            return new RemoteTarget("github", "github.com", repository);
        }

        if (host.Contains("gitlab", StringComparison.OrdinalIgnoreCase))
        {
            return new RemoteTarget("gitlab", host, repository);
        }

        // Self-hosted GitLab without "gitlab" in the hostname: ask glab whether it knows this host.
        try
        {
            var probe = await cli.RunAsync("glab", ["auth", "status", "--hostname", host], ct: ct).ConfigureAwait(false);
            if (probe.Ok)
            {
                return new RemoteTarget("gitlab", host, repository);
            }
        }
        catch (Exception ex) when (ex is GitOperationException or Win32Exception or IOException)
        {
            // glab missing or host unknown.
        }

        throw new GitOperationException(
            "unsupported_remote",
            $"Unsupported remote host '{host}'. Use GitHub.com or sign in to your GitLab host with glab auth login --hostname {host}.");
    }

    /// <summary>Only https links of the known provider host may reach the web app.</summary>
    internal static string? SafeProviderUrl(string? raw, string host)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return uri.AbsoluteUri;
    }
}

internal sealed class GitLabProvider(IRemoteCliCommand cli) : IPullRequestProvider
{
    private static readonly string[] CheckPriority = ["Failed", "Cancelled", "Running", "Pending", "Unknown", "Passed"];

    public string Kind => "gitlab";

    public async Task<PullSnapshot> FetchAsync(RemoteTarget remote, PullSnapshot previous, CancellationToken ct)
    {
        var encoded = Uri.EscapeDataString(remote.Repository);
        var iid = previous.Number;

        if (iid is null)
        {
            var query = $"projects/{encoded}/merge_requests?source_branch={Uri.EscapeDataString(previous.Branch)}&state=all&order_by=created_at&sort=desc&per_page=20";
            var listJson = await RunCheckedAsync(remote.Host, ["api", "--hostname", remote.Host, query], ct).ConfigureAwait(false);
            using var listDoc = JsonDocument.Parse(listJson);
            var entries = listDoc.RootElement.ValueKind == JsonValueKind.Array
                ? listDoc.RootElement.EnumerateArray().ToArray()
                : [];

            if (entries.Length == 0)
            {
                return new PullSnapshot(remote.Repository, previous.Branch)
                {
                    Provider = Kind,
                    Host = remote.Host,
                    SourceBranch = previous.Branch,
                };
            }

            var opened = entries.FirstOrDefault(e => string.Equals(GetString(e, "state"), "opened", StringComparison.OrdinalIgnoreCase));
            var picked = opened.ValueKind == JsonValueKind.Undefined ? entries[0] : opened;
            iid = GetInt(picked, "iid");
            if (iid is null)
            {
                return new PullSnapshot(remote.Repository, previous.Branch)
                {
                    Provider = Kind,
                    Host = remote.Host,
                    SourceBranch = previous.Branch,
                };
            }
        }

        var mrJson = await RunCheckedAsync(
            remote.Host,
            ["api", "--hostname", remote.Host, $"projects/{encoded}/merge_requests/{iid.Value.ToString(CultureInfo.InvariantCulture)}"],
            ct).ConfigureAwait(false);
        using var mrDoc = JsonDocument.Parse(mrJson);
        var mr = mrDoc.RootElement;

        var approvedBy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var approved = false;
        var approvalsRes = await TryRunAsync(
            ["api", "--hostname", remote.Host, $"projects/{encoded}/merge_requests/{iid.Value.ToString(CultureInfo.InvariantCulture)}/approvals"],
            ct).ConfigureAwait(false);
        if (approvalsRes is not null)
        {
            try
            {
                using var appDoc = JsonDocument.Parse(approvalsRes);
                var appRoot = appDoc.RootElement;
                approved = GetBool(appRoot, "approved");
                if (appRoot.TryGetProperty("approved_by", out var by) && by.ValueKind == JsonValueKind.Array)
                {
                    foreach (var entry in by.EnumerateArray())
                    {
                        if (entry.TryGetProperty("user", out var user) && GetString(user, "username") is { } username)
                        {
                            approvedBy.Add(username);
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Approvals endpoint varies by GitLab tier; keep MR data.
            }
        }

        var commits = new List<PullCommit>();
        var commitsRes = await TryRunAsync(
            ["api", "--hostname", remote.Host, $"projects/{encoded}/merge_requests/{iid.Value.ToString(CultureInfo.InvariantCulture)}/commits"],
            ct).ConfigureAwait(false);
        if (commitsRes is not null)
        {
            try
            {
                using var commitsDoc = JsonDocument.Parse(commitsRes);
                if (commitsDoc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in commitsDoc.RootElement.EnumerateArray())
                    {
                        var sha = GetString(item, "id") ?? "";
                        if (sha.Length == 0)
                        {
                            continue;
                        }

                        var shortSha = GetString(item, "short_id") ?? (sha.Length > 7 ? sha[..7] : sha);
                        commits.Add(new PullCommit(
                            sha,
                            shortSha,
                            GetString(item, "title") ?? "",
                            GetString(item, "author_name"),
                            GetString(item, "committed_date") ?? GetString(item, "created_at"),
                            PullRequestRemote.SafeProviderUrl(GetString(item, "web_url"), remote.Host)));
                    }
                }
            }
            catch (JsonException)
            {
                // Keep MR data if commits payload cannot be parsed.
            }
        }

        string? pipelineStatus = null;
        string? pipelineUrl = null;
        var checkRuns = new List<PullCheckRun>();

        if (mr.TryGetProperty("head_pipeline", out var pipeline) && pipeline.ValueKind == JsonValueKind.Object)
        {
            pipelineStatus = MapJobStatus(GetString(pipeline, "status"));
            pipelineUrl = PullRequestRemote.SafeProviderUrl(GetString(pipeline, "web_url"), remote.Host);
            var pipelineId = GetLong(pipeline, "id");
            if (pipelineId is not null)
            {
                var jobsRes = await TryRunAsync(
                    ["api", "--hostname", remote.Host, $"projects/{encoded}/pipelines/{pipelineId.Value.ToString(CultureInfo.InvariantCulture)}/jobs?per_page=100"],
                    ct).ConfigureAwait(false);
                if (jobsRes is not null)
                {
                    try
                    {
                        using var jobsDoc = JsonDocument.Parse(jobsRes);
                        if (jobsDoc.RootElement.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var job in jobsDoc.RootElement.EnumerateArray())
                            {
                                var jobStatus = MapJobStatus(GetString(job, "status"));
                                checkRuns.Add(new PullCheckRun(
                                    GetString(job, "name") ?? "Job",
                                    GetString(job, "stage"),
                                    jobStatus,
                                    GetString(job, "started_at"),
                                    GetString(job, "finished_at"),
                                    PullRequestRemote.SafeProviderUrl(GetString(job, "web_url"), remote.Host)));
                            }
                        }
                    }
                    catch (JsonException)
                    {
                        // Keep pipeline status even if jobs payload fails to parse.
                    }
                }
            }
        }

        var orderedChecks = SortChecks(checkRuns);
        var statuses = orderedChecks.Select(c => c.Status).ToHashSet(StringComparer.Ordinal);
        if (statuses.Count == 0 && pipelineStatus is not null)
        {
            statuses.Add(pipelineStatus);
        }

        var overallChecks = CheckPriority.FirstOrDefault(statuses.Contains) ?? "Unknown";
        var failed = orderedChecks
            .Where(c => c.Status == "Failed")
            .Select(c => new FailedCheck(c.Name, c.Url))
            .ToArray();

        var isDraft = GetBool(mr, "draft") || GetBool(mr, "work_in_progress");
        var rawState = GetString(mr, "state");
        var state = rawState switch
        {
            "opened" => isDraft ? "Draft" : "Open",
            "merged" => "Merged",
            "closed" => "Closed",
            _ => "Unknown",
        };

        var reviewers = new List<PullReviewer>();
        var seenReviewers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (mr.TryGetProperty("reviewers", out var revArray) && revArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in revArray.EnumerateArray())
            {
                var login = GetString(r, "username");
                var name = GetString(r, "name") ?? login ?? "Reviewer";
                var key = login ?? name;
                if (seenReviewers.Add(key))
                {
                    var revState = login is not null && approvedBy.Contains(login) ? "Approved" : "Pending";
                    reviewers.Add(new PullReviewer(name, login, revState));
                }
            }
        }

        foreach (var approver in approvedBy)
        {
            if (seenReviewers.Add(approver))
            {
                reviewers.Add(new PullReviewer(approver, approver, "Approved"));
            }
        }

        string? reviewDecision = approved || approvedBy.Count > 0
            ? "Approved"
            : reviewers.Count > 0
                ? "Review Required"
                : null;

        var hasConflicts = GetBool(mr, "has_conflicts")
            || string.Equals(GetString(mr, "detailed_merge_status"), "conflict", StringComparison.OrdinalIgnoreCase);
        var mergeable = hasConflicts
            ? "Conflicting"
            : string.Equals(GetString(mr, "detailed_merge_status"), "mergeable", StringComparison.OrdinalIgnoreCase)
                ? "Mergeable"
                : "Unknown";

        var number = GetInt(mr, "iid") ?? iid.Value;
        var mrUrl = PullRequestRemote.SafeProviderUrl(GetString(mr, "web_url"), remote.Host)
            ?? $"https://{remote.Host}/{remote.Repository}/-/merge_requests/{number.ToString(CultureInfo.InvariantCulture)}";

        var author = mr.TryGetProperty("author", out var authorEl) && authorEl.ValueKind == JsonValueKind.Object
            ? GetString(authorEl, "username") ?? GetString(authorEl, "name")
            : null;

        var changedFiles = ParseChangesCount(GetString(mr, "changes_count"));

        return new PullSnapshot(
            remote.Repository,
            previous.Branch,
            number,
            mrUrl,
            state,
            reviewDecision,
            GetString(mr, "sha"),
            overallChecks,
            failed)
        {
            Provider = Kind,
            Host = remote.Host,
            Title = GetString(mr, "title"),
            Body = GetString(mr, "description"),
            Draft = isDraft,
            Author = author,
            SourceBranch = GetString(mr, "source_branch") ?? previous.Branch,
            TargetBranch = GetString(mr, "target_branch"),
            CreatedAt = GetString(mr, "created_at"),
            UpdatedAt = GetString(mr, "updated_at"),
            CommitCount = commits.Count,
            ChangedFiles = changedFiles,
            Labels = ReadStringArray(mr, "labels"),
            Assignees = ReadUserNames(mr, "assignees"),
            Reviewers = [.. reviewers],
            Mergeable = mergeable,
            HasConflicts = hasConflicts,
            CheckRuns = orderedChecks,
            Commits = [.. commits],
            PipelineStatus = pipelineStatus,
            PipelineUrl = pipelineUrl,
        };
    }

    public async Task<PullSnapshot> CreateAsync(RemoteTarget remote, CreatePullRequestInput input, CancellationToken ct)
    {
        var encoded = Uri.EscapeDataString(remote.Repository);
        var title = input.Title.Trim();
        if (input.Draft && !title.StartsWith("Draft:", StringComparison.OrdinalIgnoreCase))
        {
            title = "Draft: " + title;
        }

        var payload = JsonSerializer.Serialize(new
        {
            source_branch = input.SourceBranch,
            target_branch = input.TargetBranch,
            title,
            description = input.Body,
        });

        var json = await RunCheckedAsync(
            remote.Host,
            ["api", "--hostname", remote.Host, "--method", "POST", $"projects/{encoded}/merge_requests", "--input", "-"],
            ct,
            payload).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(json);
        var iid = GetInt(doc.RootElement, "iid")
            ?? throw new GitOperationException("pr_failed", "GitLab did not return a merge request number.");

        var seed = new PullSnapshot(remote.Repository, input.SourceBranch, iid)
        {
            Provider = Kind,
            Host = remote.Host,
        };
        return await FetchAsync(remote, seed, ct).ConfigureAwait(false);
    }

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
        var encoded = Uri.EscapeDataString(remote.Repository);
        var tempDir = Path.Combine(Path.GetTempPath(), "kanbanshift-glab-uploads-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var uploaded = new List<UploadedImage>(images.Count);
            var index = 0;

            foreach (var image in images)
            {
                index++;
                var tempFile = Path.Combine(tempDir, $"{index}-{image.FileName}");
                await File.WriteAllBytesAsync(tempFile, image.Data, ct).ConfigureAwait(false);

                var res = await cli.RunAsync(
                    "glab",
                    ["api", "--hostname", remote.Host, "--method", "POST", $"projects/{encoded}/uploads", "--form", $"file=@{tempFile}"],
                    ct: ct).ConfigureAwait(false);

                if (!res.Ok)
                {
                    throw new GitOperationException("image_upload_failed", FormatError(remote.Host, res.Stderr, res.ExitCode));
                }

                using var doc = JsonDocument.Parse(res.Stdout);
                var root = doc.RootElement;
                var relUrl = GetString(root, "url");
                var fullPath = GetString(root, "full_path");
                var markdown = GetString(root, "markdown");

                string? targetLink = null;
                string? safeUrl = null;

                if (!string.IsNullOrWhiteSpace(relUrl))
                {
                    if (relUrl.StartsWith("/uploads/", StringComparison.Ordinal) || relUrl.StartsWith("/-/", StringComparison.Ordinal))
                    {
                        targetLink = relUrl;
                        safeUrl = $"https://{remote.Host}/{remote.Repository}{relUrl}";
                    }
                    else
                    {
                        safeUrl = PullRequestRemote.SafeProviderUrl(relUrl, remote.Host);
                        targetLink = safeUrl;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(fullPath) && fullPath.StartsWith('/'))
                {
                    targetLink = fullPath;
                    safeUrl = $"https://{remote.Host}{fullPath}";
                }

                if (targetLink is null || safeUrl is null)
                {
                    throw new GitOperationException("image_upload_failed", "GitLab upload did not return a usable image URL.");
                }

                var finalMarkdown = !string.IsNullOrWhiteSpace(image.Alt)
                    ? $"![{image.Alt}]({targetLink})"
                    : !string.IsNullOrWhiteSpace(markdown)
                        ? markdown
                        : $"![{image.FileName}]({targetLink})";

                uploaded.Add(new UploadedImage(image.FileName, image.Alt, safeUrl, finalMarkdown));
            }

            return uploaded;
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch (IOException)
            {
                // Best-effort cleanup of temp upload folder.
            }
        }
    }

    private async Task<string> RunCheckedAsync(string host, string[] args, CancellationToken ct, string? stdin = null)
    {
        var result = await cli.RunAsync("glab", args, stdin, ct).ConfigureAwait(false);
        if (!result.Ok)
        {
            throw new GitOperationException("gitlab_unavailable", FormatError(host, result.Stderr, result.ExitCode));
        }

        return result.Stdout;
    }

    private async Task<string?> TryRunAsync(string[] args, CancellationToken ct)
    {
        var result = await cli.RunAsync("glab", args, ct: ct).ConfigureAwait(false);
        return result.Ok ? result.Stdout : null;
    }

    internal static string FormatError(string host, string stderr, int? exitCode)
    {
        if (stderr.Contains("429", StringComparison.Ordinal) || stderr.Contains("rate limit", StringComparison.OrdinalIgnoreCase))
        {
            return "GitLab rate limit reached. Refresh later.";
        }

        if (exitCode == 4
            || stderr.Contains("401", StringComparison.Ordinal)
            || stderr.Contains("glab auth login", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("not logged in", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("invalid token", StringComparison.OrdinalIgnoreCase))
        {
            return $"Sign in using glab auth login --hostname {host}, then refresh.";
        }

        return "GitLab request failed. Check connectivity, project access and the published branch, then refresh.";
    }

    internal static string MapJobStatus(string? status) =>
        status?.ToLowerInvariant() switch
        {
            "failed" => "Failed",
            "canceled" or "cancelled" => "Cancelled",
            "running" => "Running",
            "pending" or "created" or "waiting_for_resource" or "preparing" or "scheduled" or "manual" => "Pending",
            "success" or "skipped" => "Passed",
            _ => "Unknown",
        };

    private static PullCheckRun[] SortChecks(List<PullCheckRun> runs) =>
        [.. runs.OrderBy(r => PriorityOf(r.Status)).ThenBy(r => r.Workflow ?? "", StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)];

    private static int PriorityOf(string status)
    {
        var index = Array.IndexOf(CheckPriority, status);
        return index >= 0 ? index : CheckPriority.Length;
    }

    private static int ParseChangesCount(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return 0;
        }

        var digits = new string(raw.TakeWhile(char.IsDigit).ToArray());
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    private static string[] ReadStringArray(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return [.. prop.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).Where(s => s.Length > 0)];
    }

    private static string[] ReadUserNames(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return [.. prop.EnumerateArray()
            .Where(e => e.ValueKind == JsonValueKind.Object)
            .Select(e => GetString(e, "username") ?? GetString(e, "name"))
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!)];
    }

    private static string? GetString(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static bool GetBool(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind is JsonValueKind.True or JsonValueKind.False && property.GetBoolean();

    private static int? GetInt(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var n) ? n : null;

    private static long? GetLong(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out var n) ? n : null;
}
