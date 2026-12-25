using System.Globalization;
using System.Text;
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
    string? StartFromStep = null,
    IReadOnlyList<UploadedImage>? UploadedImages = null);

internal sealed record PullRequestStepState(
    string Step,
    string Label,
    string Status,
    string? Detail = null,
    string? Error = null,
    string? ErrorCode = null);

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

internal sealed record PullRequestFlowResult(
    bool Succeeded,
    IReadOnlyList<PullRequestStepState> Steps,
    string? FailedStep = null,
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

    public static string LabelOf(string step, string provider) => step switch
    {
        Commit => "Commit local changes",
        Track => "Ensure remote branch tracking",
        Sync => "Fetch and check sync",
        Push => "Push branch",
        Upload => "Upload images",
        Create => provider == "gitlab" ? "Create merge request" : "Create pull request",
        _ => step,
    };
}

internal sealed class PullRequestFlowService(
    GitService git,
    ICheckoutTickets checkoutTickets,
    IRemoteCliCommand cli,
    PullRequestProviderRegistry providers,
    PullRequestTracker tracker,
    PullRequestEvidence evidence)
{
    private const int SummaryLimit = 300;
    private const int MaxTitleLength = 256;
    private const int MaxBodyLength = 65_000;

    public async Task<PullRequestPrepareDto> PrepareAsync(
        ProjectDto project,
        GitCheckout checkout,
        TicketDetailDto ticket,
        WorkflowDto? workflow,
        CancellationToken ct)
    {
        var status = await git.GetStatusAsync(checkout.Path, ct).ConfigureAwait(false);
        var branches = await git.GetBranchesAsync(checkout.Path, project.DefaultBaseBranch, ct).ConfigureAwait(false);
        var localBranch = GitService.FindLocal(branches, status.Branch ?? checkout.Branch);
        var baseBranch = GitService.FindBase(branches);
        var targetBranch = baseBranch?.Remote?.ShortName
            ?? baseBranch?.Name
            ?? workflow?.BaseBranch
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

        var defaultCommitMessage = BuildCommitMessage(ticket, workflow);
        var defaultDescription = BuildDescription(ticket, workflow, status.Branch ?? checkout.Branch, targetBranch);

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
            defaultCommitMessage,
            defaultTitle,
            defaultDescription,
            evidenceImages,
            targetOptions);
    }

    public async Task<PullRequestFlowResult> RunFlowAsync(
        ProjectDto project,
        GitCheckout checkout,
        TicketDetailDto ticket,
        PullRequestFlowRequest request,
        CancellationToken ct)
    {
        var remote = await ResolveCheckoutRemoteAsync(project, checkout, ct).ConfigureAwait(false);
        var startIndex = 0;
        if (!string.IsNullOrWhiteSpace(request.StartFromStep))
        {
            startIndex = Array.IndexOf(PullRequestSteps.Ordered, request.StartFromStep);
            if (startIndex < 0)
            {
                throw new GitOperationException("invalid_step", $"Unknown pull request step '{request.StartFromStep}'.");
            }
        }

        var states = new List<PullRequestStepState>(PullRequestSteps.Ordered.Length);
        for (var i = 0; i < PullRequestSteps.Ordered.Length; i++)
        {
            var id = PullRequestSteps.Ordered[i];
            states.Add(new PullRequestStepState(
                id,
                PullRequestSteps.LabelOf(id, remote.Provider),
                i < startIndex ? "done" : "waiting"));
        }

        var uploaded = request.UploadedImages ?? [];
        PullSnapshot? snapshot = null;

        for (var i = startIndex; i < PullRequestSteps.Ordered.Length; i++)
        {
            var step = PullRequestSteps.Ordered[i];
            var stepRequest = request with { UploadedImages = uploaded };
            var res = await ExecuteStepCoreAsync(project, checkout, ticket, remote, step, stepRequest, ct).ConfigureAwait(false);

            states[i] = states[i] with
            {
                Status = res.Status,
                Detail = res.Detail,
                Error = res.Error,
                ErrorCode = res.ErrorCode,
            };

            if (res.UploadedImages is not null)
            {
                uploaded = res.UploadedImages;
            }

            if (res.Snapshot is not null)
            {
                snapshot = res.Snapshot;
            }

            if (res.Status == "failed")
            {
                return new PullRequestFlowResult(
                    Succeeded: false,
                    Steps: states,
                    FailedStep: step,
                    Error: res.Error,
                    ErrorCode: res.ErrorCode,
                    Ahead: res.Ahead,
                    Behind: res.Behind,
                    Diverged: res.Diverged,
                    SecretWarnings: res.SecretWarnings,
                    SecretScanFailed: res.SecretScanFailed,
                    PreviewToken: res.PreviewToken,
                    UploadedImages: uploaded,
                    Snapshot: snapshot);
            }
        }

        return new PullRequestFlowResult(
            Succeeded: true,
            Steps: states,
            UploadedImages: uploaded,
            Snapshot: snapshot);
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

    private static string BuildCommitMessage(TicketDetailDto ticket, WorkflowDto? workflow)
    {
        var header = $"{ticket.IssueKey}: {ticket.Title.Trim()}";
        var summary = PlanSummary(workflow?.Plan?.Markdown);
        return summary is null ? header : header + "\n\n" + summary;
    }

    internal static string BuildDescription(TicketDetailDto ticket, WorkflowDto? workflow, string? sourceBranch, string? targetBranch)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"## {ticket.IssueKey}: {ticket.Title.Trim()}\n\n");

        if (!string.IsNullOrWhiteSpace(ticket.JiraUrl))
        {
            sb.Append(CultureInfo.InvariantCulture, $"Ticket: {ticket.JiraUrl}\n\n");
        }

        if (!string.IsNullOrWhiteSpace(sourceBranch) && !string.IsNullOrWhiteSpace(targetBranch))
        {
            sb.Append(CultureInfo.InvariantCulture, $"Branch: `{sourceBranch}` -> `{targetBranch}`\n\n");
        }

        if (PlanSummary(workflow?.Plan?.Markdown) is { } summary)
        {
            sb.Append("### Summary\n\n").Append(summary).Append("\n\n");
        }
        else if (!string.IsNullOrWhiteSpace(ticket.Description))
        {
            var excerpt = ticket.Description.Trim();
            if (excerpt.Length > SummaryLimit)
            {
                excerpt = excerpt[..SummaryLimit].TrimEnd() + "...";
            }

            sb.Append("### Summary\n\n").Append(excerpt).Append("\n\n");
        }

        var review = workflow?.Reviews.Where(r => r.Kind == "code").MaxBy(r => r.CreatedAt);
        var criteria = workflow?.AcceptanceCriteria?.Items;
        if (criteria is { Count: > 0 })
        {
            var results = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (review is not null)
            {
                foreach (var item in review.AcceptanceCriteria)
                {
                    if (!results.TryGetValue(item.CriterionId, out var existing) || existing == "met")
                    {
                        results[item.CriterionId] = item.Status;
                    }
                }
            }

            sb.Append("### Acceptance criteria\n\n");
            foreach (var item in criteria)
            {
                var status = results.GetValueOrDefault(item.Key);
                var box = status == "met" ? "x" : " ";
                var suffix = status is null or "met" ? "" : $" ({status})";
                sb.Append(CultureInfo.InvariantCulture, $"- [{box}] **{item.Key}** {item.Text.Trim()}{suffix}\n");
            }

            sb.Append('\n');
        }
        else if (ticket.AcceptanceCriteria.Count > 0)
        {
            sb.Append("### Acceptance criteria\n\n");
            foreach (var item in ticket.AcceptanceCriteria.Where(a => a.State != "removed"))
            {
                sb.Append(CultureInfo.InvariantCulture, $"- [ ] **{item.Key}** {item.Text.Trim()}\n");
            }

            sb.Append('\n');
        }

        var latestTest = workflow?.Tests.MaxBy(t => t.StartedAt);
        if (latestTest is not null)
        {
            sb.Append(CultureInfo.InvariantCulture, $"### Tests\n\nLatest run: **{latestTest.Status}**\n\n");
            foreach (var command in latestTest.Commands)
            {
                var outcome = command.TimedOut
                    ? "timed out"
                    : command.ExitCode == 0
                        ? "passed"
                        : $"failed (exit {command.ExitCode})";
                var seconds = (command.DurationMs / 1000.0).ToString("0.0", CultureInfo.InvariantCulture);
                sb.Append(CultureInfo.InvariantCulture, $"- `{command.Command}`: {outcome}, {seconds} s{(command.Required ? "" : " (optional)")}\n");
            }

            sb.Append('\n');
        }

        return sb.ToString().TrimEnd();
    }

    private static string? PlanSummary(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return null;
        }

        var lines = new List<string>();
        var inCode = false;
        foreach (var raw in markdown.Replace("\r", "", StringComparison.Ordinal).Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                inCode = !inCode;
                if (lines.Count > 0)
                {
                    break;
                }

                continue;
            }

            if (inCode)
            {
                continue;
            }

            var prose = line.Length > 0
                && !line.StartsWith('#')
                && !line.StartsWith('-')
                && !line.StartsWith('*')
                && !line.StartsWith('>')
                && !line.StartsWith('|')
                && !(line.Length > 1 && char.IsDigit(line[0]) && line.Contains(". ", StringComparison.Ordinal));
            if (prose)
            {
                lines.Add(line);
            }
            else if (lines.Count > 0)
            {
                break;
            }
        }

        if (lines.Count == 0)
        {
            return null;
        }

        var text = string.Join(' ', lines);
        if (text.Length <= SummaryLimit)
        {
            return text;
        }

        var cut = text.LastIndexOf(' ', SummaryLimit - 1);
        if (cut <= SummaryLimit / 2)
        {
            cut = char.IsHighSurrogate(text[SummaryLimit - 2]) ? SummaryLimit - 2 : SummaryLimit - 1;
        }

        return text[..cut].TrimEnd() + "...";
    }
}
