using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Infrastructure.Processes;

namespace KanbanShift.Modules.Git;

internal sealed record FailedCheck(string Name, string? Url);
internal sealed record PullSnapshot(string Repository, string Branch, int? Number = null, string? Url = null,
    string? State = null, string? Review = null, string? Head = null, string Checks = "Unknown",
    FailedCheck[]? Failed = null, string? Error = null);

internal interface IGitHubCommand
{
    Task<string> RunAsync(string[] args, CancellationToken ct);
}

internal sealed class GitHubCommand(ProcessLauncher launcher) : IGitHubCommand
{
    public async Task<string> RunAsync(string[] args, CancellationToken ct)
    {
        var executable = CommandProbe.Find("gh") ?? throw new GitOperationException("gh_missing", "Install GitHub CLI (gh) to track pull requests.");
        var spec = new ProcessSpec(executable, args, AppContext.BaseDirectory, "github",
            new Dictionary<string, string> { ["GH_PROMPT_DISABLED"] = "1", ["GH_NO_UPDATE_NOTIFIER"] = "1" });
        var output = await launcher.RunToEndAsync(spec, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        if (output.TimedOut || output.ExitCode != 0)
        {
            throw new GitOperationException("github_unavailable", Error(output.Stderr, output.ExitCode));
        }

        return output.Stdout;
    }

    internal static string Error(string message, int? exit)
    {
        if (message.Contains("rate limit", StringComparison.OrdinalIgnoreCase))
        {
            return "GitHub rate limit reached. Refresh later.";
        }

        if (exit == 4 || message.Contains("gh auth login", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("401", StringComparison.Ordinal))
        {
            return "Sign in using gh auth login, then refresh.";
        }

        return "GitHub request failed. Check connectivity, repository access and the published branch, then refresh.";
    }
}

internal sealed partial class GitHubCli(IGitHubCommand gh)
{
    private const string Fields = "number,url,state,isDraft,reviewDecision,headRefOid,statusCheckRollup";
    private static readonly string[] CheckPriority = ["Failed", "Cancelled", "Running", "Pending", "Unknown", "Passed"];

    [GeneratedRegex(@"^(?:https://github\.com/|git@github\.com:|ssh://git@github\.com/)([A-Z0-9_-]+/[A-Z0-9_.-]+?)(?:\.git)?/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RemotePattern();

    internal static string Repository(string remote)
    {
        var match = RemotePattern().Match(remote.Trim());
        return match.Success ? match.Groups[1].Value : throw new GitOperationException("github_remote", "Configure a github.com origin remote for this branch.");
    }

    public async Task<PullSnapshot> FetchAsync(PullSnapshot previous, bool create, string? title, CancellationToken ct)
    {
        var repository = previous.Repository;
        var branch = previous.Branch;
        var number = previous.Number;
        if (number is null)
        {
            var owner = repository.Split('/')[0];
            var head = Uri.EscapeDataString(owner + ":" + branch);
            var path = $"repos/{repository}/pulls?head={head}&state=all&sort=created&direction=desc&per_page=100";
            using var list = JsonDocument.Parse(await gh.RunAsync(["api", "--hostname", "github.com", path], ct).ConfigureAwait(false));
            var entries = list.RootElement.EnumerateArray().ToArray();
            if (entries.Length > 0)
            {
                var open = entries.FirstOrDefault(e => String(e, "state") == "open");
                number = (open.ValueKind == JsonValueKind.Undefined ? entries[0] : open).GetProperty("number").GetInt32();
            }
            else if (create)
            {
                await gh.RunAsync(["pr", "create", "--repo", "github.com/" + repository, "--head", branch,
                    "--title", title!, "--body", "", "--draft"], ct).ConfigureAwait(false);
            }
            else
            {
                return new(repository, branch);
            }
        }

        var json = await gh.RunAsync(["pr", "view", number?.ToString(CultureInfo.InvariantCulture) ?? branch,
            "--repo", "github.com/" + repository, "--json", Fields], ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var pr = doc.RootElement;
        var statuses = new HashSet<string>();
        var failed = new List<FailedCheck>();
        if (pr.TryGetProperty("statusCheckRollup", out var rollup) && rollup.ValueKind == JsonValueKind.Array)
        {
            foreach (var check in rollup.EnumerateArray())
            {
                var status = CheckState(check);
                statuses.Add(status);
                if (status == "Failed")
                {
                    var url = String(check, "detailsUrl") ?? String(check, "targetUrl");
                    failed.Add(new(String(check, "name") ?? String(check, "context") ?? "Check",
                        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https" ? uri.AbsoluteUri : null));
                }
            }
        }

        var state = String(pr, "state") switch
        {
            "OPEN" => pr.GetProperty("isDraft").GetBoolean() ? "Draft" : "Open",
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
        return new(repository, branch, prNumber, $"https://github.com/{repository}/pull/{prNumber}", state, review,
            pr.GetProperty("headRefOid").GetString(), CheckPriority.FirstOrDefault(statuses.Contains) ?? "Unknown", [.. failed]);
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
}
