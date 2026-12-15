using System.Net;
using System.Text.Json;
using KanbanShift.Modules.IssueTracking;
using KanbanShift.Modules.IssueTracking.Contracts;
using KanbanShift.Modules.Tickets;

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
        Assert.Equal(["Đăng nhập bằng email", "Hiển thị lỗi"], FromDescription("### Tieu chi chap nhan\n- Đăng nhập bằng email\n- Hiển thị lỗi\n"));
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

        var fields = AcceptanceCriteriaParser.ListCustomFields(issue);
        Assert.Equal(3, fields.Count);
        Assert.Contains(fields, f => f.Id == "customfield_10042" && f.Name == "Acceptance Criteria" && f.HasValue);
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
        Assert.Equal(AcMatcher.Hash("Đăng  nhập thành công."), AcMatcher.Hash("dang nhap THANH cong"));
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

        var fields = await ctx.JsonAsync(HttpMethod.Get, "/api/jira/issues/PROJ-2/fields");
        Assert.Equal("customfield_10042", fields[0].GetProperty("id").GetString());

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
