using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.IssueTracking;
using KanbanShift.Modules.IssueTracking.Contracts;
using KanbanShift.Modules.McpProxy.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

public sealed class JiraBoardSourceTests
{
    private const string ConnectedSite = "https://your-site.atlassian.net";

    [Theory]
    [InlineData("https://your-site.atlassian.net/jira/software/c/projects/ABC/boards/12", "ABC")]
    [InlineData("https://your-site.atlassian.net/jira/software/c/projects/ABC/boards/12/backlog?selectedIssue=ABC-5#top", "ABC")]
    [InlineData("https://YOUR-SITE.ATLASSIAN.NET/JIRA/SOFTWARE/C/PROJECTS/abc_1/BOARDS/99/timeline", "ABC_1")]
    [InlineData("https://your-site.atlassian.net/jira/software/projects/TEAM2/boards/7", "TEAM2")]
    [InlineData("https://your-site.atlassian.net/jira/software/projects/team2/boards/7/reports?view=velocity", "TEAM2")]
    [InlineData("https://your-site.atlassian.net/jira/core/projects/CORE", "CORE")]
    [InlineData("https://your-site.atlassian.net/jira/core/projects/core/board?filter=mine", "CORE")]
    [InlineData("https://your-site.atlassian.net/browse/ABC-123", "ABC")]
    [InlineData("https://your-site.atlassian.net/browse/app_2-42?focusedCommentId=1#comment", "APP_2")]
    [InlineData("https://your-site.atlassian.net/projects/OPS", "OPS")]
    [InlineData("https://your-site.atlassian.net/projects/ops/issues/OPS-9", "OPS")]
    public void Resolve_board_url_accepts_all_five_supported_shapes(string url, string expectedKey)
    {
        var key = JiraBoardSource.ResolveBoardUrl(url, ConnectedSite);
        Assert.Equal(expectedKey, key);
    }

    [Fact]
    public void Resolve_board_url_allows_matching_http_scheme_for_local_site()
    {
        var key = JiraBoardSource.ResolveBoardUrl("http://127.0.0.1:5050/projects/ABC", "http://127.0.0.1:5050");
        Assert.Equal("ABC", key);
    }

