using System.Text.Json;

namespace KanbanShift.Modules.IssueTracking.Contracts;

public enum JiraConnectionStatus
{
    Disconnected,
    Connecting,
    Connected,
    ReconnectRequired,
    Error,
}

public enum JiraAuthKind
{
    Oauth,
    ApiToken,
}

public sealed record JiraSiteDto(string CloudId, string Name, string Url);

public sealed record JiraConnectionDto(
    JiraConnectionStatus Status,
    JiraAuthKind? AuthKind,
    string? AccountEmail,
    string? CloudId,
    string? SiteUrl,
    IReadOnlyList<JiraSiteDto> Sites,
    string? AuthorizeUrl,
    string? Error,
    long? LastTestedAt);

/// <summary>Where acceptance criteria come from (D30): a custom field (by id), a heading in the description, or nowhere.</summary>
public sealed record AcSourceDto(string Kind, string? FieldId = null, string? FieldName = null, IReadOnlyList<string>? Headings = null)
{
    public const string Heading = "heading";
    public const string Field = "field";
    public const string None = "none";

    public static readonly IReadOnlyList<string> DefaultHeadings = ["Acceptance Criteria", "Acceptance criteria", "AC"];

    public static AcSourceDto Default { get; } = new(Heading, Headings: DefaultHeadings);
}

public sealed record ProjectJiraSettingsDto(string? JiraProjectKey, AcSourceDto AcSource, string[]? RequirementAuthors = null);

public sealed record JiraIssueSummary(string Key, string Summary, string? Status, string? IssueType, string? Priority, string? Updated);

public sealed record JiraSearchPage(IReadOnlyList<JiraIssueSummary> Issues, string? NextPageToken, bool IsLast);

public enum BoardSourceView
{
    ActiveSprint,
    Backlog,
    OpenIssues,
}

public sealed record JiraProjectDto(string Key, string Name);

public sealed record ResolvedBoardSourceDto(string ProjectKey);

public sealed record JiraBoardSourceDto(string ProjectKey, BoardSourceView View, string? SourceUrl, long UpdatedAt);

public sealed record BoardSourcePreviewIssueDto(
    string Key,
    string Summary,
    string? Status,
    string? IssueType,
    string? Priority,
    string? Updated,
    bool AlreadyOnBoard);

public sealed record BoardSourcePreviewPageDto(
    IReadOnlyList<BoardSourcePreviewIssueDto> Issues,
    string? NextPageToken,
    bool IsLast);

/// <summary>Typed failure of a Jira/MCP call. <see cref="Code"/> is stable for the API and UI.</summary>
public sealed class JiraException(string code, string message, int? statusCode = null, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;

    public int? StatusCode { get; } = statusCode;
}

/// <summary>Public facade of the IssueTracking module (D21). All calls are read-only (D14).</summary>
public interface IIssueTracker
{
    Task<JiraConnectionDto> GetConnectionAsync(CancellationToken ct = default);

    Task<ProjectJiraSettingsDto> GetProjectSettingsAsync(string projectId, CancellationToken ct = default);

    Task<JiraSearchPage> SearchAsync(string jql, string? nextPageToken, int maxResults, CancellationToken ct = default);

    Task<IReadOnlyList<JiraProjectDto>> ListVisibleProjectsAsync(CancellationToken ct = default);

    /// <summary>One issue in the <c>evidence</c> view (description as markdown, customFields name → {id, value}).</summary>
    Task<JsonElement> GetIssueAsync(string issueKey, CancellationToken ct = default);

    /// <summary>Fetches an issue (evidence view) and extracts AC with the project's AC source (D30).</summary>
    Task<JiraIssueContent> FetchIssueContentAsync(string projectId, string issueKey, CancellationToken ct = default);

    /// <summary>Re-parses a stored raw Jira issue snapshot offline (used to auto-heal tickets whose stored title fell back to issueKey).</summary>
    Task<JiraIssueContent?> ParseSnapshotAsync(string projectId, string issueKey, string payloadJson, CancellationToken ct = default) =>
        Task.FromResult<JiraIssueContent?>(null);

    /// <summary>Custom fields of a sample issue, for choosing the AC field.</summary>
    Task<IReadOnlyList<JiraFieldDto>> ListIssueFieldsAsync(string issueKey, CancellationToken ct = default);

    Task<JsonElement> ListCommentsAsync(string issueKey, int startAt, int maxResults, CancellationToken ct = default);

