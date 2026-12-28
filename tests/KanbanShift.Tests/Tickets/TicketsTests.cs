using System.Net;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.IssueTracking;
using KanbanShift.Modules.IssueTracking.Contracts;
using KanbanShift.Modules.Tickets;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Template;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

public class AcceptanceCriteriaParserTests
{
    private static IReadOnlyList<string> FromDescription(string markdown, IReadOnlyList<string>? headings = null)
    {
        var (items, found) = AcceptanceCriteriaParser.Extract(default, markdown, new AcSourceDto(AcSourceDto.Heading, Headings: headings ?? AcSourceDto.DefaultHeadings));
        Assert.Equal(items.Count > 0, found);
        return items;
    }

    [Fact]
    public void Heading_section_list_items_until_next_heading()
    {
        var items = FromDescription("""
            Intro paragraph.

            ## Acceptance Criteria
            The user can:
            - [ ] sign in with email
              and a password
            * see an error when the password is wrong.
            1. stay signed in for 30 days

            ## Notes
            - not a criterion
            """);
        Assert.Equal(["sign in with email and a password", "see an error when the password is wrong.", "stay signed in for 30 days"], items);
    }

    [Fact]
    public void Vietnamese_and_bold_and_inline_label_headings()
    {
        Assert.Equal(
            [VietnameseSamples.SignInWithEmail, VietnameseSamples.ShowError],
            FromDescription(
                $"### {VietnameseSamples.AcHeadingFolded}\n- {VietnameseSamples.SignInWithEmail}\n- {VietnameseSamples.ShowError}\n",
                [VietnameseSamples.AcHeading]));
        Assert.Equal(["works offline", "syncs later"], FromDescription("**Acceptance criteria:**\n- works offline\n- syncs later\n**Out of scope**\n- nothing"));
        Assert.Equal(["only admins can export"], FromDescription("Story text\nAC: only admins can export"));
        Assert.Equal(["Given a user When they log in Then they see the board", "Given a guest Then they see sign in"],
            FromDescription("# AC\nGiven a user\nWhen they log in\nThen they see the board\n\nGiven a guest\nThen they see sign in\n"));
        Assert.Empty(FromDescription("No criteria here.\n- just a list"));
    }

    [Fact]
    public void Custom_field_source_reads_evidence_customFields_by_id()
    {
        var issue = JsonElement.Parse("""
            {"key":"P-1","fields":{"summary":"S","customFields":{
              "Acceptance Criteria":{"id":"customfield_10042","value":"- one\n- two"},
              "Story points":{"id":"customfield_10016","value":3},
              "Checklist":{"id":"customfield_10050","value":{"type":"doc","content":[{"type":"bulletList","content":[
                 {"type":"listItem","content":[{"type":"paragraph","content":[{"type":"text","text":"adf one"}]}]},
                 {"type":"listItem","content":[{"type":"paragraph","content":[{"type":"text","text":"adf two"}]}]}]}]}}}}}
            """);
        var (items, found) = AcceptanceCriteriaParser.Extract(issue, "", new AcSourceDto(AcSourceDto.Field, "customfield_10042"));
        Assert.True(found);
        Assert.Equal(["one", "two"], items);

        var (adf, _) = AcceptanceCriteriaParser.Extract(issue, "", new AcSourceDto(AcSourceDto.Field, "customfield_10050"));
        Assert.Equal(["adf one", "adf two"], adf);

        var (missing, notFound) = AcceptanceCriteriaParser.Extract(issue, "", new AcSourceDto(AcSourceDto.Field, "customfield_99999"));
        Assert.False(notFound);
        Assert.Empty(missing);
    }
}

public class AcMatcherTests
{
    private static PreviousAc Prev(string key, int seq, string text) => new("id-" + key, key, seq, seq - 1, text, AcMatcher.Hash(text));