    [Theory]
    [InlineData("https://other-site.atlassian.net/jira/software/c/projects/ABC/boards/12")]
    [InlineData("https://your-site.atlassian.net.evil.example/projects/ABC")]
    [InlineData("https://your-site.atlassian.net:8443/projects/ABC")]
    public void Resolve_board_url_rejects_different_host(string url)
    {
        var ex = Assert.Throws<JiraException>(() => JiraBoardSource.ResolveBoardUrl(url, ConnectedSite));
        Assert.Equal("invalid_host", ex.Code);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a url")]
    [InlineData("/projects/ABC")]
    [InlineData("http://your-site.atlassian.net/projects/ABC")]
    [InlineData("ftp://your-site.atlassian.net/projects/ABC")]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://evil.example@your-site.atlassian.net/projects/ABC")]
    [InlineData("https://your-site.atlassian.net/")]
    [InlineData("https://your-site.atlassian.net/jira/your-work")]
    [InlineData("https://your-site.atlassian.net/wiki/spaces/ABC")]
    [InlineData("https://your-site.atlassian.net/jira/software/c/projects/ABC")]
    [InlineData("https://your-site.atlassian.net/jira/software/c/projects/ABC/boards")]
    [InlineData("https://your-site.atlassian.net/jira/software/c/projects/ABC/boards/notanumber")]
    [InlineData("https://your-site.atlassian.net/jira/software/projects/ABC/boards/abc")]
    [InlineData("https://your-site.atlassian.net/browse/ABC")]
    [InlineData("https://your-site.atlassian.net/browse/ABC-")]
    [InlineData("https://your-site.atlassian.net/browse/ABC-xyz")]
    [InlineData("https://your-site.atlassian.net/browse/ABC-123/extra")]
    [InlineData("https://your-site.atlassian.net/browse/A-123")]
    [InlineData("https://your-site.atlassian.net/projects/A")]
    [InlineData("https://your-site.atlassian.net/projects/1ABC")]
    [InlineData("https://your-site.atlassian.net/projects/AB-C")]
    [InlineData("https://your-site.atlassian.net/projects/ABCDEFGHIJKLMNOPQRSTU")]
    [InlineData("https://your-site.atlassian.net//projects/ABC")]
    public void Resolve_board_url_rejects_invalid_urls_and_bad_keys(string url)
    {
        var ex = Assert.Throws<JiraException>(() => JiraBoardSource.ResolveBoardUrl(url, ConnectedSite));
        Assert.Equal("invalid_url", ex.Code);
    }

    [Fact]
    public void Build_board_source_jql_produces_exact_queries_for_all_views()
    {
        Assert.Equal(
            "project = \"ABC\" AND sprint in openSprints() ORDER BY Rank ASC",
            JiraBoardSource.BuildBoardSourceJql("ABC", BoardSourceView.ActiveSprint));
        Assert.Equal(
            "project = \"ABC\" AND (sprint is EMPTY OR sprint in futureSprints()) AND statusCategory != Done ORDER BY Rank ASC",
            JiraBoardSource.BuildBoardSourceJql("ABC", BoardSourceView.Backlog));
        Assert.Equal(
            "project = \"ABC\" AND statusCategory != Done ORDER BY updated DESC",
            JiraBoardSource.BuildBoardSourceJql("ABC", BoardSourceView.OpenIssues));
    }

    [Theory]
    [InlineData("")]
    [InlineData("A")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTU")]
    [InlineData("abc")]
    [InlineData("AbC")]
    [InlineData("AB C")]
    [InlineData(" ABC")]
    [InlineData("ABC ")]
    [InlineData("1ABC")]
    [InlineData("ABC-1")]
    [InlineData("ABC\" OR 1=1")]
    [InlineData("ABC\n")]
    public void Build_board_source_jql_rejects_invalid_and_injection_keys(string badKey)
    {
        var ex = Assert.Throws<JiraException>(() => JiraBoardSource.BuildBoardSourceJql(badKey, BoardSourceView.ActiveSprint));
        Assert.Equal("invalid_project_key", ex.Code);
    }

    [Fact]
    public void Parse_visible_projects_handles_multiple_shapes_filters_invalid_and_sorts()
    {
        var fromValues = JiraJson.ParseVisibleProjects(JsonElement.Parse("""
            {
              "values": [
                { "key": "ZEBRA", "name": "Zebra" },
                { "key": "abc", "name": "Alpha" },
                { "key": "ABC", "name": "Duplicate Alpha" },
                { "key": "A", "name": "Too short" },
                { "key": "BAD KEY", "name": "Invalid" },
                { "key": "OPS_1", "name": "" },
                { "name": "Missing key" }
              ]
            }
            """));
        Assert.Equal(
        [
            new JiraProjectDto("ABC", "Alpha"),
            new JiraProjectDto("OPS_1", "OPS_1"),
            new JiraProjectDto("ZEBRA", "Zebra"),
        ], fromValues);

        var fromProjects = JiraJson.ParseVisibleProjects(JsonElement.Parse("""
            {
              "projects": [
                { "key": "BETA", "name": "Beta" },
                { "key": "ALPHA", "name": "Alpha" }
              ]
            }
            """));
        Assert.Equal(["ALPHA", "BETA"], fromProjects.Select(p => p.Key));

        var fromArray = JiraJson.ParseVisibleProjects(JsonElement.Parse("""
            [
              { "key": "GAMMA", "name": "Gamma" }
            ]
            """));
        var only = Assert.Single(fromArray);
        Assert.Equal(new JiraProjectDto("GAMMA", "Gamma"), only);
    }

    [Fact]
    public async Task Resolve_endpoint_enforces_host_isolation_with_zero_upstream_calls()
    {
        await using var ctx = await IssueTrackingTests.SetupAsync();
        using var repo = await GitTestRepo.CreateAsync();
        var projectId = await CreateProjectAsync(ctx, repo.Path);

        var disconnected = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/jira/board-source/resolve", new
        {
            url = "https://acme.atlassian.net/jira/software/c/projects/ABC/boards/12",
        }, HttpStatusCode.Conflict);
        Assert.Equal("not_connected", disconnected.GetProperty("code").GetString());

        await ctx.ConnectAsync();
        ctx.Fake.Calls.Clear();
        var beforeRequests = ctx.Fake.McpRequestCount;

        var resolved = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/jira/board-source/resolve", new
        {
            url = "https://acme.atlassian.net/jira/software/c/projects/ABC/boards/12/backlog",
        });
        Assert.Equal("ABC", resolved.GetProperty("projectKey").GetString());

        var wrongHost = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/jira/board-source/resolve", new
        {
            url = "https://other-site.atlassian.net/jira/software/c/projects/ABC/boards/12",
        }, HttpStatusCode.BadRequest);
        Assert.Equal("invalid_host", wrongHost.GetProperty("code").GetString());

