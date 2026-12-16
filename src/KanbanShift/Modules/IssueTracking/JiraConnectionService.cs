using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Credentials;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.IssueTracking.Contracts;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.IssueTracking;

/// <summary>
/// The Atlassian connection (scope 'global') and per-project Jira settings (scope 'project'), plus the read-only
/// Jira queries other modules use through <see cref="IIssueTracker"/>.
/// </summary>
internal sealed partial class JiraConnectionService(
    SqliteDatabase db,
    EventStore events,
    OutboxSignal outbox,
    CredentialStore credentials,
    JiraGateway gateway,
    JiraOptions options,
    ExternalBrowser browser,
    SecretRedactor redactor,
    TimeProvider time,
    ILogger<JiraConnectionService> log) : IIssueTracker, IDisposable
{
    private const string ReconnectDetailPrefix = "reauth_required:";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] SearchFields = ["summary", "status", "issuetype", "priority", "updated"];

    private readonly Lock _lock = new();
    private ConnectFlow? _flow;
    private string? _lastFlowError;

    private sealed class ConnectFlow(string id)
    {
        public string Id { get; } = id;

        public CancellationTokenSource Cts { get; } = new();

        public volatile string? AuthorizeUrl;
    }

    private sealed record Row(
        string Id,
        string? Site_Url,
        string? Cloud_Id,
        string? Auth_Kind,
        string? Account_Email,
        string Sites_Json,
        string Status,
        string? Status_Detail,
        long? Last_Tested_At);

    private sealed record ProjectRow(string? Jira_Project_Key, string Ac_Source_Json, string Requirement_Authors);

    // ---------------------------------------------------------------- connection

    public async Task<JiraConnectionDto> GetConnectionAsync(CancellationToken ct = default)
    {
        string? authorizeUrl = null;
        var connecting = false;
        string? flowError;
        lock (_lock)
        {
            if (_flow is not null)
            {
                connecting = true;
                authorizeUrl = _flow.AuthorizeUrl;
            }

            flowError = _lastFlowError;
        }

        var row = await ReadGlobalAsync(ct).ConfigureAwait(false);
        if (connecting)
        {
            return ToDto(row) with
            {
                Status = JiraConnectionStatus.Connecting,
                AuthorizeUrl = authorizeUrl,
                Error = null,
            };
        }

        if (row is null)
        {
            return Empty(flowError is null ? JiraConnectionStatus.Disconnected : JiraConnectionStatus.Error, flowError);
        }

        var dto = ToDto(row);
        return flowError is not null && dto.Status is JiraConnectionStatus.ReconnectRequired or JiraConnectionStatus.Error
            ? dto with
            {
                Error = flowError,
            }
            : dto;
    }

    /// <summary>Starts the browser sign-in (OAuth 2.1 + DCR + PKCE, loopback redirect) in the background.</summary>
    public Task<JiraConnectionDto> StartOAuthAsync(CancellationToken ct = default)
    {
        ConnectFlow flow;
        lock (_lock)
        {
            if (_flow is not null)
            {
                return GetConnectionAsync(ct);
            }

            flow = new ConnectFlow(Ulid.NewUlid(time.GetUtcNow()));
            _flow = flow;
            _lastFlowError = null;
        }

        _ = Task.Run(() => RunOAuthFlowAsync(flow), CancellationToken.None);
        return GetConnectionAsync(ct);
    }

    public async Task<JiraConnectionDto> CancelConnectAsync(CancellationToken ct = default)
    {
        ConnectFlow? flow;
        lock (_lock)
        {
            flow = _flow;
        }

        if (flow is not null)
        {
            await flow.Cts.CancelAsync().ConfigureAwait(false);
        }

        return await GetConnectionAsync(ct).ConfigureAwait(false);
    }

    public async Task<JiraConnectionDto> ConnectApiTokenAsync(string? email, string? token, string? siteUrl, CancellationToken ct = default)
    {
        email = email?.Trim();
        token = token?.Trim();
        if (string.IsNullOrEmpty(email) || !email.Contains('@', StringComparison.Ordinal) || email.Length > 254)
        {
            throw new JiraException("invalid_email", "Enter the email address of your Atlassian account.");
        }

        if (string.IsNullOrEmpty(token) || token.Length > 2000)
        {
            throw new JiraException("invalid_token", "Paste an Atlassian API token.");
        }

        Uri? site = null;
        if (!string.IsNullOrWhiteSpace(siteUrl))
        {
            site = ParseSiteUrl(siteUrl) ?? throw new JiraException("invalid_site", "Use your site address, for example https://your-team.atlassian.net.");
        }

        lock (_lock)
        {
            if (_flow is not null)
            {
                throw new JiraException("busy", "A Jira sign-in is already in progress.");
            }
        }

        redactor.Register(token);
        var id = Ulid.NewUlid(time.GetUtcNow());
        credentials.Write(JiraGateway.ApiTokenKind, id, token);
        var auth = new JiraAuth(id, JiraAuthKind.ApiToken, email);
        try
        {
            await gateway.ConnectAsync(auth, null, null, ct).ConfigureAwait(false);
            var sites = await ListSitesAsync(auth, ct).ConfigureAwait(false);
            if (site is not null && !sites.Any(s => SameSite(s.Url, site)))
            {
                var cloudId = await ResolveCloudIdAsync(site, ct).ConfigureAwait(false)
                              ?? throw new JiraException("invalid_site", "That Atlassian site could not be found.");
                sites = [.. sites, new JiraSiteDto(cloudId, site.Host.Split('.')[0], site.GetLeftPart(UriPartial.Authority))];
            }

            await SaveGlobalAsync(id, JiraAuthKind.ApiToken, email, sites, site, ct).ConfigureAwait(false);
        }
        catch
        {
            credentials.Delete(JiraGateway.ApiTokenKind, id);
            await gateway.ResetAsync().ConfigureAwait(false);
            throw;
        }

        lock (_lock)
        {
            _lastFlowError = null;
        }

        return await GetConnectionAsync(ct).ConfigureAwait(false);
    }

    public async Task<JiraConnectionDto> TestAsync(CancellationToken ct = default)
    {
        var row = await ReadGlobalAsync(ct).ConfigureAwait(false) ?? throw NotConnected();
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        try
        {
            var sites = await ListSitesAsync(AuthOf(row), ct).ConfigureAwait(false);
            if (sites.Count == 0)
            {
                sites = ReadSites(row.Sites_Json);
            }

            await UpdateGlobalAsync("UPDATE jira_connections SET status = 'connected', status_detail = NULL, sites_json = @sites, last_tested_at = @now, updated_at = @now WHERE id = @id",
                new
                {
                    id = row.Id,
                    sites = JsonSerializer.Serialize(sites, Json),
                    now,
                }, "connected", ct).ConfigureAwait(false);
        }
        catch (JiraException ex) when (ex.Code == "reauth_required")
        {
            await UpdateGlobalAsync("UPDATE jira_connections SET status = 'error', status_detail = @detail, last_tested_at = @now, updated_at = @now WHERE id = @id",
                new
                {
                    id = row.Id,
                    detail = ReconnectDetailPrefix + redactor.Redact(ex.Message),
                    now,
                }, "reconnectRequired", ct).ConfigureAwait(false);
        }
        catch (JiraException ex) when (ex.Code is not ("timeout" or "unreachable" or "rate_limited"))
        {
            await UpdateGlobalAsync("UPDATE jira_connections SET status = 'error', status_detail = @detail, last_tested_at = @now, updated_at = @now WHERE id = @id",
                new
                {
                    id = row.Id,
                    detail = redactor.Redact(ex.Message),
                    now,
                }, "error", ct).ConfigureAwait(false);
        }

        return await GetConnectionAsync(ct).ConfigureAwait(false);
    }

    public async Task<JiraConnectionDto> SelectSiteAsync(string? cloudId, CancellationToken ct = default)
    {
        var row = await ReadGlobalAsync(ct).ConfigureAwait(false) ?? throw NotConnected();
        var site = ReadSites(row.Sites_Json).FirstOrDefault(s => s.CloudId == cloudId)
                   ?? throw new JiraException("invalid_site", "Pick one of the sites this account can access.");
        await UpdateGlobalAsync("UPDATE jira_connections SET cloud_id = @cloudId, site_url = @url, updated_at = @now WHERE id = @id",
            new
            {
                id = row.Id,
                cloudId = site.CloudId,
                url = site.Url,
                now = time.GetUtcNow().ToUnixTimeMilliseconds(),
            }, ct).ConfigureAwait(false);
        return await GetConnectionAsync(ct).ConfigureAwait(false);
    }

    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        await CancelConnectAsync(ct).ConfigureAwait(false);
        var row = await ReadGlobalAsync(ct).ConfigureAwait(false);
        await gateway.ResetAsync().ConfigureAwait(false);
        if (row is null)
        {
            lock (_lock)
            {
                _lastFlowError = null;
            }

            return;
        }

        await db.WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(new CommandDefinition("DELETE FROM jira_connections WHERE id = @id", new
            {
                id = row.Id,
            }, tx, cancellationToken: ct)).ConfigureAwait(false);
            await EventStore.AppendAsync(c, tx, EventEnvelope.Create(IssueTrackingEvents.ConnectionChanged, new
            {
                status = "disconnected",
            }, at: time.GetUtcNow()), ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        DeleteCredentials(row.Id);
        outbox.Notify();
    }

    // ---------------------------------------------------------------- project settings

    public async Task<ProjectJiraSettingsDto> GetProjectSettingsAsync(string projectId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var row = await c.QuerySingleOrDefaultAsync<ProjectRow>(new CommandDefinition(
            "SELECT jira_project_key, ac_source_json, requirement_authors FROM jira_connections WHERE scope = 'project' AND project_id = @projectId",
            new
            {
                projectId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return row is null
            ? new ProjectJiraSettingsDto(null, AcSourceDto.Default)
            : new ProjectJiraSettingsDto(row.Jira_Project_Key, ReadAcSource(row.Ac_Source_Json), JsonSerializer.Deserialize<string[]>(row.Requirement_Authors));
    }

    public async Task<ProjectJiraSettingsDto> SaveProjectSettingsAsync(string projectId, string? jiraProjectKey, AcSourceDto? acSource, string[]? requirementAuthors,
        CancellationToken ct = default)
    {
        var key = string.IsNullOrWhiteSpace(jiraProjectKey) ? null : jiraProjectKey.Trim().ToUpperInvariant();
        if (key is not null && !ProjectKeyRegex().IsMatch(key))
        {
            throw new JiraException("invalid_project_key", "A Jira project key looks like PROJ (letters, digits, underscore).");
        }

        var authors = (requirementAuthors ?? []).Select(a => a?.Trim() ?? "").Distinct(StringComparer.Ordinal).ToArray();
        if (authors.Length > 50 || authors.Any(a => a.Length is 0 or > 128 || a.Any(char.IsWhiteSpace)))
        {
            throw new JiraException("invalid_authors", "Enter at most 50 Jira account IDs without spaces.");
        }

        var source = NormalizeAcSource(acSource ?? AcSourceDto.Default);
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        await db.WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO jira_connections(id, scope, project_id, jira_project_key, ac_source_json, requirement_authors, created_at, updated_at)
                VALUES (@id, 'project', @projectId, @key, @source, @authors, @now, @now)
                ON CONFLICT(project_id) WHERE scope = 'project'
                DO UPDATE SET jira_project_key = excluded.jira_project_key, ac_source_json = excluded.ac_source_json, requirement_authors = excluded.requirement_authors, updated_at = excluded.updated_at
                """, new
                {
                    id = Ulid.NewUlid(time.GetUtcNow()),
                    projectId,
                    key,
                    source = JsonSerializer.Serialize(source, Json),
                    authors = JsonSerializer.Serialize(authors),
                    now,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        return new ProjectJiraSettingsDto(key, source, authors);
    }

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
        return await RunGatewayAsync(row, () => gateway.CallJsonAsync(auth, "getJiraIssue", new Dictionary<string, object?>
        {
            ["cloudId"] = cloudId,
            ["issueIdOrKey"] = issueKey,
            ["view"] = "evidence",
        }, ct), ct).ConfigureAwait(false);
    }

    public async Task<JiraIssueContent> FetchIssueContentAsync(string projectId, string issueKey, CancellationToken ct = default)
    {
        var settings = await GetProjectSettingsAsync(projectId, ct).ConfigureAwait(false);
        var site = (await ReadGlobalAsync(ct).ConfigureAwait(false))?.Site_Url;
        var raw = await GetIssueAsync(issueKey, ct).ConfigureAwait(false);
        var fields = raw.ValueKind == JsonValueKind.Object && raw.TryGetProperty("fields", out var f) ? f : raw;
        var key = JiraJson.String(raw, "key") ?? issueKey;
        var description = fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("description", out var d)
            ? AcceptanceCriteriaParser.TextOf(d)
            : "";
        var (ac, found) = AcceptanceCriteriaParser.Extract(raw, description, settings.AcSource);
        // Parse AC first. A requirement comment can change the brief but cannot supply acceptance criteria.
        if (JiraJson.CommentTotal(fields) > 0)
        {
            description += await RequirementCommentsAsync(key, settings.RequirementAuthors ?? [], ct).ConfigureAwait(false);
        }

        var labels = new List<string>();
        if (fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("labels", out var l) && l.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in l.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } label)
                {
                    labels.Add(label);
                }
            }
        }

        return new JiraIssueContent(
            key,
            JiraJson.String(fields, "summary") ?? "",
            description,
            JiraJson.Named(fields, "issuetype"),
            JiraJson.Named(fields, "priority"),
            JiraJson.Named(fields, "status"),
            labels,
            JiraJson.String(fields, "updated"),
            ac,
            found,
            settings.AcSource.Kind,
            site is null ? null : $"{site.TrimEnd('/')}/browse/{Uri.EscapeDataString(key)}",
            raw)
        {
            Links = JiraJson.ParseLinks(fields),
            CommentCount = JiraJson.CommentTotal(fields),
        };
    }

    private async Task<string> RequirementCommentsAsync(string key, string[] authors, CancellationToken ct)
    {
        var selected = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var page = await GetCommentsAsync(key, seen.Count, 50, ct).ConfigureAwait(false);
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
        return await RunGatewayAsync(row, () => gateway.CallJsonAsync(auth, "listJiraIssueComments", new Dictionary<string, object?>
        {
            ["cloudId"] = cloudId,
            ["issueIdOrKey"] = issueKey,
            ["startAt"] = Math.Max(0, startAt),
            ["maxResults"] = Math.Clamp(maxResults, 1, 100),
        }, ct), ct).ConfigureAwait(false);
    }

    public async Task<JiraToolResult> CallReadToolAsync(string tool, IReadOnlyDictionary<string, JsonElement> arguments, CancellationToken ct = default)
    {
        var (row, auth, cloudId) = await RequireSiteAsync(ct).ConfigureAwait(false);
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

    public void Dispose()
    {
        lock (_lock)
        {
            _flow?.Cts.Cancel();
        }
    }

    // ---------------------------------------------------------------- internals

    private async Task RunOAuthFlowAsync(ConnectFlow flow)
    {
        var auth = new JiraAuth(flow.Id, JiraAuthKind.Oauth, null);
        string? error = null;
        try
        {
            using var loopback = LoopbackAuthorization.Start();
            await gateway.ConnectAsync(auth, (context, ct) => loopback.WaitAsync(context, url =>
            {
                flow.AuthorizeUrl = url.AbsoluteUri;
                Publish("connecting");
                browser.Open(url);
            }, options.AuthorizationTimeout, ct), loopback.RedirectUri, flow.Cts.Token).ConfigureAwait(false);
            var sites = await ListSitesAsync(auth, flow.Cts.Token).ConfigureAwait(false);
            var email = await TryReadEmailAsync(auth, flow.Cts.Token).ConfigureAwait(false);
            await SaveGlobalAsync(flow.Id, JiraAuthKind.Oauth, email, sites, null, flow.Cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (flow.Cts.IsCancellationRequested)
        {
            error = null;
        }
        catch (JiraException ex)
        {
            error = ex.Message;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Net.HttpListenerException or System.ComponentModel.Win32Exception)
        {
            log.LogWarning("Jira sign-in failed: {Type} {Message}", ex.GetType().Name, redactor.Redact(ex.Message));
            error = "Jira sign-in failed: " + redactor.Redact(ex.Message);
        }

        if (error is not null || flow.Cts.IsCancellationRequested)
        {
            DeleteCredentials(flow.Id);
            await gateway.ResetAsync().ConfigureAwait(false);
        }

        lock (_lock)
        {
            _flow = null;
            _lastFlowError = error;
        }

        flow.Cts.Dispose();
        Publish(error is null ? "updated" : "error");
    }

    private async Task<IReadOnlyList<JiraSiteDto>> ListSitesAsync(JiraAuth auth, CancellationToken ct)
    {
        var json = await gateway.CallJsonAsync(auth, "getAccessibleAtlassianResources", new Dictionary<string, object?>(), ct).ConfigureAwait(false);
        return JiraJson.ParseSites(json);
    }

    private async Task<string?> TryReadEmailAsync(JiraAuth auth, CancellationToken ct)
    {
        try
        {
            var json = await gateway.CallJsonAsync(auth, "atlassianUserInfo", new Dictionary<string, object?>(), ct).ConfigureAwait(false);
            return json.ValueKind == JsonValueKind.Object && json.TryGetProperty("email", out var e) && e.ValueKind == JsonValueKind.String
                ? e.GetString()
                : null;
        }
        catch (JiraException)
        {
            return null;
        }
    }

    private async Task<string?> ResolveCloudIdAsync(Uri site, CancellationToken ct)
    {
        if (options.TenantInfoResolver is { } resolver)
        {
            return await resolver(site, ct).ConfigureAwait(false);
        }

        using var http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        try
        {
            var info = await http.GetFromJsonAsync<JsonElement>(new Uri(site, "/_edge/tenant_info"), ct).ConfigureAwait(false);
            return info.TryGetProperty("cloudId", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    private async Task SaveGlobalAsync(string id, JiraAuthKind kind, string? email, IReadOnlyList<JiraSiteDto> sites, Uri? preferredSite,
        CancellationToken ct)
    {
        var chosen = preferredSite is null
            ? sites.Count == 1 ? sites[0] : null
            : sites.FirstOrDefault(s => SameSite(s.Url, preferredSite));
        var now = time.GetUtcNow();
        var previous = await db.WriteAsync(async (c, tx) =>
        {
            var old = await c.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
                "SELECT id FROM jira_connections WHERE scope = 'global'", transaction: tx, cancellationToken: ct)).ConfigureAwait(false);
            await c.ExecuteAsync(new CommandDefinition("DELETE FROM jira_connections WHERE scope = 'global'", transaction: tx, cancellationToken: ct))
                .ConfigureAwait(false);
            await c.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO jira_connections(id, scope, site_url, cloud_id, auth_kind, credential_ref, account_email, sites_json, status,
                                             created_at, updated_at, last_tested_at)
                VALUES (@id, 'global', @siteUrl, @cloudId, @authKind, @credentialRef, @email, @sites, 'connected', @now, @now, @now)
                """, new
                {
                    id,
                    siteUrl = chosen?.Url,
                    cloudId = chosen?.CloudId,
                    authKind = kind == JiraAuthKind.Oauth ? "oauth" : "apiToken",
                    credentialRef = credentials.Target(kind == JiraAuthKind.Oauth ? CredentialTokenCache.Kind : JiraGateway.ApiTokenKind, id),
                    email,
                    sites = JsonSerializer.Serialize(sites, Json),
                    now = now.ToUnixTimeMilliseconds(),
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            await EventStore.AppendAsync(c, tx, EventEnvelope.Create(IssueTrackingEvents.ConnectionChanged, new
            {
                status = "connected",
            }, at: now), ct).ConfigureAwait(false);
            return old;
        }, ct).ConfigureAwait(false);
        if (previous is not null && previous != id)
        {
            DeleteCredentials(previous);
        }

        outbox.Notify();
    }

    private Task UpdateGlobalAsync(string sql, object args, CancellationToken ct) =>
        UpdateGlobalAsync(sql, args, "updated", ct);

    private async Task UpdateGlobalAsync(string sql, object args, string eventStatus, CancellationToken ct)
    {
        await db.WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(new CommandDefinition(sql, args, tx, cancellationToken: ct)).ConfigureAwait(false);
            await EventStore.AppendAsync(c, tx, EventEnvelope.Create(IssueTrackingEvents.ConnectionChanged, new
            {
                status = eventStatus,
            }, at: time.GetUtcNow()), ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        outbox.Notify();
    }

    private async Task<T> RunGatewayAsync<T>(Row row, Func<Task<T>> action, CancellationToken ct)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (JiraException ex) when (ex.Code == "reauth_required")
        {
            await MarkReconnectRequiredAsync(row, ex.Message, ct).ConfigureAwait(false);
            throw;
        }
    }

    private async Task MarkReconnectRequiredAsync(Row row, string detail, CancellationToken ct)
    {
        var stored = ReconnectDetailPrefix + redactor.Redact(detail);
        if (row.Status == "error" && string.Equals(row.Status_Detail, stored, StringComparison.Ordinal))
        {
            return;
        }

        await UpdateGlobalAsync(
            "UPDATE jira_connections SET status = 'error', status_detail = @detail, updated_at = @now WHERE id = @id",
            new
            {
                id = row.Id,
                detail = stored,
                now = time.GetUtcNow().ToUnixTimeMilliseconds(),
            },
            "reconnectRequired",
            ct).ConfigureAwait(false);
    }

    private void Publish(string status) =>
        _ = events.PublishAsync(EventEnvelope.Create(IssueTrackingEvents.ConnectionChanged, new
        {
            status,
        }, at: time.GetUtcNow()));

    private async Task<(Row Row, JiraAuth Auth, string CloudId)> RequireSiteAsync(CancellationToken ct)
    {
        var row = await ReadGlobalAsync(ct).ConfigureAwait(false) ?? throw NotConnected();
        if (IsReconnectRequired(row))
        {
            throw new JiraException("reauth_required", CleanDetail(row) ?? "Reconnect Jira to continue.", 401);
        }

        if (string.IsNullOrEmpty(row.Cloud_Id))
        {
            throw new JiraException("no_site", "Choose which Atlassian site to use in Jira settings.");
        }

        return (row, AuthOf(row), row.Cloud_Id);
    }

    private async Task<Row?> ReadGlobalAsync(CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.QuerySingleOrDefaultAsync<Row>(new CommandDefinition(
            """
            SELECT id, site_url, cloud_id, auth_kind, account_email, sites_json, status, status_detail, last_tested_at
            FROM jira_connections WHERE scope = 'global'
            """, cancellationToken: ct)).ConfigureAwait(false);
    }

    private void DeleteCredentials(string connectionId)
    {
        credentials.Delete(CredentialTokenCache.Kind, connectionId);
        credentials.Delete(JiraGateway.ApiTokenKind, connectionId);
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