    [Fact]
    public void Exact_similar_new_and_removed()
    {
        var previous = new[]
        {
            Prev("AC-1", 1, "User can sign in with email and password"),
            Prev("AC-2", 2, "Show an error when the password is wrong"),
            Prev("AC-3", 3, "Remember the session for 30 days"),
        };
        var match = AcMatcher.Match(previous,
        [
            "Show an error when the password is wrong.",
            "User can sign in with email, password or SSO",
            "Export the board as CSV",
        ]);

        Assert.Equal("AC-2", match.Current[0].Key);
        Assert.Equal("active", match.Current[0].State);
        Assert.Equal("AC-1", match.Current[1].Key);
        Assert.Equal("modified", match.Current[1].State);
        Assert.Null(match.Current[2].Key);
        Assert.Equal("added", match.Current[2].State);
        Assert.Equal("AC-3", Assert.Single(match.Removed).Key);
    }

    [Fact]
    public void Normalization_ignores_case_spacing_diacritics_and_trailing_punctuation()
    {
        Assert.Equal(AcMatcher.Hash(VietnameseSamples.SignInSucceededWithExtraSpace), AcMatcher.Hash(VietnameseSamples.SignInSucceededFoldedMixedCase));
        Assert.NotEqual(AcMatcher.Hash("sign in"), AcMatcher.Hash("sign out"));
    }
}

