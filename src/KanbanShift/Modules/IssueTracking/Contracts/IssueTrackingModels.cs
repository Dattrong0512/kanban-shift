using System.Text.Json;

namespace KanbanShift.Modules.IssueTracking.Contracts;

public enum JiraConnectionStatus
{
    Disconnected,
    Connecting,
    Connected,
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

    public static readonly IReadOnlyList<string> DefaultHeadings = ["Acceptance Criteria", "Acceptance criteria", "AC", "Tiêu chí chấp nhận"];

    public static AcSourceDto Default { get; } = new(Heading, Headings: DefaultHeadings);
}

public sealed record ProjectJiraSettingsDto(string? JiraProjectKey, AcSourceDto AcSource);

public sealed record JiraIssueSummary(string Key, string Summary, string? Status, string? IssueType, string? Priority, string? Updated);

public sealed record JiraSearchPage(IReadOnlyList<JiraIssueSummary> Issues, string? NextPageToken, bool IsLast);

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

    /// <summary>One issue in the <c>evidence</c> view (description as markdown, customFields name → {id, value}).</summary>
    Task<JsonElement> GetIssueAsync(string issueKey, CancellationToken ct = default);

    Task<JsonElement> ListCommentsAsync(string issueKey, int startAt, int maxResults, CancellationToken ct = default);

    /// <summary>Raw read-only tool call for the Agent MCP Proxy; the caller enforces the allowlist. cloudId is injected.</summary>
    Task<JiraToolResult> CallReadToolAsync(string tool, IReadOnlyDictionary<string, JsonElement> arguments, CancellationToken ct = default);
}

public sealed record JiraToolResult(bool IsError, string Text);

public static class IssueTrackingEvents
{
    public const string ConnectionChanged = "JiraConnectionChanged";
}
