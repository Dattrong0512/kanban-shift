using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.IssueTracking;
using KanbanShift.Modules.IssueTracking.Contracts;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Authentication;

namespace KanbanShift.Tests;

public class IssueTrackingTests
{
    [Fact]
    public async Task Startup_cleans_owned_orphaned_Jira_credentials_and_keeps_live_and_unowned_entries()
    {
        await using var ctx = await SetupAsync();
        await ctx.ConnectAsync();
        var live = await ConnectionIdAsync(ctx);
        var store = ctx.F.Credentials;
        var cleanup = ctx.F.App.Services.GetRequiredService<JiraCredentialCleanup>();
        var orphan = Infrastructure.Ulid.NewUlid();
        var other = Infrastructure.Ulid.NewUlid();
        await cleanup.TrackAsync(orphan, CredentialTokenCache.Kind, CancellationToken.None);
        store.Write(CredentialTokenCache.Kind, orphan, new string('x', 6000));
        store.Write(JiraGateway.ApiTokenKind, other, "different-home");

        await cleanup.StartAsync(CancellationToken.None);
        Assert.DoesNotContain(store.ListTargets(), name => name.Contains(orphan, StringComparison.Ordinal));
        Assert.NotNull(store.Read(JiraGateway.ApiTokenKind, live));
        Assert.NotNull(store.Read(JiraGateway.ApiTokenKind, other));
    }

    [Theory]
    [InlineData("executeWrite")]
    [InlineData("executeDestructive")]
    [InlineData("addCommentToJiraIssue")]
    [InlineData("transitionJiraIssue")]
    public async Task Gateway_rejects_mutations_before_contacting_Atlassian(string tool)
    {
        await using var ctx = await SetupAsync();
        var gateway = ctx.F.App.Services.GetRequiredService<JiraGateway>();
        var auth = new JiraAuth("unconnected", JiraAuthKind.Oauth, null);
        var error = await Assert.ThrowsAsync<JiraException>(() =>
            gateway.CallAsync(auth, tool, new Dictionary<string, object?>(), CancellationToken.None));
        Assert.Equal("read_only", error.Code);
    }

    internal sealed record Ctx(HostFixture F, FakeAtlassianMcp Fake, string Cookie, string Csrf) : IAsyncDisposable
    {
        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null)
        {
            using var c = F.Client();
            var req = new HttpRequestMessage(method, path);
            if (body is not null)
            {
                req.Content = JsonContent.Create(body);
            }

            req.Headers.Add("Cookie", Cookie);
            req.Headers.Add("Origin", F.Origin);
            req.Headers.Add(LocalSecurityMiddleware.CsrfHeader, Csrf);
            return await c.SendAsync(req);
        }

        public async Task<JsonElement> JsonAsync(HttpMethod method, string path, object? body = null, HttpStatusCode expected = HttpStatusCode.OK)
        {
            using var res = await SendAsync(method, path, body);
            var text = await res.Content.ReadAsStringAsync();
            Assert.True(res.StatusCode == expected, $"{method} {path}: expected {(int)expected}, got {(int)res.StatusCode}: {text}");
            return text.Length == 0 ? default : JsonElement.Parse(text);
        }

        public Task<JsonElement> ConnectAsync(string token = FakeAtlassianMcp.Token, HttpStatusCode expected = HttpStatusCode.OK) =>
            JsonAsync(HttpMethod.Post, "/api/jira/connection/api-token", new
            {
                email = FakeAtlassianMcp.Email,
                token,
            }, expected);

