using System.Text.Json;
using System.Text.RegularExpressions;
using KanbanShift.Modules.IssueTracking.Contracts;

namespace KanbanShift.Modules.IssueTracking;

internal sealed partial class JiraConnectionService
{
    // ---------------------------------------------------------------- read-only Jira queries

    public async Task<JiraSearchPage> SearchAsync(string jql, string? nextPageToken, int maxResults, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(jql) || jql.Length > 4000)
        {
            throw new JiraException("invalid_jql", "Enter a JQL query.");
        }

        var (row, auth, cloudId) = await RequireSiteAsync(ct).ConfigureAwait(false);
        var args = new Dictionary<string, object?>
        {
            ["cloudId"] = cloudId,
            ["jql"] = jql,
            ["maxResults"] = Math.Clamp(maxResults, 1, 100),
            ["fields"] = SearchFields,
        };
        if (!string.IsNullOrEmpty(nextPageToken))
        {
            args["nextPageToken"] = nextPageToken;
        }

        var json = await RunGatewayAsync(row, () => gateway.CallJsonAsync(auth, "searchJiraIssuesUsingJql", args, ct), ct).ConfigureAwait(false);
        return JiraJson.ParseSearchPage(json);
    }

    public async Task<JsonElement> GetIssueAsync(string issueKey, CancellationToken ct = default)
    {
        var (row, auth, cloudId) = await RequireSiteAsync(ct).ConfigureAwait(false);
        return await GetIssueOnSiteAsync(row, auth, cloudId, issueKey, ct).ConfigureAwait(false);
    }

    public async Task<JiraIssueContent> FetchIssueContentAsync(string projectId, string issueKey, CancellationToken ct = default)
    {
        var settings = await GetProjectSettingsAsync(projectId, ct).ConfigureAwait(false);
        var (row, auth, cloudId) = await RequireSiteAsync(ct).ConfigureAwait(false);
        var site = row.Site_Url;
        var raw = await GetIssueOnSiteAsync(row, auth, cloudId, issueKey, ct).ConfigureAwait(false);
        var content = BuildIssueContent(raw, issueKey, settings, site, cloudId);

        // Parse AC first. A requirement comment can change the brief but cannot supply acceptance criteria.
        if (content.CommentCount > 0)
        {
            var extra = await RequirementCommentsAsync(row, auth, cloudId, content.Key, settings.RequirementAuthors ?? [], ct).ConfigureAwait(false);
            content = content with
            {
                Description = content.Description + extra,
            };
        }

        return content;
    }

    public async Task<JiraIssueContent?> ParseSnapshotAsync(string projectId, string issueKey, string payloadJson, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        var raw = JiraGateway.ParseJson(payloadJson);
        if (raw.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var settings = await GetProjectSettingsAsync(projectId, ct).ConfigureAwait(false);
        return BuildIssueContent(raw, issueKey, settings, site: null, cloudId: null);
    }

    private static JiraIssueContent BuildIssueContent(JsonElement raw, string issueKey, ProjectJiraSettingsDto settings, string? site, string? cloudId)
    {
        var issue = JiraJson.UnwrapIssue(raw);
        var fields = JiraJson.Fields(issue);
        var key = JiraJson.String(issue, "key") ?? JiraJson.String(raw, "key") ?? JiraJson.String(fields, "key") ?? issueKey;
        var summary = JiraJson.Summary(issue, fields);
        var description = JiraJson.Description(issue, fields);
        var (ac, found) = AcceptanceCriteriaParser.Extract(issue, description, settings.AcSource);
        var commentCount = JiraJson.CommentTotal(fields);
        if (commentCount == 0)
        {
            commentCount = JiraJson.CommentTotal(issue);
        }

        var labels = ReadLabels(fields);
        if (labels.Count == 0)
        {
            labels = ReadLabels(issue);
        }

        var links = JiraJson.ParseLinks(fields);
        if (links.Count == 0)
        {
            links = JiraJson.ParseLinks(issue);
        }

        return new JiraIssueContent(
            key,
            summary,
            description,
            JiraJson.Named(fields, "issuetype") ?? JiraJson.Named(fields, "issueType") ?? JiraJson.Named(issue, "issuetype") ?? JiraJson.Named(issue, "issueType"),
            JiraJson.Named(fields, "priority") ?? JiraJson.Named(issue, "priority"),
            JiraJson.Named(fields, "status") ?? JiraJson.Named(issue, "status"),
            labels,
            JiraJson.String(fields, "updated") ?? JiraJson.String(issue, "updated"),
            ac,
            found,
            settings.AcSource.Kind,
            site is null ? null : $"{site.TrimEnd('/')}/browse/{Uri.EscapeDataString(key)}",
            raw)
        {
            Links = links,
            CommentCount = commentCount,
            CloudId = cloudId,
        };
    }

    private static List<string> ReadLabels(JsonElement holder)
    {
        var labels = new List<string>();
        if (holder.ValueKind == JsonValueKind.Object && holder.TryGetProperty("labels", out var l) && l.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in l.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } label)
                {
                    labels.Add(label);
                }
            }
        }

        return labels;
    }

    private async Task<string> RequirementCommentsAsync(Row row, JiraAuth auth, string cloudId, string key, string[] authors, CancellationToken ct)
    {
        var selected = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var rawPage = await ListCommentsOnSiteAsync(row, auth, cloudId, key, seen.Count, 50, ct).ConfigureAwait(false);
            var page = JiraJson.ParseComments(rawPage, seen.Count);
            foreach (var comment in page.Comments)
            {
                if (!seen.Add(comment.Id))
                {
                    throw new JiraException("incomplete_comments", "Jira comments changed during refresh. Retry the import.");
                }

                var body = comment.Body.Trim();
                if (body.Length > 0 && (body.StartsWith("[REQ]", StringComparison.OrdinalIgnoreCase)
                    || comment.AccountId is not null && authors.Contains(comment.AccountId, StringComparer.Ordinal)))
                {
                    selected.Add(comment.Id, redactor.Redact(body));
                }
            }

            if (page.IsLast && seen.Count >= page.Total)
            {
                break;
            }

            if (page.Comments.Count == 0 || seen.Count >= 5000 || page.IsLast)
            {
                throw new JiraException("incomplete_comments", "Could not read all Jira comments. No revision was imported.");
            }
        }

        return string.Concat(selected.Select(pair => $"\n\nJira requirement comment {pair.Key}\n{pair.Value}"));
    }

    public async Task<JiraCommentPage> GetCommentsAsync(string issueKey, int startAt, int maxResults, CancellationToken ct = default) =>
        JiraJson.ParseComments(await ListCommentsAsync(issueKey, startAt, maxResults, ct).ConfigureAwait(false), startAt);

    public async Task<IReadOnlyList<JiraFieldDto>> ListIssueFieldsAsync(string issueKey, CancellationToken ct = default) =>
        AcceptanceCriteriaParser.ListCustomFields(await GetIssueAsync(issueKey, ct).ConfigureAwait(false));

    public async Task<JsonElement> ListCommentsAsync(string issueKey, int startAt, int maxResults, CancellationToken ct = default)
    {
        var (row, auth, cloudId) = await RequireSiteAsync(ct).ConfigureAwait(false);
        return await ListCommentsOnSiteAsync(row, auth, cloudId, issueKey, startAt, maxResults, ct).ConfigureAwait(false);
    }

    private Task<JsonElement> GetIssueOnSiteAsync(Row row, JiraAuth auth, string cloudId, string issueKey, CancellationToken ct) =>
        RunGatewayAsync(row, () => gateway.CallJsonAsync(auth, "getJiraIssue", new Dictionary<string, object?>
        {
            ["cloudId"] = cloudId,
            ["issueIdOrKey"] = issueKey,
            ["view"] = "evidence",
        }, ct), ct);

    private Task<JsonElement> ListCommentsOnSiteAsync(Row row, JiraAuth auth, string cloudId, string issueKey, int startAt, int maxResults,
        CancellationToken ct) =>
        RunGatewayAsync(row, () => gateway.CallJsonAsync(auth, "listJiraIssueComments", new Dictionary<string, object?>
        {
            ["cloudId"] = cloudId,
            ["issueIdOrKey"] = issueKey,
            ["startAt"] = Math.Max(0, startAt),
            ["maxResults"] = Math.Clamp(maxResults, 1, 100),
        }, ct), ct);

    public async Task<JiraCacheScope> GetActiveCacheScopeAsync(CancellationToken ct = default)
    {
        var (row, _, cloudId) = await RequireSiteAsync(ct).ConfigureAwait(false);
        return new JiraCacheScope(row.Id, cloudId, Volatile.Read(ref _connectionGeneration), row.Site_Url);
    }

    public async Task<JiraToolResult> CallReadToolAsync(string tool, IReadOnlyDictionary<string, JsonElement> arguments, string? expectedCloudId = null,
        CancellationToken ct = default)
    {
        var (row, auth, cloudId) = await RequireSiteAsync(ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(expectedCloudId) && !string.Equals(cloudId, expectedCloudId, StringComparison.Ordinal))
        {
            throw new JiraException("site_mismatch", "The active Jira site changed before the request was sent.");
        }

        var args = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (k, v) in arguments)
        {
            args[k] = v;
        }

        if (tool != "getAccessibleAtlassianResources" && tool != "atlassianUserInfo")
        {
            args["cloudId"] = cloudId;
        }

        return await RunGatewayAsync(row, () => gateway.CallAsync(auth, tool, args, ct), ct).ConfigureAwait(false);
    }

    private static JiraAuth AuthOf(Row row) =>
        new(row.Id, row.Auth_Kind == "apiToken" ? JiraAuthKind.ApiToken : JiraAuthKind.Oauth, row.Account_Email);

    private static bool IsReconnectRequired(Row row) =>
        row.Status == "error"
        && row.Status_Detail is { } detail
        && detail.StartsWith(ReconnectDetailPrefix, StringComparison.Ordinal);

    private static string? CleanDetail(Row row)
    {
        if (row.Status_Detail is not { } detail)
        {
            return null;
        }

        return detail.StartsWith(ReconnectDetailPrefix, StringComparison.Ordinal)
            ? detail[ReconnectDetailPrefix.Length..].Trim()
            : detail;
    }

    private static JiraConnectionDto ToDto(Row? row)
    {
        if (row is null)
        {
            return Empty(JiraConnectionStatus.Disconnected, null);
        }

        var status = row.Status != "error"
            ? JiraConnectionStatus.Connected
            : IsReconnectRequired(row)
                ? JiraConnectionStatus.ReconnectRequired
                : JiraConnectionStatus.Error;
        return new JiraConnectionDto(
            status,
            row.Auth_Kind == "apiToken" ? JiraAuthKind.ApiToken : JiraAuthKind.Oauth,
            row.Account_Email,
            row.Cloud_Id,
            row.Site_Url,
            ReadSites(row.Sites_Json),
            null,
            CleanDetail(row),
            row.Last_Tested_At);
    }

    private static JiraConnectionDto Empty(JiraConnectionStatus status, string? error) =>
        new(status, null, null, null, null, [], null, error, null);

    private static List<JiraSiteDto> ReadSites(string json) =>
        JsonSerializer.Deserialize<List<JiraSiteDto>>(json, Json) ?? [];

    private static AcSourceDto ReadAcSource(string json)
    {
        try
        {
            return NormalizeAcSource(JsonSerializer.Deserialize<AcSourceDto>(json, Json) ?? AcSourceDto.Default);
        }
        catch (JsonException)
        {
            return AcSourceDto.Default;
        }
    }

    private static AcSourceDto NormalizeAcSource(AcSourceDto source)
    {
        switch (source.Kind)
        {
            case AcSourceDto.None:
                return new AcSourceDto(AcSourceDto.None);
            case AcSourceDto.Field:
                if (string.IsNullOrWhiteSpace(source.FieldId) || source.FieldId.Length > 100)
                {
                    throw new JiraException("invalid_ac_source", "Pick the Jira field that holds acceptance criteria.");
                }

                return new AcSourceDto(AcSourceDto.Field, source.FieldId.Trim(), source.FieldName?.Trim());
            case AcSourceDto.Heading:
                var headings = (source.Headings ?? AcSourceDto.DefaultHeadings)
                    .Select(h => h.Trim())
                    .Where(h => h.Length is > 0 and <= 100)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(10)
                    .ToList();
                return new AcSourceDto(AcSourceDto.Heading, Headings: headings.Count == 0 ? AcSourceDto.DefaultHeadings : headings);
            default:
                throw new JiraException("invalid_ac_source", "AC source must be heading, field or none.");
        }
    }

    private static Uri? ParseSiteUrl(string value)
    {
        var text = value.Trim();
        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "https://" + text;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        var host = uri.Host.ToLowerInvariant();
        var atlassian = host.EndsWith(".atlassian.net", StringComparison.Ordinal) || host.EndsWith(".jira.com", StringComparison.Ordinal);
        return atlassian ? new Uri(uri.GetLeftPart(UriPartial.Authority)) : null;
    }

    private static bool SameSite(string url, Uri site) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && string.Equals(u.Host, site.Host, StringComparison.OrdinalIgnoreCase);

    private static JiraException NotConnected() => new("not_connected", "Connect Jira first.");

    [GeneratedRegex("^[A-Z][A-Z0-9_]{0,19}$", RegexOptions.CultureInvariant)]
    private static partial Regex ProjectKeyRegex();
}
