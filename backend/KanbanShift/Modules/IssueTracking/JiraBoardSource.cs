using System.Text.RegularExpressions;
using KanbanShift.Modules.IssueTracking.Contracts;

namespace KanbanShift.Modules.IssueTracking;

/// <summary>
/// Validates Jira board links against the connected site host without sending any upstream request,
/// validates project keys strictly, and builds server-side JQL for saved board source views.
/// </summary>
internal static partial class JiraBoardSource
{
    private const int MaxUrlLength = 2048;

    public static bool IsValidProjectKey(string? projectKey) =>
        !string.IsNullOrEmpty(projectKey) && ProjectKeyRegex().IsMatch(projectKey);

    public static string NormalizeAndValidateProjectKey(string? projectKey)
    {
        var normalized = projectKey?.Trim().ToUpperInvariant();
        if (!IsValidProjectKey(normalized))
        {
            throw new JiraException(
                "invalid_project_key",
                "A Jira project key must be 2 to 20 uppercase letters, digits, or underscores starting with a letter.");
        }

        return normalized!;
    }

    public static BoardSourceView ParseView(string? value) =>
        value switch
        {
            "activeSprint" => BoardSourceView.ActiveSprint,
            "backlog" => BoardSourceView.Backlog,
            "openIssues" => BoardSourceView.OpenIssues,
            _ => throw new JiraException("invalid_view", "View must be activeSprint, backlog, or openIssues."),
        };

    public static string FormatView(BoardSourceView view) =>
        view switch
        {
            BoardSourceView.ActiveSprint => "activeSprint",
            BoardSourceView.Backlog => "backlog",
            BoardSourceView.OpenIssues => "openIssues",
            _ => throw new JiraException("invalid_view", "View must be activeSprint, backlog, or openIssues."),
        };

    /// <summary>
    /// Extracts and validates the Jira project key from a board/project/issue link on the connected Jira site.
    /// Rejects cross-site hosts and unsupported path shapes locally before any MCP call can occur.
    /// </summary>
    public static string ResolveBoardUrl(string? url, string? connectedSiteUrl)
    {
        if (string.IsNullOrWhiteSpace(connectedSiteUrl)
            || !Uri.TryCreate(connectedSiteUrl.Trim(), UriKind.Absolute, out var siteUri))
        {
            throw new JiraException("no_site", "Choose which Atlassian site to use in Jira settings.");
        }

        var trimmed = url?.Trim();
        if (string.IsNullOrEmpty(trimmed)
            || trimmed.Length > MaxUrlLength
            || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw InvalidUrl();
        }

        var schemeAllowed = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                            || (string.Equals(siteUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase));
        if (!schemeAllowed)
        {
            throw InvalidUrl();
        }

        if (!string.Equals(uri.Host, siteUri.Host, StringComparison.OrdinalIgnoreCase) || uri.Port != siteUri.Port)
        {
            throw new JiraException(
                "invalid_host",
                "This link belongs to a different Jira site. Paste a link from your connected site.");
        }

        var path = uri.AbsolutePath;
        if (path.Contains("//", StringComparison.Ordinal))
        {
            throw InvalidUrl();
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var rawKey = ExtractProjectKey(segments);
        if (rawKey is null)
        {
            throw InvalidUrl();
        }

        var normalized = rawKey.ToUpperInvariant();
        if (!IsValidProjectKey(normalized))
        {
            throw InvalidUrl();
        }

        return normalized;
    }

    /// <summary>
    /// Builds server-controlled JQL for a saved board source view.
    /// Strictly validates <paramref name="projectKey"/> without normalizing it first.
    /// </summary>
    public static string BuildBoardSourceJql(string projectKey, BoardSourceView view)
    {
        if (!IsValidProjectKey(projectKey))
        {
            throw new JiraException(
                "invalid_project_key",
                "A Jira project key must be 2 to 20 uppercase letters, digits, or underscores starting with a letter.");
        }

        return view switch
        {
            BoardSourceView.ActiveSprint => $"project = \"{projectKey}\" AND sprint in openSprints() ORDER BY Rank ASC",
            BoardSourceView.Backlog => $"project = \"{projectKey}\" AND (sprint is EMPTY OR sprint in futureSprints()) AND statusCategory != Done ORDER BY Rank ASC",
            BoardSourceView.OpenIssues => $"project = \"{projectKey}\" AND statusCategory != Done ORDER BY updated DESC",
            _ => throw new JiraException("invalid_view", "View must be activeSprint, backlog, or openIssues."),
        };
    }

    private static string? ExtractProjectKey(string[] segments)
    {
        // 1. /jira/software/c/projects/{KEY}/boards/{N}[/...]
        if (segments.Length >= 7
            && SegmentEquals(segments[0], "jira")
            && SegmentEquals(segments[1], "software")
            && SegmentEquals(segments[2], "c")
            && SegmentEquals(segments[3], "projects")
            && SegmentEquals(segments[5], "boards")
            && DigitsRegex().IsMatch(segments[6]))
        {
            return segments[4];
        }

        // 2. /jira/software/projects/{KEY}/boards/{N}[/...]
        if (segments.Length >= 6
            && SegmentEquals(segments[0], "jira")
            && SegmentEquals(segments[1], "software")
            && SegmentEquals(segments[2], "projects")
            && SegmentEquals(segments[4], "boards")
            && DigitsRegex().IsMatch(segments[5]))
        {
            return segments[3];
        }

        // 3. /jira/core/projects/{KEY}[/...]
        if (segments.Length >= 4
            && SegmentEquals(segments[0], "jira")
            && SegmentEquals(segments[1], "core")
            && SegmentEquals(segments[2], "projects"))
        {
            return segments[3];
        }

        // 4. /browse/{KEY}-{NUM}
        if (segments.Length == 2 && SegmentEquals(segments[0], "browse"))
        {
            var issue = segments[1];
            var dash = issue.IndexOf('-');
            if (dash > 0 && dash == issue.LastIndexOf('-') && dash < issue.Length - 1)
            {
                var number = issue[(dash + 1)..];
                if (DigitsRegex().IsMatch(number))
                {
                    return issue[..dash];
                }
            }

            return null;
        }

        // 5. /projects/{KEY}[/...]
        if (segments.Length >= 2 && SegmentEquals(segments[0], "projects"))
        {
            return segments[1];
        }

        return null;
    }

    private static bool SegmentEquals(string segment, string expected) =>
        string.Equals(segment, expected, StringComparison.OrdinalIgnoreCase);

    private static JiraException InvalidUrl() =>
        new("invalid_url", "Could not recognize a Jira project or board in that link.");

    [GeneratedRegex(@"\A[A-Z][A-Z0-9_]{1,19}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ProjectKeyRegex();

    [GeneratedRegex(@"\A[0-9]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex DigitsRegex();
}