        public async ValueTask DisposeAsync()
        {
            await F.DisposeAsync();
            await Fake.DisposeAsync();
        }
    }

    internal static async Task<Ctx> SetupAsync()
    {
        var fake = await FakeAtlassianMcp.StartAsync();
        var f = await HostFixture.StartAsync(s => s.AddSingleton(new JiraOptions
        {
            Endpoint = fake.Endpoint,
            CallTimeout = TimeSpan.FromSeconds(20),
        }));
        var (cookie, csrf) = await f.LoginAsync();
        return new Ctx(f, fake, cookie, csrf);
    }

    [Fact]
    public async Task Api_token_connect_search_and_disconnect()
    {
        await using var ctx = await SetupAsync();
        var initial = await ctx.JsonAsync(HttpMethod.Get, "/api/jira/connection");
        Assert.Equal("disconnected", initial.GetProperty("status").GetString());

        var wrong = await ctx.ConnectAsync("wrong-token", HttpStatusCode.FailedDependency);
        Assert.Equal("reauth_required", wrong.GetProperty("code").GetString());
        Assert.DoesNotContain("wrong-token", wrong.GetRawText(), StringComparison.Ordinal);

        var connected = await ctx.ConnectAsync();
        Assert.Equal("connected", connected.GetProperty("status").GetString());
        Assert.Equal("apiToken", connected.GetProperty("authKind").GetString());
        Assert.Equal("cloud-1", connected.GetProperty("cloudId").GetString());
        Assert.Equal("https://acme.atlassian.net", connected.GetProperty("siteUrl").GetString());
        Assert.DoesNotContain(FakeAtlassianMcp.Token, connected.GetRawText(), StringComparison.Ordinal);

        // The token lives in Credential Manager, the database only has the reference.
        var tracker = ctx.F.App.Services.GetRequiredService<JiraConnectionService>();
        var connectionId = await ConnectionIdAsync(ctx);
        Assert.Equal(FakeAtlassianMcp.Token, ctx.F.Credentials.Read(JiraGateway.ApiTokenKind, connectionId));
        Assert.DoesNotContain(FakeAtlassianMcp.Token, await ScalarAsync(ctx,
            "SELECT group_concat(COALESCE(credential_ref, '') || COALESCE(account_email, '') || sites_json || COALESCE(status_detail, '')) FROM jira_connections"),
            StringComparison.Ordinal);

        for (var i = 1; i <= 3; i++)
        {
            ctx.Fake.AddIssue($"PROJ-{i}", $"Story {i}", "Body");
        }

        var page1 = await ctx.JsonAsync(HttpMethod.Post, "/api/jira/search", new
        {
            jql = "project = PROJ ORDER BY updated DESC",
            maxResults = 2,
        });
        Assert.Equal(2, page1.GetProperty("issues").GetArrayLength());
        Assert.False(page1.GetProperty("isLast").GetBoolean());
        var first = page1.GetProperty("issues")[0];
        Assert.Equal("PROJ-1", first.GetProperty("key").GetString());
        Assert.Equal("To Do", first.GetProperty("status").GetString());
        Assert.Equal("Story", first.GetProperty("issueType").GetString());

        var page2 = await ctx.JsonAsync(HttpMethod.Post, "/api/jira/search", new
        {
            jql = "project = PROJ ORDER BY updated DESC",
            maxResults = 2,
            nextPageToken = page1.GetProperty("nextPageToken").GetString(),
        });
        Assert.Single(page2.GetProperty("issues").EnumerateArray());
        Assert.True(page2.GetProperty("isLast").GetBoolean());
        var searchCall = ctx.Fake.Calls.Last(c => c.Tool == "searchJiraIssuesUsingJql");
        Assert.Equal("cloud-1", searchCall.Args.GetProperty("cloudId").GetString());

        var tested = await ctx.JsonAsync(HttpMethod.Post, "/api/jira/connection/test");
        Assert.Equal("connected", tested.GetProperty("status").GetString());
        Assert.True(tested.GetProperty("lastTestedAt").GetInt64() > 0);
        Assert.Equal(99, ctx.F.App.Services.GetRequiredService<JiraGateway>().RateLimit.Remaining);

        await ctx.JsonAsync(HttpMethod.Delete, "/api/jira/connection", expected: HttpStatusCode.NoContent);
        Assert.Null(ctx.F.Credentials.Read(JiraGateway.ApiTokenKind, connectionId));
        var after = await tracker.GetConnectionAsync();
        Assert.Equal(JiraConnectionStatus.Disconnected, after.Status);
        var notConnected = await ctx.JsonAsync(HttpMethod.Post, "/api/jira/search", new
        {
            jql = "project = PROJ",
        }, HttpStatusCode.Conflict);
        Assert.Equal("not_connected", notConnected.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Multiple_sites_require_a_choice_and_tool_errors_are_typed()
    {
        await using var ctx = await SetupAsync();
        ctx.Fake.Sites.Add(new
        {
            id = "cloud-2",
            name = "beta",
            url = "https://beta.atlassian.net/",
        });
        var connected = await ctx.ConnectAsync();
        Assert.Equal(2, connected.GetProperty("sites").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, connected.GetProperty("cloudId").ValueKind);

        var noSite = await ctx.JsonAsync(HttpMethod.Post, "/api/jira/search", new
        {
            jql = "project = PROJ",
        }, HttpStatusCode.Conflict);
        Assert.Equal("no_site", noSite.GetProperty("code").GetString());

        await ctx.JsonAsync(HttpMethod.Put, "/api/jira/connection/site", new
        {
            cloudId = "nope",
        }, HttpStatusCode.BadRequest);
        var chosen = await ctx.JsonAsync(HttpMethod.Put, "/api/jira/connection/site", new
        {
            cloudId = "cloud-2",
        });
        Assert.Equal("https://beta.atlassian.net", chosen.GetProperty("siteUrl").GetString());

        var tracker = ctx.F.App.Services.GetRequiredService<IIssueTracker>();
        var missing = await Assert.ThrowsAsync<JiraException>(() => tracker.GetIssueAsync("PROJ-404"));
        Assert.Equal("not_found", missing.Code);
        Assert.Equal(404, missing.StatusCode);

        ctx.Fake.AddIssue("PROJ-7", "Login", "## Acceptance Criteria\n- works");
        var issue = await tracker.GetIssueAsync("PROJ-7");
        Assert.Equal("Login", issue.GetProperty("fields").GetProperty("summary").GetString());
        var call = ctx.Fake.Calls.Last(c => c.Tool == "getJiraIssue");
        Assert.Equal("evidence", call.Args.GetProperty("view").GetString());
        Assert.Equal("cloud-2", call.Args.GetProperty("cloudId").GetString());
    }

    [Fact]
    public async Task Project_settings_validate_key_and_ac_source()
    {
        await using var ctx = await SetupAsync();
        using var repo = await GitTestRepo.CreateAsync();
        var project = await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new
        {
            path = repo.Path,
        }, HttpStatusCode.Created);
        var id = project.GetProperty("id").GetString();

        var defaults = await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{id}/jira");
        Assert.Equal(JsonValueKind.Null, defaults.GetProperty("jiraProjectKey").ValueKind);
        Assert.Equal("heading", defaults.GetProperty("acSource").GetProperty("kind").GetString());
        var headings = defaults.GetProperty("acSource").GetProperty("headings").EnumerateArray().Select(h => h.GetString()).ToList();
        Assert.Contains("Acceptance Criteria", headings);
        Assert.Contains("AC", headings);

        var badKey = await ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{id}/jira", new
        {
            jiraProjectKey = "bad key!",
        }, HttpStatusCode.BadRequest);
        Assert.Equal("invalid_project_key", badKey.GetProperty("code").GetString());

        await ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{id}/jira", new
        {
            jiraProjectKey = "PROJ",
            acSource = new
            {
                kind = "field",
            },
        }, HttpStatusCode.BadRequest);

        var saved = await ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{id}/jira", new
        {
            jiraProjectKey = "proj",
            acSource = new
            {
                kind = "field",
                fieldId = "customfield_10042",
                fieldName = "Acceptance Criteria",
            },
        });
        Assert.Equal("PROJ", saved.GetProperty("jiraProjectKey").GetString());

        var again = await ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{id}/jira", new
        {
            jiraProjectKey = "PROJ",
            acSource = new
            {
                kind = "none",
            },
        });
        Assert.Equal("none", again.GetProperty("acSource").GetProperty("kind").GetString());
        var read = await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{id}/jira");
        Assert.Equal("none", read.GetProperty("acSource").GetProperty("kind").GetString());

        await ctx.JsonAsync(HttpMethod.Get, "/api/projects/01UNKNOWN/jira", expected: HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Loopback_authorization_returns_code_or_typed_error()
    {
        using (var ok = LoopbackAuthorization.Start())
        {
            Assert.Equal("127.0.0.1", ok.RedirectUri.Host);
            var context = new AuthorizationCallbackContext
            {
                AuthorizationUri = new Uri("https://auth.example.com/authorize?state=s1"),
                RedirectUri = ok.RedirectUri,
            };
            var opened = new List<Uri>();
            var result = await ok.WaitAsync(context, url =>
            {
                opened.Add(url);
                _ = Task.Run(async () =>
                {
                    using var http = new HttpClient();
                    using var _ = await http.GetAsync(new Uri(ok.RedirectUri + "/favicon.ico"));
                    using var __ = await http.GetAsync(new Uri(ok.RedirectUri + "?code=abc&state=s1&iss=https%3A%2F%2Fauth.example.com"));
                });
            }, TimeSpan.FromSeconds(10), CancellationToken.None);
            Assert.Equal("abc", result!.Code);
            Assert.Equal("s1", result.State);
            Assert.Single(opened);
        }

        using var denied = LoopbackAuthorization.Start();
        var ex = await Assert.ThrowsAsync<JiraException>(() => denied.WaitAsync(new AuthorizationCallbackContext
        {
            AuthorizationUri = new Uri("https://auth.example.com/authorize"),
            RedirectUri = denied.RedirectUri,
        }, _ =>
        {
            Task.Run(async () =>
            {
                using var http = new HttpClient();
                using var __ = await http.GetAsync(new Uri(denied.RedirectUri + "?error=access_denied&state=x"));
            });
        }, TimeSpan.FromSeconds(10), CancellationToken.None));
        Assert.Equal("authorization_denied", ex.Code);

        using var silent = LoopbackAuthorization.Start();
        var timeout = await Assert.ThrowsAsync<JiraException>(() => silent.WaitAsync(new AuthorizationCallbackContext
        {
            AuthorizationUri = new Uri("https://auth.example.com/authorize"),
            RedirectUri = silent.RedirectUri,
        }, _ => { }, TimeSpan.FromMilliseconds(300), CancellationToken.None));
        Assert.Equal("authorization_timeout", timeout.Code);
    }

    [Fact]
    public async Task Loopback_authorization_renders_redirect_card_and_strips_untrusted_origins()
    {
        // Strictly allow only http://127.0.0.1[:port]/ and strip path/query/fragment tokens.
        Assert.Equal("http://127.0.0.1:43210/", LoopbackAuthorization.TryGetReturnOrigin("http", "127.0.0.1:43210")?.AbsoluteUri);
        Assert.Equal(
            "http://127.0.0.1:43210/",
            LoopbackAuthorization.NormalizeReturnOrigin(new Uri("http://127.0.0.1:43210/settings?token=secret#frag"))?.AbsoluteUri);
        Assert.Null(LoopbackAuthorization.TryGetReturnOrigin("https", "127.0.0.1:43210"));
        Assert.Null(LoopbackAuthorization.TryGetReturnOrigin("http", "localhost:43210"));
        Assert.Null(LoopbackAuthorization.TryGetReturnOrigin("http", "evil.example:43210"));
        Assert.Null(LoopbackAuthorization.TryGetReturnOrigin("http", "127.0.0.1@evil.example"));
        Assert.Null(LoopbackAuthorization.NormalizeReturnOrigin(new Uri("https://evil.example/")));

        var untrustedHtml = LoopbackAuthorization.RenderCallbackHtml(true, new Uri("https://evil.example/?token=leak"));
        Assert.DoesNotContain("http-equiv=\"refresh\"", untrustedHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script>", untrustedHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("evil.example", untrustedHtml, StringComparison.OrdinalIgnoreCase);

        string? callbackBody = null;
        string? cacheControl = null;
        string? referrerPolicy = null;
        Task? fetchTask = null;
        using (var ok = LoopbackAuthorization.Start())
        {
            var context = new AuthorizationCallbackContext
            {
                AuthorizationUri = new Uri("https://auth.example.com/authorize?state=s1"),
                RedirectUri = ok.RedirectUri,
            };
            var result = await ok.WaitAsync(context, _ =>
            {
                fetchTask = Task.Run(async () =>
                {
                    using var http = new HttpClient();
                    using var response = await http.GetAsync(new Uri(ok.RedirectUri + "?code=abc&state=s1"));
                    cacheControl = response.Headers.CacheControl?.ToString();
                    referrerPolicy = response.Headers.TryGetValues("Referrer-Policy", out var rp) ? rp.FirstOrDefault() : null;
                    callbackBody = await response.Content.ReadAsStringAsync();
                });
            }, TimeSpan.FromSeconds(10), CancellationToken.None, new Uri("http://127.0.0.1:43210/jira?token=secret-value"));
            Assert.Equal("abc", result!.Code);
        }

        Assert.NotNull(fetchTask);
        await fetchTask;

        Assert.NotNull(callbackBody);
        Assert.Contains("no-store", cacheControl ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Equal("no-referrer", referrerPolicy);
        Assert.Contains("Connected to Jira — Returning to KanbanShift…", callbackBody, StringComparison.Ordinal);
        Assert.Contains("<meta http-equiv=\"refresh\" content=\"1;url=http://127.0.0.1:43210/\">", callbackBody, StringComparison.Ordinal);
        Assert.Contains("window.opener.location.reload();", callbackBody, StringComparison.Ordinal);
        Assert.Contains("window.opener.focus();", callbackBody, StringComparison.Ordinal);
        Assert.Contains("window.location.replace(returnUrl);", callbackBody, StringComparison.Ordinal);
        Assert.Contains("href=\"http://127.0.0.1:43210/\"", callbackBody, StringComparison.Ordinal);
        Assert.Contains("Return to KanbanShift", callbackBody, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-value", callbackBody, StringComparison.Ordinal);

        var errorHtml = LoopbackAuthorization.RenderCallbackHtml(false, new Uri("http://127.0.0.1:43210/"));
        Assert.Contains("Could not connect to Jira", errorHtml, StringComparison.Ordinal);
        Assert.Contains("Return to KanbanShift", errorHtml, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Jira_oauth_callback_returns_only_to_a_browser_session(bool returnToBrowser)
    {
        await using var ctx = await SetupAsync();
        await ctx.JsonAsync(HttpMethod.Post, returnToBrowser ? "/api/jira/connection/oauth" : "/api/jira/connection/oauth?returnToBrowser=false");
        string? authorizeUrl = null;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline && authorizeUrl is null)
        {
            lock (ctx.F.OpenedUrls)
            {
                if (ctx.F.OpenedUrls.Count > 0)
                {
                    authorizeUrl = ctx.F.OpenedUrls[^1];
                }
            }

            if (authorizeUrl is null)
            {
                await Task.Delay(25);
            }
        }

        Assert.NotNull(authorizeUrl);
        var query = System.Web.HttpUtility.ParseQueryString(new Uri(authorizeUrl).Query);
        var callbackUrl = $"{query["redirect_uri"]}?code=fake-auth-code&state={Uri.EscapeDataString(query["state"]!)}&iss={Uri.EscapeDataString(ctx.Fake.BaseOrigin)}";
        using var callbackClient = new HttpClient();
        using var callbackRes = await callbackClient.GetAsync(callbackUrl);
        callbackRes.EnsureSuccessStatusCode();
        var endToEndHtml = await callbackRes.Content.ReadAsStringAsync();
        var expectedOrigin = ctx.F.Origin.TrimEnd('/') + "/";
        if (returnToBrowser)
        {
            Assert.Contains($"<meta http-equiv=\"refresh\" content=\"1;url={expectedOrigin}\">", endToEndHtml, StringComparison.Ordinal);
            Assert.Contains($"href=\"{expectedOrigin}\"", endToEndHtml, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("You can close this tab.", endToEndHtml, StringComparison.Ordinal);
            Assert.DoesNotContain(expectedOrigin, endToEndHtml, StringComparison.Ordinal);
            Assert.DoesNotContain("http-equiv=\"refresh\"", endToEndHtml, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Wrapped_jira_issue_payloads_extract_summary_description_ac_and_search_items()
    {
        var wrappedIssue = JsonElement.Parse("""
            {
              "result": {
                "issue": {
                  "key": "SHOP-1051",
                  "fields": {
                    "summary": "Fix OAuth callback redirect",
                    "description": "## Acceptance Criteria\n- Redirects back to KanbanShift",
                    "status": { "name": "In Progress" },
                    "issueType": { "name": "Bug" }
                  }
                }
              }
            }
            """);
        var unwrapped = JiraJson.UnwrapIssue(wrappedIssue);
        var fields = JiraJson.Fields(wrappedIssue);
        Assert.Equal("SHOP-1051", JiraJson.String(unwrapped, "key"));
        Assert.Equal("Fix OAuth callback redirect", JiraJson.Summary(unwrapped, fields));
        Assert.Contains("Redirects back to KanbanShift", JiraJson.Description(unwrapped, fields), StringComparison.Ordinal);

        var titleAndAdfSummary = JsonElement.Parse("""
            {
              "data": {
                "key": "SHOP-1020",
                "title": "Top-level title fallback"
              }
            }
            """);
        var unwrappedTitle = JiraJson.UnwrapIssue(titleAndAdfSummary);
        Assert.Equal("Top-level title fallback", JiraJson.Summary(unwrappedTitle, JiraJson.Fields(unwrappedTitle)));

        var adfSummary = JsonElement.Parse("""
            {
              "issue": {
                "key": "SHOP-1020",
                "fields": {
                  "summary": {
                    "type": "doc",
                    "content": [
                      {
                        "type": "paragraph",
                        "content": [
                          { "type": "text", "text": "ADF summary heading" }
                        ]
                      }
                    ]
                  }
                }
              }
            }
            """);
        var unwrappedAdf = JiraJson.UnwrapIssue(adfSummary);
        Assert.Equal("ADF summary heading", JiraJson.Summary(unwrappedAdf, JiraJson.Fields(unwrappedAdf)));

        var wrappedSearch = JiraJson.ParseSearchPage(JsonElement.Parse("""
            {
              "result": {
                "results": [
                  {
                    "issue": {
                      "key": "SHOP-1051",
                      "title": "Wrapped search summary",
                      "status": { "name": "To Do" },
                      "issueType": { "name": "Task" }
                    }
                  }
                ],
                "nextPageToken": "page-2",
                "isLast": false
              }
            }
            """));
        var found = Assert.Single(wrappedSearch.Issues);
        Assert.Equal("SHOP-1051", found.Key);
        Assert.Equal("Wrapped search summary", found.Summary);
        Assert.Equal("To Do", found.Status);
        Assert.Equal("Task", found.IssueType);
        Assert.False(wrappedSearch.IsLast);
        Assert.Equal("page-2", wrappedSearch.NextPageToken);

        var fromValues = JiraJson.ParseSearchPage(JsonElement.Parse("""
            {"values":[{"key":"SHOP-1020","fields":{"summary":"From values"}}],"isLast":true}
            """));
        Assert.Equal("From values", Assert.Single(fromValues.Issues).Summary);

        var trailingText = JiraGateway.ParseJson("""{"key":"SHOP-1051","fields":{"summary":"Before warning"}}""" + "\nWarning: markdown fallback");
        Assert.Equal("Before warning", JiraJson.Summary(JiraJson.UnwrapIssue(trailingText), JiraJson.Fields(trailingText)));

        // End-to-end import with a wrapped Atlassian MCP issue envelope must populate real title, description, and AC.
        await using var ctx = await SetupAsync();
        using var repo = await GitTestRepo.CreateAsync();
        await ctx.ConnectAsync();
        var project = await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new
        {
            path = repo.Path,
        }, HttpStatusCode.Created);
        var projectId = project.GetProperty("id").GetString()!;

        ctx.Fake.Issues["SHOP-1051"] = new
        {
            issue = new
            {
                key = "SHOP-1051",
                fields = new
                {
                    summary = "Restore imported ticket summary and description",
                    description = "Details about the fix.\n\n## Acceptance Criteria\n- Summary is not the issue key\n- Description is imported",
                    status = new
                    {
                        name = "In Progress",
                    },
                    issuetype = new
                    {
                        name = "Bug",
                    },
                },
            },
        };

        var imported = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/tickets/import", new
        {
            issueKeys = new[] { "SHOP-1051" },
        });
        Assert.Equal("imported", imported[0].GetProperty("outcome").GetString());
        var ticketId = imported[0].GetProperty("ticketId").GetString()!;
        var detail = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}");
        Assert.Equal("Restore imported ticket summary and description", detail.GetProperty("title").GetString());
        Assert.Contains("Details about the fix.", detail.GetProperty("description").GetString(), StringComparison.Ordinal);
        Assert.Equal(2, detail.GetProperty("acceptanceCriteria").GetArrayLength());

        // Preamble containing brackets before JSON + evidence wrapper + object summary/description values must still parse cleanly.
        var bracketPreamble = JiraGateway.ParseJson(
            "[SHOP-1052] Evidence view payload:\n" +
            """{"evidence":{"key":"SHOP-1052","summary":{"value":"Evidence wrapped summary"},"description":{"markdown":"Body text\n\n## Acceptance Criteria\n- Extracts evidence summary"}}}""");
        var unwrappedEvidence = JiraJson.UnwrapIssue(bracketPreamble);
        var evidenceFields = JiraJson.Fields(unwrappedEvidence);
        Assert.Equal("Evidence wrapped summary", JiraJson.Summary(unwrappedEvidence, evidenceFields));
        Assert.Contains("Body text", JiraJson.Description(unwrappedEvidence, evidenceFields), StringComparison.Ordinal);

        var fenced = JiraGateway.ParseJson("Here is the issue:\n```json\n{\"key\":\"SHOP-1053\",\"summary\":\"Fenced summary\"}\n```");
        Assert.Equal("Fenced summary", JiraJson.Summary(JiraJson.UnwrapIssue(fenced), JiraJson.Fields(fenced)));

        // Auto-heal: a pre-v0.4.1 ticket stored with title == issueKey heals offline from its stored snapshot on GET,
        // and also updates title/description/AC cleanly on POST /refresh.
        ctx.Fake.Issues["SHOP-1054"] = new
        {
            evidence = new
            {
                key = "SHOP-1054",
                summary = "Healed from stored snapshot",
                description = "Snapshot body\n\n## Acceptance Criteria\n- Restored AC",
            },
        };
        var imported2 = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/tickets/import", new
        {
            issueKeys = new[] { "SHOP-1054" },
        });
        var ticket2Id = imported2[0].GetProperty("ticketId").GetString()!;

        // Simulate legacy pre-v0.4.1 row where title had fallen back to issueKey while raw snapshot holds the evidence payload.
        var db = ctx.F.App.Services.GetRequiredService<KanbanShift.Infrastructure.Sqlite.SqliteDatabase>();
        await db.WriteAsync(async (c, tx) =>
        {
            await using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE tickets SET title = 'SHOP-1054' WHERE id = @id; UPDATE ticket_versions SET title = 'SHOP-1054', description = '' WHERE ticket_id = @id;";
            cmd.Parameters.AddWithValue("@id", ticket2Id);
            await cmd.ExecuteNonQueryAsync();
        });

        var healedDetail = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticket2Id}");
        Assert.Equal("Healed from stored snapshot", healedDetail.GetProperty("title").GetString());
        Assert.Contains("Snapshot body", healedDetail.GetProperty("description").GetString(), StringComparison.Ordinal);

        // Now simulate a refresh pulling an updated summary/description/AC from Jira.
        ctx.Fake.Issues["SHOP-1054"] = new
        {
            key = "SHOP-1054",
            summary = "Refreshed flat summary",
            description = "Updated description\n\n## Acceptance Criteria\n- Restored AC\n- Added AC",
        };
        var refreshed = await ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticket2Id}/refresh");
        Assert.Equal("updated", refreshed.GetProperty("outcome").GetString());
        var afterRefresh = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticket2Id}");
        Assert.Equal("Refreshed flat summary", afterRefresh.GetProperty("title").GetString());
        Assert.Contains("Updated description", afterRefresh.GetProperty("description").GetString(), StringComparison.Ordinal);
        Assert.Equal(2, afterRefresh.GetProperty("acceptanceCriteria").GetArrayLength());
    }

    [Fact]
    public void Json_readers_tolerate_shapes_and_rate_limit_waits_for_reset()
    {
        var sites = JiraJson.ParseSites(JsonElement.Parse("""{"resources":[{"id":"c1","name":"a","url":"https://a.atlassian.net/"},{"id":"c1","url":"x"}]}"""));
        Assert.Single(sites);
        Assert.Equal("https://a.atlassian.net", sites[0].Url);

        var page = JiraJson.ParseSearchPage(JsonElement.Parse("""{"issues":[{"key":"A-1","fields":{"summary":"S","status":"Done"}},{"nokey":1}],"isLast":true}"""));
        Assert.Single(page.Issues);
        Assert.Equal("Done", page.Issues[0].Status);
        Assert.Null(page.Issues[0].Priority);
        Assert.True(page.IsLast);

        var time = new ManualTime(DateTimeOffset.UtcNow);
        var limit = new AtlassianRateLimit(time);
        using var exhausted = new HttpResponseMessage(HttpStatusCode.OK);
        exhausted.Headers.Add("X-Ratelimit-Remaining", "0");
        exhausted.Headers.Add("X-Ratelimit-Reset", time.GetUtcNow().AddSeconds(20).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
        limit.Observe(exhausted);
        Assert.InRange(limit.DelayBeforeNext(), TimeSpan.FromSeconds(18), TimeSpan.FromSeconds(21));
        time.Advance(TimeSpan.FromSeconds(25));
        Assert.Equal(TimeSpan.Zero, limit.DelayBeforeNext());

        using var tooMany = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        tooMany.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
        limit.Observe(tooMany);
        Assert.Equal(TimeSpan.FromSeconds(7), limit.DelayBeforeNext());
    }

    private static Task<string> ConnectionIdAsync(Ctx ctx) => ScalarAsync(ctx, "SELECT id FROM jira_connections WHERE scope = 'global'");

    private static async Task<string> ScalarAsync(Ctx ctx, string sql)
    {
        var db = ctx.F.App.Services.GetRequiredService<KanbanShift.Infrastructure.Sqlite.SqliteDatabase>();
        await using var c = await db.OpenReadAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return (string)(await cmd.ExecuteScalarAsync())!;
    }
}