public class TicketsApiTests
{
    private static async Task<(IssueTrackingTests.Ctx Ctx, string ProjectId, GitTestRepo Repo)> SetupAsync()
    {
        var ctx = await IssueTrackingTests.SetupAsync();
        var repo = await GitTestRepo.CreateAsync();
        var project = await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new
        {
            path = repo.Path,
        }, HttpStatusCode.Created);
        return (ctx, project.GetProperty("id").GetString()!, repo);
    }

    private const string Description = """
        As a user I want to sign in.

        ## Acceptance Criteria
        - User can sign in with email and password
        - Show an error when the password is wrong
        - Remember the session for 30 days
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_fetches_four_issues_at_a_time_once_jira_has_answered(bool startsWithInvalidKey)
    {
        var (ctx, projectId, repo) = await SetupAsync();
        await using var _ = ctx;
        using var __ = repo;
        await ctx.ConnectAsync();
        var keys = Enumerable.Range(1, 9).Select(n => $"PROJ-{n}").ToArray();

        foreach (var key in keys)
        {
            ctx.Fake.AddIssue(key, "Sign in " + key, Description);
        }

        // The first fetch may have to renew the sign-in, so nothing may run next to it. The other eight meet in groups of four.
        var active = 0;
        var peak = 0;
        var besideFirst = 0;
        using var groupOfFour = new Barrier(4);
        ctx.Fake.OnGetIssue = key =>
        {
            var now = Interlocked.Increment(ref active);

            if (key == "PROJ-1")
            {
                Thread.Sleep(300);
                Volatile.Write(ref besideFirst, Volatile.Read(ref active) - 1);
            }
            else
            {
                InterlockedMax(ref peak, now);
                groupOfFour.SignalAndWait(TimeSpan.FromSeconds(10));
            }

            Interlocked.Decrement(ref active);
        };

        string[] requested = startsWithInvalidKey ? ["NOT A KEY", .. keys] : keys;
        var imported = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/tickets/import", new
        {
            issueKeys = requested,
        });

        Assert.Equal(0, besideFirst);
        Assert.Equal(4, peak);
        Assert.Equal(requested, imported.EnumerateArray().Select(r => r.GetProperty("issueKey").GetString()));
        Assert.Equal(9, imported.EnumerateArray().Count(r => r.GetProperty("outcome").GetString() == "imported"));
    }

    private static void InterlockedMax(ref int target, int value)
    {
        var seen = Volatile.Read(ref target);

        while (value > seen)
        {
            var before = Interlocked.CompareExchange(ref target, value, seen);

            if (before == seen)
            {
                return;
            }

            seen = before;
        }
    }

    [Fact]
    public async Task Import_stores_each_ticket_without_waiting_for_the_slow_ones()
    {
        var (ctx, projectId, repo) = await SetupAsync();
        await using var _ = ctx;
        using var __ = repo;
        await ctx.ConnectAsync();
        string[] keys = ["PROJ-1", "PROJ-2", "PROJ-3"];

        foreach (var key in keys)
        {
            ctx.Fake.AddIssue(key, "Sign in " + key, Description);
        }

        using var release = new ManualResetEventSlim();
        ctx.Fake.OnGetIssue = key =>
        {
            if (key == "PROJ-3")
            {
                release.Wait(TimeSpan.FromSeconds(30));
            }
        };

        var import = ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/tickets/import", new
        {
            issueKeys = keys,
        });

        // The third issue is still on its way, so a request that is cancelled now keeps the first two.
        var deadline = DateTime.UtcNow.AddSeconds(20);
        var stored = 0;

        while (stored < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
            stored = (await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectId}/tickets")).GetArrayLength();
        }

        Assert.Equal(2, stored);
        Assert.False(import.IsCompleted);
        release.Set();
        Assert.Equal(3, (await import).GetArrayLength());
    }

    [Fact]
    public async Task Import_refresh_versions_and_stable_ac_ids()
    {
        var (ctx, projectId, repo) = await SetupAsync();
        await using var _ = ctx;
        using var __ = repo;

        var notConnected = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/tickets/import", new
        {
            issueKeys = new[] { "PROJ-1" },
        }, HttpStatusCode.Conflict);
        Assert.Equal("not_connected", notConnected.GetProperty("code").GetString());

        await ctx.ConnectAsync();
        ctx.Fake.AddIssue("PROJ-1", "Sign in", Description);

        var imported = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/tickets/import", new
        {
            issueKeys = new[] { "proj-1", "PROJ-404", "not a key" },
        });
        Assert.Equal("imported", imported[0].GetProperty("outcome").GetString());
        Assert.Equal(1, imported[0].GetProperty("version").GetInt32());
        Assert.Equal("failed", imported[1].GetProperty("outcome").GetString());
        Assert.Equal("not_found", imported[1].GetProperty("errorCode").GetString());
        Assert.Equal("invalid_key", imported[2].GetProperty("errorCode").GetString());
        var ticketId = imported[0].GetProperty("ticketId").GetString();

        var cards = await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectId}/tickets");
        var card = Assert.Single(cards.EnumerateArray());
        Assert.Equal("PROJ-1", card.GetProperty("issueKey").GetString());
        Assert.Equal("backlog", card.GetProperty("column").GetString());
        Assert.Equal(3, card.GetProperty("acCount").GetInt32());
        Assert.True(card.GetProperty("acFound").GetBoolean());
        Assert.EndsWith("/browse/PROJ-1", card.GetProperty("jiraUrl").GetString(), StringComparison.Ordinal);

        var detail = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}");
        Assert.Equal(["AC-1", "AC-2", "AC-3"], detail.GetProperty("acceptanceCriteria").EnumerateArray().Select(a => a.GetProperty("key").GetString()));
        Assert.Equal("https://acme.atlassian.net/browse/PROJ-1", detail.GetProperty("jiraUrl").GetString());
        Assert.Contains("sign in", detail.GetProperty("description").GetString(), StringComparison.Ordinal);

        // Same content → no new version; status-only change updates the card in place.
        ctx.Fake.AddIssue("PROJ-1", "Sign in", Description.Replace("\n", "\r\n", StringComparison.Ordinal), status: "In Progress");
        var unchanged = await ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/refresh");
        Assert.Equal("unchanged", unchanged.GetProperty("outcome").GetString());
        Assert.Equal(1, unchanged.GetProperty("version").GetInt32());
        var afterStatus = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}");
        Assert.Equal("In Progress", afterStatus.GetProperty("jiraStatus").GetString());

        // AC-1 reworded, AC-3 dropped, a new criterion added → version 2.
        ctx.Fake.AddIssue("PROJ-1", "Sign in", """
            ## Acceptance Criteria
            - Show an error when the password is wrong
            - User can sign in with email, password or SSO
            - Export the audit log
            """);
        var updated = await ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/refresh");
        Assert.Equal("updated", updated.GetProperty("outcome").GetString());
        Assert.Equal(2, updated.GetProperty("version").GetInt32());
        var compare = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}/workflow/compare?from=1&to=2");
        Assert.DoesNotContain("Export the audit log", compare.GetProperty("before").GetProperty("requirement").GetProperty("description").GetString(), StringComparison.Ordinal);
        Assert.Contains("Export the audit log", compare.GetProperty("after").GetProperty("requirement").GetProperty("description").GetString(), StringComparison.Ordinal);
        Assert.False(compare.GetProperty("before").TryGetProperty("plan", out var _));
        Assert.False(compare.TryGetProperty("patch", out var _));
        Assert.False(compare.TryGetProperty("warning", out var _));
        await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}/workflow/compare?from=1&to=999", expected: HttpStatusCode.NotFound);

        var v2 = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}");
        var ac = v2.GetProperty("acceptanceCriteria").EnumerateArray()
            .Select(a => (a.GetProperty("key").GetString(), a.GetProperty("state").GetString())).ToList();
        Assert.Equal([("AC-2", "active"), ("AC-1", "modified"), ("AC-4", "added"), ("AC-3", "removed")], ac);
        var versions = v2.GetProperty("versions");
        Assert.Equal(2, versions.GetArrayLength());
        var summary = versions[0].GetProperty("changeSummary").GetString()!;
        Assert.StartsWith("Description changed", summary, StringComparison.Ordinal);
        Assert.Contains("AC-1 modified", summary, StringComparison.Ordinal);
        Assert.Contains("AC-3 removed", summary, StringComparison.Ordinal);

        // A removed criterion that comes back gets a new key: keys are never reused.
        ctx.Fake.AddIssue("PROJ-1", "Sign in", """
            ## Acceptance Criteria
            - Show an error when the password is wrong
            - User can sign in with email, password or SSO
            - Export the audit log
            - Remember the session for 30 days
            """);
        await ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/refresh");
        var v3 = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}");
        Assert.Equal(3, v3.GetProperty("version").GetInt32());
        Assert.Equal(["AC-2", "AC-1", "AC-4", "AC-5"],
            v3.GetProperty("acceptanceCriteria").EnumerateArray().Select(a => a.GetProperty("key").GetString()));

        await ctx.JsonAsync(HttpMethod.Delete, $"/api/tickets/{ticketId}", expected: HttpStatusCode.NoContent);
        Assert.Equal(0, (await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectId}/tickets")).GetArrayLength());
        await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}", expected: HttpStatusCode.NotFound);
        var again = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/tickets/import", new
        {
            issueKeys = new[] { "PROJ-1" },
        });
        Assert.Equal("imported", again[0].GetProperty("outcome").GetString());
        Assert.NotEqual(ticketId, again[0].GetProperty("ticketId").GetString());
    }

    [Fact]
    public async Task Ac_from_custom_field_and_missing_ac_is_flagged()
    {
        var (ctx, projectId, repo) = await SetupAsync();
        await using var _ = ctx;
        using var __ = repo;
        await ctx.ConnectAsync();
        await ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{projectId}/jira", new
        {
            jiraProjectKey = "PROJ",
            acSource = new
            {
                kind = "field",
                fieldId = "customfield_10042",
            },
        });
        ctx.Fake.AddIssue("PROJ-2", "Export", "No AC heading here.", customFields: new Dictionary<string, object>
        {
            ["Acceptance Criteria"] = new
            {
                id = "customfield_10042",
                value = "- CSV export\n- Excel export",
            },
        });
        ctx.Fake.AddIssue("PROJ-3", "Spike", "Investigate.");

        var result = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/tickets/import", new
        {
            issueKeys = new[] { "PROJ-2", "PROJ-3" },
        });
        Assert.All(result.EnumerateArray(), r => Assert.Equal("imported", r.GetProperty("outcome").GetString()));

        var cards = (await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectId}/tickets")).EnumerateArray()
            .ToDictionary(c => c.GetProperty("issueKey").GetString()!, c => c);
        Assert.Equal(2, cards["PROJ-2"].GetProperty("acCount").GetInt32());
        Assert.False(cards["PROJ-3"].GetProperty("acFound").GetBoolean());
        Assert.Equal(0, cards["PROJ-3"].GetProperty("acCount").GetInt32());
    }
}

public class TicketLinksAndCommentsTests
{
    [Fact]
    public void Links_parse_parent_subtasks_and_both_link_directions()
    {
        var fields = JsonElement.Parse("""
            {"parent":{"key":"EPIC-1","fields":{"summary":"Auth epic","status":{"name":"In Progress"}}},
             "subtasks":[{"key":"P-2","fields":{"summary":"UI","status":{"name":"Done"}}}],
             "issuelinks":[
               {"type":{"name":"Blocks","inward":"is blocked by","outward":"blocks"},"outwardIssue":{"key":"P-3","fields":{"summary":"API"}}},
               {"type":{"name":"Blocks","inward":"is blocked by","outward":"blocks"},"inwardIssue":{"key":"P-4","fields":{"summary":"DB"}}},
               {"type":{"name":"Relates"},"outwardIssue":{"nokey":true}}],
             "comment":{"total":7}}
            """);
        var links = JiraJson.ParseLinks(fields);
        Assert.Equal(["EPIC-1 parent", "P-2 subtask", "P-3 blocks", "P-4 is blocked by"], links.Select(l => $"{l.Key} {l.Relation}"));
        Assert.Equal("Done", links[1].Status);
        Assert.Equal(7, JiraJson.CommentTotal(fields));
        Assert.Empty(JiraJson.ParseLinks(JsonElement.Parse("{}")));
    }

    [Fact]
    public void Comments_parse_markdown_and_adf_bodies()
    {
        var page = JiraJson.ParseComments(JsonElement.Parse("""
            {"comments":[
              {"id":"10","author":{"displayName":"Alice"},"body":"Looks **good**","created":"2026-12-15T09:00+0700"},
              {"id":11,"author":{"displayName":"Bob"},"body":{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"ADF body"}]}]}},
              {"noid":true}],
             "total":5,"isLast":false}
            """), 0);
        Assert.Equal(2, page.Comments.Count);
        Assert.Equal("Alice", page.Comments[0].Author);
        Assert.Equal("11", page.Comments[1].Id);
        Assert.Equal("ADF body", page.Comments[1].Body);
        Assert.Equal(5, page.Total);
        Assert.False(page.IsLast);
    }

    [Fact]
    public async Task Html_descriptions_are_read_as_text_and_html_stored_earlier_is_no_new_version()
    {
        await using var ctx = await IssueTrackingTests.SetupAsync();
        using var repo = await GitTestRepo.CreateAsync();
        await ctx.ConnectAsync();
        var project = await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new { path = repo.Path }, HttpStatusCode.Created);
        const string html = "<p data-local-id=\"x\">Show <strong>net</strong> prices.</p><h2>Acceptance Criteria</h2><ul><li><p>Tax is shown</p></li></ul>";
        const string text = "Show **net** prices.\n\n## Acceptance Criteria\n\n- Tax is shown";
        ctx.Fake.Issues["PROJ-5"] = new { key = "PROJ-5", fields = new { summary = "Prices", description = html, status = new { name = "To Do" } } };

        var imported = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{project.GetProperty("id").GetString()}/tickets/import",
            new { issueKeys = new[] { "PROJ-5" } });
        var ticketId = imported[0].GetProperty("ticketId").GetString();
        var detail = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}");
        Assert.Equal(text, detail.GetProperty("description").GetString());
        Assert.Equal("Tax is shown", Assert.Single(detail.GetProperty("acceptanceCriteria").EnumerateArray()).GetProperty("text").GetString());

        // As an earlier version of the app stored it.
        await ctx.F.App.Services.GetRequiredService<SqliteDatabase>().WriteAsync((c, tx) => c.ExecuteAsync(
            "UPDATE ticket_versions SET description = @html, content_hash = 'old' WHERE ticket_id = @ticketId", new { html, ticketId }, tx));
        detail = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}");
        Assert.Equal(text, detail.GetProperty("description").GetString());

        var refreshed = await ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/refresh");
        Assert.Equal("unchanged", refreshed.GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Ticket_detail_has_links_and_comments_without_new_versions()
    {
        var ctx = await IssueTrackingTests.SetupAsync();
        await using var _ = ctx;
        using var repo = await GitTestRepo.CreateAsync();
        await ctx.ConnectAsync();
        var project = await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new { path = repo.Path }, HttpStatusCode.Created);
        var projectId = project.GetProperty("id").GetString();

        object Issue(params object[] links) => new
        {
            key = "PROJ-5",
            fields = new
            {
                summary = "Login",
                description = "## AC\n- works",
                status = new { name = "To Do" },
                issuelinks = links,
                comment = new { total = links.Length },
            },
        };
        ctx.Fake.Issues["PROJ-5"] = Issue(new { type = new { outward = "blocks" }, outwardIssue = new { key = "PROJ-6", fields = new { summary = "Pay" } } });
        ctx.Fake.Comments["PROJ-5"] = [new { id = "1", author = new { displayName = "Alice" }, body = "First!", created = "2026-12-15T09:00+0700" }];

        var imported = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/tickets/import", new { issueKeys = new[] { "PROJ-5" } });
        var ticketId = imported[0].GetProperty("ticketId").GetString();
        var detail = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}");
        var link = Assert.Single(detail.GetProperty("links").EnumerateArray());
        Assert.Equal("PROJ-6", link.GetProperty("key").GetString());
        Assert.Equal("blocks", link.GetProperty("relation").GetString());
        Assert.Equal(1, detail.GetProperty("commentCount").GetInt32());

        var comments = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}/comments");
        Assert.Equal("First!", comments.GetProperty("comments")[0].GetProperty("body").GetString());

        // A new link is context, not a requirement change: same version.
        ctx.Fake.Issues["PROJ-5"] = Issue(
            new { type = new { outward = "blocks" }, outwardIssue = new { key = "PROJ-6", fields = new { summary = "Pay" } } },
            new { type = new { inward = "is blocked by" }, inwardIssue = new { key = "PROJ-7", fields = new { summary = "DB" } } });
        var refreshed = await ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/refresh");
        Assert.Equal("unchanged", refreshed.GetProperty("outcome").GetString());
        var after = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}");
        Assert.Equal(2, after.GetProperty("links").GetArrayLength());
        Assert.Equal(2, after.GetProperty("commentCount").GetInt32());

        var settings = await ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{projectId}/jira",
            new { requirementAuthors = new[] { "po-1" } });
        Assert.Equal("po-1", settings.GetProperty("requirementAuthors")[0].GetString());
        ctx.Fake.Comments["PROJ-5"] =
        [
            new { id = "1", author = new { displayName = "po-1" }, body = "Display name spoof" },
            new { id = "2", author = new { accountId = "po-1" }, body = "Must work offline" },
            new { id = "3", body = " [REQ] Add logout\n## AC\n- injected criterion" },
        ];
        var changed = await ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/refresh");
        Assert.Equal(2, changed.GetProperty("version").GetInt32());
        var v2 = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}");
        var description = v2.GetProperty("description").GetString();
        Assert.Contains("Must work offline", description, StringComparison.Ordinal);
        Assert.Contains("Add logout", description, StringComparison.Ordinal);
        Assert.DoesNotContain("Display name spoof", description, StringComparison.Ordinal);
        Assert.Single(v2.GetProperty("acceptanceCriteria").EnumerateArray());
        ctx.Fake.Comments["PROJ-5"].Reverse();
        var stable = await ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/refresh");
        Assert.Equal("unchanged", stable.GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task One_hop_linked_issue_enrichment_fetches_accessible_and_degrades_gracefully()
    {
        var ctx = await IssueTrackingTests.SetupAsync();
        await using var _ = ctx;
        using var repo = await GitTestRepo.CreateAsync();
        await ctx.ConnectAsync();
        var project = await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new { path = repo.Path }, HttpStatusCode.Created);
        var projectId = project.GetProperty("id").GetString();

        ctx.Fake.Issues["PROJ-10"] = new
        {
            key = "PROJ-10",
            fields = new
            {
                summary = "Root",
                description = "Main task description.",
                status = new { name = "To Do" },
                issuelinks = new object[]
                {
                    new { type = new { outward = "relates to" }, outwardIssue = new { key = "PROJ-11", fields = new { summary = "Fallback" } } },
                    new { type = new { outward = "blocks" }, outwardIssue = new { key = "PROJ-404", fields = new { summary = "Secret" } } },
                    new { type = new { outward = "duplicates" }, outwardIssue = new { key = "PROJ-10" } },
                    new { type = new { outward = "relates to" }, outwardIssue = new { key = "PROJ-11" } },
                },
            },
        };
        ctx.Fake.AddIssue("PROJ-11", "Shared Auth Service", "Use OIDC with PKCE for login.", "In Progress");

        var imported = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/tickets/import", new { issueKeys = new[] { "PROJ-10" } });
        var ticketId = imported[0].GetProperty("ticketId").GetString();
        var detail = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}");
        var links = detail.GetProperty("links").EnumerateArray().ToList();

        Assert.Equal(2, links.Count);
        Assert.Equal("PROJ-11", links[0].GetProperty("key").GetString());
        Assert.Equal("Shared Auth Service", links[0].GetProperty("summary").GetString());
        Assert.Equal("Use OIDC with PKCE for login.", links[0].GetProperty("description").GetString());
        Assert.Equal("accessible", links[0].GetProperty("accessStatus").GetString());
        Assert.EndsWith("/browse/PROJ-11", links[0].GetProperty("url").GetString(), StringComparison.Ordinal);

        Assert.Equal("PROJ-404", links[1].GetProperty("key").GetString());
        Assert.Equal("inaccessible", links[1].GetProperty("accessStatus").GetString());
        Assert.EndsWith("/browse/PROJ-404", links[1].GetProperty("url").GetString(), StringComparison.Ordinal);

        Assert.Null(JiraSafeUrl.Sanitize("javascript:alert(1)"));
        Assert.Null(JiraSafeUrl.Sanitize("data:text/html,<script>"));
        Assert.Null(JiraSafeUrl.Sanitize("https://user:pass@example.com/issue"));
        Assert.NotNull(JiraSafeUrl.Sanitize("https://example.atlassian.net/browse/PROJ-11"));
    }

    [Fact]
    public async Task Local_ticket_creation_endpoint_and_schema_are_removed_and_jira_is_the_sole_source()
    {
        var migrations = MigrationRunner.LoadEmbedded();
        Assert.DoesNotContain(migrations, m => m.Version == 74 || m.Name.Contains("local_ticket", StringComparison.OrdinalIgnoreCase));

        await using var ctx = await IssueTrackingTests.SetupAsync();
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        var project = await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new { path = repo.Path }, HttpStatusCode.Created);
        var projectId = project.GetProperty("id").GetString()!;

        using var post = await ctx.SendAsync(HttpMethod.Post, $"/api/projects/{projectId}/tickets", new
        {
            requestId = "local-req-12345678",
            title = "Should be rejected",
            description = "Jira is the only ticket source.",
        });

        // The host fallback accepts every verb, so a missing API route answers 404 and never the automatic 405.
        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);

        // The fallback has the last order. Without it, listing is the only endpoint that can serve this path; "*" is an endpoint for any verb.
        var endpoints = ctx.F.App.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();
        string[] VerbsServing(string path) => [.. endpoints
            .Where(e => e.Order != int.MaxValue
                && new TemplateMatcher(new RouteTemplate(e.RoutePattern), []).TryMatch(path, []))
            .SelectMany(e => e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods is { Count: > 0 } verbs ? verbs : ["*"])];
        Assert.Equal(["GET"], VerbsServing($"/api/projects/{projectId}/tickets"));
        Assert.Equal(["POST"], VerbsServing($"/api/projects/{projectId}/tickets/import"));

        var list = await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectId}/tickets");
        Assert.Equal(0, list.GetArrayLength());

        await using var c = await ctx.F.App.Services.GetRequiredService<SqliteDatabase>().OpenReadAsync();
        var columns = (await c.QueryAsync<string>("SELECT name FROM pragma_table_info('tickets')")).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain("source", columns);
        Assert.DoesNotContain("create_request_id", columns);
        Assert.DoesNotContain("create_request_hash", columns);

        // Import from Jira still creates tickets.
        await ctx.ConnectAsync();
        ctx.Fake.AddIssue("PROJ-1", "From Jira", "## Acceptance Criteria\n- Imported");
        var imported = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/tickets/import", new
        {
            issueKeys = new[] { "PROJ-1" },
        });
        Assert.Equal("imported", Assert.Single(imported.EnumerateArray()).GetProperty("outcome").GetString());

        var afterImport = await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectId}/tickets");
        Assert.Equal("PROJ-1", Assert.Single(afterImport.EnumerateArray()).GetProperty("issueKey").GetString());
    }
}
