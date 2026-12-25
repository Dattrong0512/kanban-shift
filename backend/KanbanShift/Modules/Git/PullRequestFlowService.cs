using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Git;

internal sealed record PullRequestPrepareDto(
    string Provider,
    string? Host,
    string? Repository,
    string? RemoteName,
    bool CliAvailable,
    string? CliHint,
    string? RemoteError,
    string? SourceBranch,
    string? TargetBranch,
    bool HasChanges,
    bool HasUpstream,
    string? Upstream,
    int Ahead,
    int Behind,
    string DefaultCommitMessage,
    string DefaultTitle,
    string DefaultDescription,
    IReadOnlyList<PullRequestEvidenceDto> Evidence,
    IReadOnlyList<string> TargetBranches);

internal sealed record PullRequestImageInput(
    string? FileName,
    string? Alt,
    string? DataBase64 = null,
    string? EvidenceId = null);

internal sealed record PullRequestFlowRequest(
    string CheckoutId,
    string? CommitMessage,
    string Title,
    string Description,
    string? TargetBranch,
    bool Draft,
    IReadOnlyList<PullRequestImageInput>? Images = null,
    bool AcknowledgeSecrets = false,
    string? PreviewToken = null,
    IReadOnlyList<UploadedImage>? UploadedImages = null);

internal sealed record PullRequestStepResult(
    string Step,
    string Status,
    string? Detail = null,
    string? Error = null,
    string? ErrorCode = null,
    int Ahead = 0,
    int Behind = 0,
    bool Diverged = false,
    IReadOnlyList<string>? SecretWarnings = null,
    bool SecretScanFailed = false,
    string? PreviewToken = null,
    IReadOnlyList<UploadedImage>? UploadedImages = null,
    PullSnapshot? Snapshot = null);

internal static class PullRequestSteps
{
    public const string Commit = "commit";
    public const string Track = "track";
    public const string Sync = "sync";
    public const string Push = "push";
    public const string Upload = "upload";
    public const string Create = "create";

    public static readonly string[] Ordered = [Commit, Track, Sync, Push, Upload, Create];
}