    Task<JiraCommentPage> GetCommentsAsync(string issueKey, int startAt, int maxResults, CancellationToken ct = default);

    /// <summary>Raw read-only tool call for the Agent MCP Proxy; the caller enforces the allowlist. cloudId is injected.</summary>
    Task<JiraToolResult> CallReadToolAsync(string tool, IReadOnlyDictionary<string, JsonElement> arguments, string? expectedCloudId = null,
        CancellationToken ct = default);

    /// <summary>Active usable Jira connection scope for read-cache isolation; throws when disconnected, unconfigured, or requiring reconnect.</summary>
    Task<JiraCacheScope> GetActiveCacheScopeAsync(CancellationToken ct = default);
}

public sealed record JiraCacheScope(string ConnectionId, string CloudId, long Generation, string? SiteUrl = null);

public sealed record JiraToolResult(bool IsError, string Text);

public sealed record JiraFieldDto(string Id, string Name, bool HasValue);

/// <summary>
/// An issue reduced to what KanbanShift imports: requirement text (summary, description, AC) and board metadata.
/// <see cref="Raw"/> is the evidence-view payload kept as the snapshot.
/// </summary>
public sealed record JiraIssueContent(
    string Key,
    string Summary,
    string Description,
    string? IssueType,
    string? Priority,
    string? Status,
    IReadOnlyList<string> Labels,
    string? Updated,
    IReadOnlyList<string> AcceptanceCriteria,
    bool AcFound,
    string AcSourceKind,
    string? BrowseUrl,
    JsonElement Raw)
{
    /// <summary>Parent, sub-tasks and issue links, in that order.</summary>
    public IReadOnlyList<JiraLinkDto> Links { get; init; } = [];

    public int CommentCount { get; init; }

    /// <summary>The Atlassian cloud id of the site this issue was fetched from (D13).</summary>
    public string? CloudId { get; init; }
}

/// <summary>A related issue. Relation is the Jira wording ("blocks", "is blocked by", "parent", "subtask").</summary>
public sealed record JiraLinkDto(
    string Key,
    string? Summary,
    string? Status,
    string Relation,
    string? Description = null,
    string? Url = null,
    string? AccessStatus = null);

/// <summary>Validates external Jira/reference URLs: only absolute http/https without embedded credentials or control chars.</summary>
public static class JiraSafeUrl
{
    public static string? Sanitize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length > 2048 || trimmed.Any(char.IsControl))
        {
            return null;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return null;
        }

        return uri.ToString();
    }

    public static string? BrowseUrl(string? siteUrl, string? issueKey)
    {
        if (string.IsNullOrWhiteSpace(siteUrl) || string.IsNullOrWhiteSpace(issueKey))
        {
            return null;
        }

        return Sanitize($"{siteUrl.TrimEnd('/')}/browse/{Uri.EscapeDataString(issueKey.Trim())}");
    }
}

public sealed record JiraCommentDto(string Id, string? Author, string Body, string? Created, string? AccountId = null);

public sealed record JiraCommentPage(IReadOnlyList<JiraCommentDto> Comments, int StartAt, int Total, bool IsLast);

public static class IssueTrackingEvents
{
    public const string ConnectionChanged = "JiraConnectionChanged";
}

/// <summary>Compares a ticket's recorded Jira site (cloud id, or canonical origin of its browse URL) against an active site.</summary>
public static class JiraSiteIdentity
{
    public static string? ExtractSiteOrigin(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        return uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
    }

    public static bool Matches(string? recordedCloudId, string? recordedUrl, string? activeCloudId, string? activeUrl)
    {
        if (!string.IsNullOrEmpty(recordedCloudId))
        {
            return !string.IsNullOrEmpty(activeCloudId)
                && string.Equals(recordedCloudId, activeCloudId, StringComparison.Ordinal);
        }

        var recordedOrigin = ExtractSiteOrigin(recordedUrl);
        var activeOrigin = ExtractSiteOrigin(activeUrl);
        if (recordedOrigin is not null && activeOrigin is not null)
        {
            return string.Equals(recordedOrigin, activeOrigin, StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    public static JiraException Mismatch(string issueKey, string? recordedUrl, string? recordedCloudId)
    {
        var target = ExtractSiteOrigin(recordedUrl) ?? recordedCloudId ?? "another Jira site";
        return new JiraException(
            "site_mismatch",
            $"Ticket {issueKey} belongs to Jira site {target}, not the currently selected site. Switch back to that site before refreshing.");
    }
}