        var badPath = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/jira/board-source/resolve", new
        {
            url = "https://acme.atlassian.net/browse/ABC-notanumber",
        }, HttpStatusCode.BadRequest);
        Assert.Equal("invalid_url", badPath.GetProperty("code").GetString());

        // Host and path validation must never contact Atlassian MCP.
        Assert.Empty(ctx.Fake.Calls);
        Assert.Equal(beforeRequests, ctx.Fake.McpRequestCount);

        await ctx.JsonAsync(HttpMethod.Post, "/api/projects/01UNKNOWN/jira/board-source/resolve", new
        {
            url = "https://acme.atlassian.net/projects/ABC",
        }, HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Board_source_persists_updates_and_isolates_per_project()
    {
        await using var ctx = await IssueTrackingTests.SetupAsync();
        using var repoA = await GitTestRepo.CreateAsync();
        using var repoB = await GitTestRepo.CreateAsync();
        var projectA = await CreateProjectAsync(ctx, repoA.Path);
        var projectB = await CreateProjectAsync(ctx, repoB.Path);
        await ctx.ConnectAsync();

        using (var initialRes = await ctx.SendAsync(HttpMethod.Get, $"/api/projects/{projectA}/jira/board-source"))
        {
            Assert.Equal(HttpStatusCode.OK, initialRes.StatusCode);
            Assert.Equal("application/json", initialRes.Content.Headers.ContentType?.MediaType);
            var raw = await initialRes.Content.ReadAsStringAsync();
            Assert.Equal("null", raw);
            Assert.Equal(JsonValueKind.Null, JsonElement.Parse(raw).ValueKind);
        }

        // Reject invalid inputs and cross-site sourceUrl with zero upstream calls.
        ctx.Fake.Calls.Clear();
        var badKey = await ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{projectA}/jira/board-source", new
        {
            projectKey = "A",
            view = "activeSprint",
        }, HttpStatusCode.BadRequest);
        Assert.Equal("invalid_project_key", badKey.GetProperty("code").GetString());

        var badView = await ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{projectA}/jira/board-source", new
        {
            projectKey = "ABC",
            view = "unknownView",
        }, HttpStatusCode.BadRequest);
        Assert.Equal("invalid_view", badView.GetProperty("code").GetString());

        var wrongHost = await ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{projectA}/jira/board-source", new
        {
            projectKey = "ABC",
            view = "activeSprint",
            sourceUrl = "https://other-site.atlassian.net/jira/software/c/projects/ABC/boards/12",
        }, HttpStatusCode.BadRequest);
        Assert.Equal("invalid_host", wrongHost.GetProperty("code").GetString());
        Assert.Empty(ctx.Fake.Calls);

        var savedA = await ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{projectA}/jira/board-source", new
        {
            projectKey = "abc",
            view = "activeSprint",
            sourceUrl = "https://acme.atlassian.net/jira/software/c/projects/ABC/boards/12",
        });
        Assert.Equal("ABC", savedA.GetProperty("projectKey").GetString());
        Assert.Equal("activeSprint", savedA.GetProperty("view").GetString());
        Assert.Equal("https://acme.atlassian.net/jira/software/c/projects/ABC/boards/12", savedA.GetProperty("sourceUrl").GetString());
        Assert.True(savedA.GetProperty("updatedAt").GetInt64() > 0);

        var savedB = await ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{projectB}/jira/board-source", new
        {
            projectKey = "OPS",
            view = "openIssues",
            sourceUrl = (string?)null,
        });
        Assert.Equal("OPS", savedB.GetProperty("projectKey").GetString());
        Assert.Equal("openIssues", savedB.GetProperty("view").GetString());
        Assert.Equal(JsonValueKind.Null, savedB.GetProperty("sourceUrl").ValueKind);

        // Update project A and confirm project B is unaffected.
        var updatedA = await ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{projectA}/jira/board-source", new
        {
            projectKey = "ABC",
            view = "backlog",
            sourceUrl = "   ",
        });
        Assert.Equal("backlog", updatedA.GetProperty("view").GetString());
        Assert.Equal(JsonValueKind.Null, updatedA.GetProperty("sourceUrl").ValueKind);

        var readA = await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectA}/jira/board-source");
        Assert.Equal("ABC", readA.GetProperty("projectKey").GetString());
        Assert.Equal("backlog", readA.GetProperty("view").GetString());
        Assert.Equal(JsonValueKind.Null, readA.GetProperty("sourceUrl").ValueKind);

        var readB = await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectB}/jira/board-source");
        Assert.Equal("OPS", readB.GetProperty("projectKey").GetString());
        Assert.Equal("openIssues", readB.GetProperty("view").GetString());

        await ctx.JsonAsync(HttpMethod.Get, "/api/projects/01UNKNOWN/jira/board-source", expected: HttpStatusCode.NotFound);
        await ctx.JsonAsync(HttpMethod.Put, "/api/projects/01UNKNOWN/jira/board-source", new
        {
            projectKey = "ABC",
            view = "activeSprint",
        }, HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Preview_endpoint_runs_server_jql_pages_results_and_marks_already_on_board()
    {
        await using var ctx = await IssueTrackingTests.SetupAsync();
        using var repo = await GitTestRepo.CreateAsync();
        var projectId = await CreateProjectAsync(ctx, repo.Path);
        await ctx.ConnectAsync();

        var missing = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/jira/board-source/preview",
            expected: HttpStatusCode.NotFound);
        Assert.Equal("not_found", missing.GetProperty("code").GetString());

        ctx.Fake.AddIssue("ABC-1", "First story", "## Acceptance Criteria\n- works");
        ctx.Fake.AddIssue("ABC-2", "Second story", "Body 2", status: "In Progress");
        ctx.Fake.AddIssue("ABC-3", "Third story", "Body 3");

        // Import ABC-2 through the existing ticket import endpoint.
        var imported = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/tickets/import", new
        {
            issueKeys = new[] { "ABC-2" },
        });
        Assert.Equal("imported", imported[0].GetProperty("outcome").GetString());
        var ticketId = imported[0].GetProperty("ticketId").GetString()!;

        // Save activeSprint view and verify empty POST body works and runs exact server JQL.
        await ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{projectId}/jira/board-source", new
        {
            projectKey = "ABC",
            view = "activeSprint",
        });

        var emptyBodyPreview = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/jira/board-source/preview");
        Assert.Equal(3, emptyBodyPreview.GetProperty("issues").GetArrayLength());
        Assert.True(emptyBodyPreview.GetProperty("isLast").GetBoolean());
        Assert.Equal(JsonValueKind.Null, emptyBodyPreview.GetProperty("nextPageToken").ValueKind);
        var lastSearch = ctx.Fake.Calls.Last(c => c.Tool == "searchJiraIssuesUsingJql");
        Assert.Equal(
            "project = \"ABC\" AND sprint in openSprints() ORDER BY Rank ASC",
            lastSearch.Args.GetProperty("jql").GetString());

        // Verify null JSON body also succeeds.
        using (var nullBodyReq = new HttpRequestMessage(HttpMethod.Post, $"/api/projects/{projectId}/jira/board-source/preview"))
        {
            nullBodyReq.Content = new StringContent("null", Encoding.UTF8, "application/json");
            nullBodyReq.Headers.Add("Cookie", ctx.Cookie);
            nullBodyReq.Headers.Add("Origin", ctx.F.Origin);
            nullBodyReq.Headers.Add(LocalSecurityMiddleware.CsrfHeader, ctx.Csrf);
            using var client = ctx.F.Client();
            using var nullRes = await client.SendAsync(nullBodyReq);
            Assert.Equal(HttpStatusCode.OK, nullRes.StatusCode);
        }

        // Verify pagination and alreadyOnBoard flags.
        var page1 = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/jira/board-source/preview", new
        {
            maxResults = 2,
        });
        Assert.False(page1.GetProperty("isLast").GetBoolean());
        var token = page1.GetProperty("nextPageToken").GetString();
        Assert.Equal("page-2", token);
        var p1Issues = page1.GetProperty("issues");
        Assert.Equal(2, p1Issues.GetArrayLength());
        Assert.Equal("ABC-1", p1Issues[0].GetProperty("key").GetString());
        Assert.False(p1Issues[0].GetProperty("alreadyOnBoard").GetBoolean());
        Assert.Equal("ABC-2", p1Issues[1].GetProperty("key").GetString());
        Assert.True(p1Issues[1].GetProperty("alreadyOnBoard").GetBoolean());
        Assert.Equal("In Progress", p1Issues[1].GetProperty("status").GetString());

        var page2 = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/jira/board-source/preview", new
        {
            cursor = token,
            maxResults = 2,
        });
        Assert.True(page2.GetProperty("isLast").GetBoolean());
        Assert.Equal(JsonValueKind.Null, page2.GetProperty("nextPageToken").ValueKind);
        var p2Issue = Assert.Single(page2.GetProperty("issues").EnumerateArray());
        Assert.Equal("ABC-3", p2Issue.GetProperty("key").GetString());
        Assert.False(p2Issue.GetProperty("alreadyOnBoard").GetBoolean());

        // Removing the imported ticket flips alreadyOnBoard back to false.
        await ctx.JsonAsync(HttpMethod.Delete, $"/api/tickets/{ticketId}", expected: HttpStatusCode.NoContent);

        // Verify backlog and openIssues views emit their exact server JQL.
        await ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{projectId}/jira/board-source", new
        {
            projectKey = "ABC",
            view = "backlog",
        });
        var backlogPage = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/jira/board-source/preview");
        Assert.All(backlogPage.GetProperty("issues").EnumerateArray(), item => Assert.False(item.GetProperty("alreadyOnBoard").GetBoolean()));
        Assert.Equal(
            "project = \"ABC\" AND (sprint is EMPTY OR sprint in futureSprints()) AND statusCategory != Done ORDER BY Rank ASC",
            ctx.Fake.Calls.Last(c => c.Tool == "searchJiraIssuesUsingJql").Args.GetProperty("jql").GetString());

        await ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{projectId}/jira/board-source", new
        {
            projectKey = "ABC",
            view = "openIssues",
        });
        await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/jira/board-source/preview");
        Assert.Equal(
            "project = \"ABC\" AND statusCategory != Done ORDER BY updated DESC",
            ctx.Fake.Calls.Last(c => c.Tool == "searchJiraIssuesUsingJql").Args.GetProperty("jql").GetString());

        await ctx.JsonAsync(HttpMethod.Post, "/api/projects/01UNKNOWN/jira/board-source/preview",
            expected: HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Projects_endpoint_lists_via_readonly_executeRead_and_falls_back_with_501()
    {
        await using var ctx = await IssueTrackingTests.SetupAsync();
        using var repo = await GitTestRepo.CreateAsync();
        var projectId = await CreateProjectAsync(ctx, repo.Path);

        ctx.Fake.Projects.Clear();
        ctx.Fake.Projects.Add(new
        {
            key = "ZEBRA",
            name = "Zebra Project",
        });
        ctx.Fake.Projects.Add(new
        {
            key = "ABC",
            name = "Alpha Board",
        });

        await ctx.ConnectAsync();
        ctx.Fake.Calls.Clear();

        var listed = await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectId}/jira/projects");
        Assert.Equal(2, listed.GetArrayLength());
        Assert.Equal("ABC", listed[0].GetProperty("key").GetString());
        Assert.Equal("Alpha Board", listed[0].GetProperty("name").GetString());
        Assert.Equal("ZEBRA", listed[1].GetProperty("key").GetString());
        Assert.Equal("Zebra Project", listed[1].GetProperty("name").GetString());

        var call = Assert.Single(ctx.Fake.Calls);
        Assert.Equal("executeRead", call.Tool);
        Assert.Equal("cloud-1", call.Args.GetProperty("cloudId").GetString());
        Assert.Equal("getVisibleJiraProjects", call.Args.GetProperty("name").GetString());

        // getVisibleJiraProjects is gateway-only; agents via MCP Proxy cannot invoke it, and write ops remain blocked.
        Assert.Contains("getVisibleJiraProjects", JiraGateway.AllowedGatewayReadOperations);
        Assert.DoesNotContain("getVisibleJiraProjects", JiraGateway.AllowedReadOperations);

        var proxy = ctx.F.App.Services.GetRequiredService<IAgentMcpProxy>();
        var access = proxy.Grant("board-source-agent", projectId, null);
        await using var agentClient = await McpProxyTests.ConnectAgentAsync(access);
        ctx.Fake.Calls.Clear();

        var agentProjectsCall = await agentClient.CallToolAsync("executeRead", new Dictionary<string, object?>
        {
            ["name"] = "getVisibleJiraProjects",
        });
        Assert.True(agentProjectsCall.IsError);
        Assert.Empty(ctx.Fake.Calls);

        var gateway = ctx.F.App.Services.GetRequiredService<JiraGateway>();
        var auth = new JiraAuth("contract-check", JiraAuthKind.ApiToken, FakeAtlassianMcp.Email);
        var blockedOp = await Assert.ThrowsAsync<JiraException>(() => gateway.CallAsync(auth, "executeRead", new Dictionary<string, object?>
        {
            ["name"] = "createJiraIssue",
        }, CancellationToken.None));
        Assert.Equal("read_only", blockedOp.Code);
        Assert.Equal(403, blockedOp.StatusCode);
        Assert.Empty(ctx.Fake.Calls);

        // Upstream 404 unsupported operation -> HTTP 501 not_implemented.
        ctx.Fake.SupportListProjects = false;
        ctx.Fake.UnsupportedProjectsStatus = StatusCodes.Status404NotFound;
        ctx.Fake.UnsupportedProjectsMessage = "Unknown operation 'getVisibleJiraProjects'.";
        var fallback404 = await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectId}/jira/projects",
            expected: HttpStatusCode.NotImplemented);
        Assert.Equal("not_implemented", fallback404.GetProperty("code").GetString());

        // Upstream 400 unknown/unsupported operation -> HTTP 501 not_implemented.
        ctx.Fake.UnsupportedProjectsStatus = StatusCodes.Status400BadRequest;
        ctx.Fake.UnsupportedProjectsMessage = "Operation getVisibleJiraProjects is not supported.";
        var fallback400 = await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectId}/jira/projects",
            expected: HttpStatusCode.NotImplemented);
        Assert.Equal("not_implemented", fallback400.GetProperty("code").GetString());

        await ctx.JsonAsync(HttpMethod.Get, "/api/projects/01UNKNOWN/jira/projects", expected: HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Migration_0031_applies_on_fresh_database_and_upgrade_from_0030()
    {
        // Fresh database: all embedded migrations including 0031 apply cleanly.
        await using (var fresh = new TestDb())
        {
            var runner = new MigrationRunner(fresh.Db);
            var applied = await runner.MigrateAsync();
            Assert.Contains(31, applied);
            Assert.Empty(await runner.MigrateAsync());

            await AssertBoardSourceTableAsync(fresh.Db);
        }

        // Upgrade path: migrate 0001-0030, seed existing jira_connections data, then upgrade to 0031.
        await using (var upgraded = new TestDb())
        {
            var runner = new MigrationRunner(upgraded.Db);
            var all = MigrationRunner.LoadEmbedded();
            var through30 = all.Where(m => m.Version <= 30).ToList();
            Assert.Equal(30, (await runner.MigrateAsync(through30)).Count);

            await upgraded.Db.WriteAsync(async (c, tx) =>
            {
                await c.ExecuteAsync(
                    """
                    INSERT INTO jira_connections(id, scope, project_id, jira_project_key, created_at, updated_at)
                    VALUES ('conn-1', 'project', 'proj-1', 'ABC', 1000, 1000)
                    """, transaction: tx);
            });

            var delta = await runner.MigrateAsync(all);
            Assert.Contains(31, delta);
            Assert.Empty(await runner.MigrateAsync(all));

            await AssertBoardSourceTableAsync(upgraded.Db);

            await using var r = await upgraded.Db.OpenReadAsync();
            var existingKey = await r.ExecuteScalarAsync<string>("SELECT jira_project_key FROM jira_connections WHERE id = 'conn-1'");
            Assert.Equal("ABC", existingKey);
        }
    }

    private static async Task AssertBoardSourceTableAsync(SqliteDatabase db)
    {
        await using var r = await db.OpenReadAsync();
        Assert.Equal(1, await r.ExecuteScalarAsync<long>("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='jira_board_sources'"));
        var cols = (await r.QueryAsync<string>("SELECT name FROM pragma_table_info('jira_board_sources')")).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("project_id", cols);
        Assert.Contains("project_key", cols);
        Assert.Contains("view", cols);
        Assert.Contains("source_url", cols);
        Assert.Contains("updated_at", cols);

        await db.WriteAsync((c, tx) => c.ExecuteAsync(
            """
            INSERT INTO jira_board_sources(project_id, project_key, view, source_url, updated_at)
            VALUES ('p1', 'ABC', 'activeSprint', 'https://your-site.atlassian.net/projects/ABC', 1765700000000)
            """, transaction: tx));

        // Invalid view must be rejected by CHECK constraint.
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => db.WriteAsync((c, tx) => c.ExecuteAsync(
            """
            INSERT INTO jira_board_sources(project_id, project_key, view, source_url, updated_at)
            VALUES ('p2', 'ABC', 'invalidView', NULL, 1765700000000)
            """, transaction: tx)));
    }

    private static async Task<string> CreateProjectAsync(IssueTrackingTests.Ctx ctx, string repoPath)
    {
        var project = await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new
        {
            path = repoPath,
        }, HttpStatusCode.Created);
        return project.GetProperty("id").GetString()!;
    }
}