internal sealed class PullRequestFlowService(
    GitService git,
    ICheckoutTickets checkoutTickets,
    IRemoteCliCommand cli,
    PullRequestProviderRegistry providers,
    PullRequestTracker tracker,
    PullRequestEvidence evidence)
{
    private const int MaxTitleLength = 256;
    private const int MaxBodyLength = 65_000;

    public async Task<PullRequestPrepareDto> PrepareAsync(
        ProjectDto project,
        GitCheckout checkout,
        TicketDetailDto ticket,
        DeliveryTextDto? text,
        CancellationToken ct)
    {
        var status = await git.GetStatusAsync(checkout.Path, ct).ConfigureAwait(false);
        var branches = await git.GetBranchesAsync(checkout.Path, project.DefaultBaseBranch, ct).ConfigureAwait(false);
        var localBranch = GitService.FindLocal(branches, status.Branch ?? checkout.Branch);
        var baseBranch = GitService.FindBase(branches);
        var targetBranch = baseBranch?.Remote?.ShortName
            ?? baseBranch?.Name
            ?? project.DefaultBaseBranch
            ?? "main";

        var remoteName = await ResolveRemoteNameAsync(checkout.Path, branches, localBranch, ct).ConfigureAwait(false);
        var providerKind = "unsupported";
        string? host = null;
        string? repository = null;
        string? remoteError = null;
        var cliAvailable = false;
        string? cliHint = null;

        if (remoteName is null)
        {
            remoteError = "No Git remote is configured for this repository.";
        }
        else
        {
            var urlResult = await GetRemoteUrlAsync(checkout.Path, remoteName, ct).ConfigureAwait(false);
            if (!urlResult.Ok || string.IsNullOrWhiteSpace(urlResult.Stdout))
            {
                remoteError = $"Remote '{remoteName}' has no URL configured.";
            }
            else
            {
                try
                {
                    var remote = await PullRequestRemote.ResolveAsync(urlResult.Stdout, cli, ct).ConfigureAwait(false);
                    providerKind = remote.Provider;
                    host = remote.Host;
                    repository = remote.Repository;
                    if (providerKind == "github")
                    {
                        cliAvailable = GitRunner.TryFindGitHubCli() is not null;
                        cliHint = "gh auth login";
                    }
                    else
                    {
                        cliAvailable = GitRunner.TryFindGitLabCli() is not null;
                        cliHint = $"glab auth login --hostname {host}";
                    }
                }
                catch (GitOperationException ex)
                {
                    remoteError = ex.Message;
                }
            }
        }

        var targetOptions = new List<string>();
        if (!string.IsNullOrWhiteSpace(targetBranch))
        {
            targetOptions.Add(targetBranch);
        }

        foreach (var r in branches.Remote)
        {
            if (remoteName is null || string.Equals(r.Remote, remoteName, StringComparison.Ordinal))
            {
                if (!string.Equals(r.ShortName, status.Branch, StringComparison.Ordinal)
                    && !targetOptions.Contains(r.ShortName, StringComparer.Ordinal))
                {
                    targetOptions.Add(r.ShortName);
                }
            }
        }

        var evidenceImages = await evidence.ListImagesAsync(ticket.Id, ct).ConfigureAwait(false);
        var defaultTitle = $"{ticket.IssueKey}: {ticket.Title.Trim()}";
        if (defaultTitle.Length > MaxTitleLength)
        {
            defaultTitle = defaultTitle[..MaxTitleLength].TrimEnd();
        }

        return new PullRequestPrepareDto(
            providerKind,
            host,
            repository,
            remoteName,
            cliAvailable,
            cliHint,
            remoteError,
            status.Branch ?? checkout.Branch,
            targetBranch,
            !status.IsClean,
            localBranch?.Upstream is not null && !localBranch.UpstreamGone,
            localBranch is { UpstreamGone: false } ? localBranch.Upstream : null,
            localBranch?.Ahead ?? status.Ahead,
            localBranch?.Behind ?? status.Behind,
            text?.CommitMessage ?? defaultTitle,
            defaultTitle,
            text?.Description ?? "",
            evidenceImages,
            targetOptions);
    }

    public async Task<PullRequestStepResult> ExecuteStepAsync(
        ProjectDto project,
        GitCheckout checkout,
        TicketDetailDto ticket,
        string step,
        PullRequestFlowRequest request,
        CancellationToken ct)
    {
        if (Array.IndexOf(PullRequestSteps.Ordered, step) < 0)
        {
            throw new GitOperationException("invalid_step", $"Unknown pull request step '{step}'.");
        }

        var remote = await ResolveCheckoutRemoteAsync(project, checkout, ct).ConfigureAwait(false);
        return await ExecuteStepCoreAsync(project, checkout, ticket, remote, step, request, ct).ConfigureAwait(false);
    }

    private async Task<PullRequestStepResult> ExecuteStepCoreAsync(
        ProjectDto project,
        GitCheckout checkout,
        TicketDetailDto ticket,
        RemoteTarget remote,
        string step,
        PullRequestFlowRequest request,
        CancellationToken ct)
    {
        if (checkout.Missing)
        {
            return Failed(step, "missing_checkout", "The checkout folder is missing.");
        }

        if (checkout.Locked is not null)
        {
            return Failed(step, "locked", checkout.Locked);
        }

        if (checkout.Busy is not null)
        {
            return Failed(step, "busy", checkout.Busy);
        }

        if (string.IsNullOrWhiteSpace(checkout.Branch))
        {
            return Failed(step, "detached", "Check out a branch before creating a pull request.");
        }

        try
        {
            return step switch
            {
                PullRequestSteps.Commit => await RunCommitStepAsync(project, checkout, request, ct).ConfigureAwait(false),
                PullRequestSteps.Track => await RunTrackOrPublishStepAsync(project, checkout, request, ct).ConfigureAwait(false),
                PullRequestSteps.Sync => await RunSyncCheckStepAsync(project, checkout, ct).ConfigureAwait(false),
                PullRequestSteps.Push => await RunPushStepAsync(project, checkout, request, ct).ConfigureAwait(false),
                PullRequestSteps.Upload => await RunUploadStepAsync(ticket, remote, request, ct).ConfigureAwait(false),
                PullRequestSteps.Create => await RunCreateStepAsync(project, checkout, ticket, remote, request, ct).ConfigureAwait(false),
                _ => Failed(step, "invalid_step", "Unknown step."),
            };
        }
        catch (WorkspaceException ex)
        {
            return Failed(step, ex.Code, ex.Message);
        }
        catch (GitOperationException ex)
        {
            if (ex.Code is "secrets_detected" or "secret_scan_failed")
            {
                var preview = await TryPreviewPublishAsync(checkout.Path, ct).ConfigureAwait(false);
                return new PullRequestStepResult(
                    step,
                    "failed",
                    Error: ex.Message,
                    ErrorCode: ex.Code,
                    SecretWarnings: preview?.SecretWarnings,
                    SecretScanFailed: preview?.SecretScanFailed ?? ex.Code == "secret_scan_failed",
                    PreviewToken: preview?.PreviewToken);
            }

            return Failed(step, ex.Code, ex.Message);
        }
    }

    private async Task<PullRequestStepResult> RunCommitStepAsync(
        ProjectDto project,
        GitCheckout checkout,
        PullRequestFlowRequest request,
        CancellationToken ct)
    {
        var status = await git.GetStatusAsync(checkout.Path, ct).ConfigureAwait(false);
        if (status.IsClean)
        {
            return new PullRequestStepResult(PullRequestSteps.Commit, "skipped", "Working tree is already clean.");
        }

        if (string.IsNullOrWhiteSpace(request.CommitMessage))
        {
            return Failed(PullRequestSteps.Commit, "message_required", "Enter a commit message for your uncommitted changes.");
        }

        await using (await checkoutTickets.HoldAsync(project.Id, [new(checkout.Path, CheckoutWork.Commit)], ct).ConfigureAwait(false))
        {
            var result = await git.CommitAllAsync(checkout.Path, request.CommitMessage, CancellationToken.None).ConfigureAwait(false);
            if (checkout.TicketId is not null)
            {
                await checkoutTickets.DeliveryChangedAsync(checkout.TicketId, null, CancellationToken.None).ConfigureAwait(false);
            }

            var shortSha = result.Sha.Length > 7 ? result.Sha[..7] : result.Sha;
            return new PullRequestStepResult(PullRequestSteps.Commit, "done", $"Committed {shortSha}.");
        }
    }

    private async Task<PullRequestStepResult> RunTrackOrPublishStepAsync(
        ProjectDto project,
        GitCheckout checkout,
        PullRequestFlowRequest request,
        CancellationToken ct)
    {
        var branches = await git.GetBranchesAsync(checkout.Path, project.DefaultBaseBranch, ct).ConfigureAwait(false);
        var local = GitService.FindLocal(branches, checkout.Branch)
            ?? throw new GitOperationException("unknown_ref", $"Branch '{checkout.Branch}' was not found.");

        if (local.Upstream is not null && !local.UpstreamGone)
        {
            return new PullRequestStepResult(PullRequestSteps.Track, "done", $"Tracking {local.Upstream}.");
        }

        var remoteName = await ResolveRemoteNameAsync(checkout.Path, branches, local, ct).ConfigureAwait(false)
            ?? throw new GitOperationException("no_remote", "No remote is configured for this repository.");

        var remoteHeadRef = "refs/heads/" + checkout.Branch;
        var probe = await GitRunner.RunAsync(
            checkout.Path,
            ["ls-remote", "--heads", "--", remoteName, remoteHeadRef],
            GitRunner.NetworkTimeout,
            readOnly: true,
            ct: ct).ConfigureAwait(false);

        if (!probe.Ok)
        {
            throw new GitOperationException("fetch_failed", $"Could not check remote '{remoteName}': {probe.Message}");
        }

        var remoteExists = probe.Stdout
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(line => line.EndsWith("\t" + remoteHeadRef, StringComparison.Ordinal));

        await using (await checkoutTickets.HoldAsync(project.Id, [new(checkout.Path, CheckoutWork.Commit)], ct).ConfigureAwait(false))
        {
            if (remoteExists)
            {
                await git.FetchAsync(checkout.Path, remoteName, CancellationToken.None).ConfigureAwait(false);
                var target = $"{remoteName}/{checkout.Branch}";
                await git.TrackAsync(checkout.Path, checkout.Branch!, target, CancellationToken.None).ConfigureAwait(false);
                if (checkout.TicketId is not null)
                {
                    await checkoutTickets.DeliveryChangedAsync(checkout.TicketId, null, CancellationToken.None).ConfigureAwait(false);
                }

                return new PullRequestStepResult(PullRequestSteps.Track, "done", $"Tracking existing remote branch {target}.");
            }

            await git.PushAsync(
                checkout.Path,
                remoteName,
                request.AcknowledgeSecrets,
                request.PreviewToken,
                CancellationToken.None).ConfigureAwait(false);

            if (checkout.TicketId is not null)
            {
                await checkoutTickets.DeliveryChangedAsync(checkout.TicketId, null, CancellationToken.None).ConfigureAwait(false);
            }

            return new PullRequestStepResult(PullRequestSteps.Track, "done", $"Published {checkout.Branch} to {remoteName}/{checkout.Branch}.");
        }
    }

    private async Task<PullRequestStepResult> RunSyncCheckStepAsync(
        ProjectDto project,
        GitCheckout checkout,
        CancellationToken ct)
    {
        var (branch, _) = await git.FetchUpstreamAsync(checkout.Path, checkout.Branch!, ct).ConfigureAwait(false);

        if (branch.Behind > 0 && branch.Ahead > 0)
        {
            return new PullRequestStepResult(
                PullRequestSteps.Sync,
                "failed",
                Error: $"This branch and {branch.Upstream} have diverged ({branch.Ahead} ahead, {branch.Behind} behind). Merge or update before pushing. KanbanShift never force-pushes.",
                ErrorCode: "branch_diverged",
                Ahead: branch.Ahead,
                Behind: branch.Behind,
                Diverged: true);
        }

        if (branch.Behind > 0)
        {
            var noun = branch.Behind == 1 ? "commit" : "commits";
            return new PullRequestStepResult(
                PullRequestSteps.Sync,
                "failed",
                Error: $"This branch is {branch.Behind} {noun} behind {branch.Upstream}. Pull or update before pushing. KanbanShift never force-pushes.",
                ErrorCode: "branch_behind",
                Ahead: branch.Ahead,
                Behind: branch.Behind,
                Diverged: false);
        }

        return new PullRequestStepResult(
            PullRequestSteps.Sync,
            "done",
            branch.Ahead > 0
                ? $"Up to date with {branch.Upstream} ({branch.Ahead} commit{(branch.Ahead == 1 ? "" : "s")} to push)."
                : $"In sync with {branch.Upstream}.",
            Ahead: branch.Ahead,
            Behind: 0);
    }

    private async Task<PullRequestStepResult> RunPushStepAsync(
        ProjectDto project,
        GitCheckout checkout,
        PullRequestFlowRequest request,
        CancellationToken ct)
    {
        var branches = await git.GetBranchesAsync(checkout.Path, project.DefaultBaseBranch, ct).ConfigureAwait(false);
        var local = GitService.FindLocal(branches, checkout.Branch)
            ?? throw new GitOperationException("unknown_ref", $"Branch '{checkout.Branch}' was not found.");

        if (local.Behind > 0)
        {
            return new PullRequestStepResult(
                PullRequestSteps.Push,
                "failed",
                Error: $"This branch is {local.Behind} commit(s) behind {local.Upstream}. Pull or update before pushing. KanbanShift never force-pushes.",
                ErrorCode: local.Ahead > 0 ? "branch_diverged" : "branch_behind",
                Ahead: local.Ahead,
                Behind: local.Behind,
                Diverged: local.Ahead > 0);
        }

        if (local.Upstream is not null && !local.UpstreamGone && local.Ahead == 0)
        {
            return new PullRequestStepResult(PullRequestSteps.Push, "done", $"Already pushed to {local.Upstream}.");
        }

        await using (await checkoutTickets.HoldAsync(project.Id, [new(checkout.Path, CheckoutWork.Commit)], ct).ConfigureAwait(false))
        {
            var result = await git.PushAsync(
                checkout.Path,
                null,
                request.AcknowledgeSecrets,
                request.PreviewToken,
                CancellationToken.None).ConfigureAwait(false);

            if (checkout.TicketId is not null)
            {
                await checkoutTickets.DeliveryChangedAsync(checkout.TicketId, null, CancellationToken.None).ConfigureAwait(false);
            }

            return new PullRequestStepResult(PullRequestSteps.Push, "done", $"Pushed to {result.Remote}/{result.Branch}.");
        }
    }

    private async Task<PullRequestStepResult> RunUploadStepAsync(
        TicketDetailDto ticket,
        RemoteTarget remote,
        PullRequestFlowRequest request,
        CancellationToken ct)
    {
        var inputs = request.Images ?? [];
        if (inputs.Count == 0)
        {
            return new PullRequestStepResult(PullRequestSteps.Upload, "skipped", "No images attached.", UploadedImages: []);
        }

        PullRequestImages.ValidateCount(inputs.Count);
        var validated = new List<ValidatedImage>(inputs.Count);

        foreach (var item in inputs)
        {
            if (!string.IsNullOrWhiteSpace(item.EvidenceId))
            {
                var found = await evidence.ReadImageAsync(ticket.Id, item.EvidenceId, ct).ConfigureAwait(false)
                    ?? throw new GitOperationException("evidence_missing", $"Evidence image '{item.FileName ?? item.EvidenceId}' is no longer available.");
                validated.Add(PullRequestImages.Validate(found.Data, item.FileName ?? found.FileName, item.Alt ?? found.FileName));
            }
            else if (!string.IsNullOrWhiteSpace(item.DataBase64))
            {
                var bytes = PullRequestImages.DecodeBase64(item.DataBase64);
                validated.Add(PullRequestImages.Validate(bytes, item.FileName, item.Alt));
            }
            else
            {
                throw new GitOperationException("invalid_image", "Each image must provide file data or an evidence screenshot.");
            }
        }

        var provider = providers.Get(remote.Provider);
        var uploaded = await provider.UploadImagesAsync(remote, validated, ticket.IssueKey, ct).ConfigureAwait(false);

        var targetNote = remote.Provider == "github"
            ? $"Uploaded {uploaded.Count} image{(uploaded.Count == 1 ? "" : "s")} to {PullRequestImages.AssetBranch}."
            : $"Uploaded {uploaded.Count} image{(uploaded.Count == 1 ? "" : "s")} to GitLab.";

        return new PullRequestStepResult(PullRequestSteps.Upload, "done", targetNote, UploadedImages: uploaded);
    }

    private async Task<PullRequestStepResult> RunCreateStepAsync(
        ProjectDto project,
        GitCheckout checkout,
        TicketDetailDto ticket,
        RemoteTarget remote,
        PullRequestFlowRequest request,
        CancellationToken ct)
    {
        var title = request.Title?.Trim() ?? "";
        var description = request.Description ?? "";

        if (string.IsNullOrWhiteSpace(title) || title.Length > MaxTitleLength)
        {
            return Failed(PullRequestSteps.Create, "pr_invalid", $"Enter a title up to {MaxTitleLength} characters.");
        }

        if (description.Length > MaxBodyLength)
        {
            return Failed(PullRequestSteps.Create, "pr_invalid", $"Description must be at most {MaxBodyLength} characters.");
        }

        var branches = await git.GetBranchesAsync(checkout.Path, project.DefaultBaseBranch, ct).ConfigureAwait(false);
        var baseBranch = GitService.FindBase(branches);
        var targetBranch = !string.IsNullOrWhiteSpace(request.TargetBranch)
            ? request.TargetBranch.Trim()
            : baseBranch?.Remote?.ShortName ?? baseBranch?.Name ?? project.DefaultBaseBranch ?? "main";

        if (string.Equals(targetBranch, checkout.Branch, StringComparison.Ordinal))
        {
            return Failed(PullRequestSteps.Create, "pr_invalid", "Target branch must be different from the source branch.");
        }

        var finalBody = PullRequestImages.AppendMarkdown(description, request.UploadedImages ?? []);
        var provider = providers.Get(remote.Provider);
        var created = await provider.CreateAsync(
            remote,
            new CreatePullRequestInput(checkout.Branch!, targetBranch, title, finalBody, request.Draft),
            ct).ConfigureAwait(false);

        var tracked = await tracker.SaveSnapshotAsync(ticket.Id, project.Id, checkout.Branch!, remote, created, ct).ConfigureAwait(false);
        var noun = remote.Provider == "gitlab" ? "merge request" : "pull request";
        return new PullRequestStepResult(
            PullRequestSteps.Create,
            "done",
            $"Created {noun} #{tracked.Number}.",
            Snapshot: tracked);
    }

    internal async Task<RemoteTarget> ResolveCheckoutRemoteAsync(ProjectDto project, GitCheckout checkout, CancellationToken ct)
    {
        var branches = await git.GetBranchesAsync(checkout.Path, project.DefaultBaseBranch, ct).ConfigureAwait(false);
        var local = GitService.FindLocal(branches, checkout.Branch);
        var remoteName = await ResolveRemoteNameAsync(checkout.Path, branches, local, ct).ConfigureAwait(false)
            ?? throw new GitOperationException("no_remote", "No Git remote is configured for this repository.");

        var urlResult = await GetRemoteUrlAsync(checkout.Path, remoteName, ct).ConfigureAwait(false);
        if (!urlResult.Ok || string.IsNullOrWhiteSpace(urlResult.Stdout))
        {
            throw new GitOperationException("remote_missing", $"Remote '{remoteName}' has no URL configured.");
        }

        return await PullRequestRemote.ResolveAsync(urlResult.Stdout, cli, ct).ConfigureAwait(false);
    }

    private static async Task<GitResult> GetRemoteUrlAsync(string path, string remoteName, CancellationToken ct)
    {
        var configured = await GitRunner.RunAsync(path, ["config", "--get", $"remote.{remoteName}.url"], readOnly: true, ct: ct).ConfigureAwait(false);
        if (configured.Ok && !string.IsNullOrWhiteSpace(configured.Stdout))
        {
            return configured;
        }

        return await GitRunner.RunAsync(path, ["remote", "get-url", "--", remoteName], readOnly: true, ct: ct).ConfigureAwait(false);
    }

    private async Task<string?> ResolveRemoteNameAsync(string path, BranchList branches, BranchInfo? localBranch, CancellationToken ct)
    {
        if (localBranch?.Upstream is { } upstream)
        {
            var matched = branches.Remote.FirstOrDefault(r => string.Equals(r.Name, upstream, StringComparison.Ordinal));
            if (matched is not null)
            {
                return matched.Remote;
            }

            var slash = upstream.IndexOf('/', StringComparison.Ordinal);
            if (slash > 0)
            {
                return upstream[..slash];
            }
        }

        return await git.DefaultRemoteAsync(path, ct).ConfigureAwait(false);
    }

    private async Task<PublishPreview?> TryPreviewPublishAsync(string path, CancellationToken ct)
    {
        try
        {
            return await git.PreviewPublishAsync(path, null, ct).ConfigureAwait(false);
        }
        catch (GitOperationException)
        {
            return null;
        }
    }

    private static PullRequestStepResult Failed(string step, string code, string error) =>
        new(step, "failed", Error: error, ErrorCode: code);
}
