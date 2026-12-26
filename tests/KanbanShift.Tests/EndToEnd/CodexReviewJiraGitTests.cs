using System.Globalization;
using System.Net;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Git;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.IssueTracking.Contracts;
using KanbanShift.Modules.McpProxy.Contracts;
using KanbanShift.Modules.Workflow;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

public sealed class CodexReviewJiraGitTests
{
    [Fact]
    public async Task F09_Switching_jira_sites_rejects_refresh_reimport_comments_and_watcher_with_site_mismatch()
    {
        await using var ctx = await IssueTrackingTests.SetupAsync();
        using var repo = await GitTestRepo.CreateAsync();

        ctx.Fake.Sites.Add(new
        {
            id = "cloud-2",
            name = "beta",
            url = "https://beta.atlassian.net",
            scopes = new[] { "read:jira-work" },
        });
        await ctx.ConnectAsync();
        await ctx.JsonAsync(HttpMethod.Put, "/api/jira/connection/site", new
        {
            cloudId = "cloud-1",
        });

        var project = await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new
        {
            path = repo.Path,
        }, HttpStatusCode.Created);
        var projectId = project.GetProperty("id").GetString()!;

        ctx.Fake.AddIssue("PROJ-1", "Site A Login", "## Acceptance Criteria\n- From site A");
        var imported = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/tickets/import", new
        {
            issueKeys = new[] { "PROJ-1" },
        });
        Assert.Equal("imported", imported[0].GetProperty("outcome").GetString());
        var ticketId = imported[0].GetProperty("ticketId").GetString()!;

        var initialDetail = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}");
        Assert.Equal("cloud-1", initialDetail.GetProperty("jiraCloudId").GetString());
        Assert.Equal("Site A Login", initialDetail.GetProperty("title").GetString());

        await ctx.JsonAsync(HttpMethod.Put, $"/api/tickets/{ticketId}/workflow/watch", new
        {
            mode = "notify",
            minutes = 5,
            dailyLimit = 3,
        });

        // Switch active Jira site to site B, which happens to have an unrelated issue with the same key PROJ-1.
        await ctx.JsonAsync(HttpMethod.Put, "/api/jira/connection/site", new
        {
            cloudId = "cloud-2",
        });
        ctx.Fake.AddIssue("PROJ-1", "Site B Billing", "## Acceptance Criteria\n- Unrelated site B requirement");
        ctx.Fake.Comments["PROJ-1"] = [new { id = "99", author = new { displayName = "Site B User" }, body = "Wrong site comment" }];
        ctx.Fake.Calls.Clear();

        var refreshError = await ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/refresh", expected: HttpStatusCode.Conflict);
        Assert.Equal("site_mismatch", refreshError.GetProperty("code").GetString());

        var reimport = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/tickets/import", new
        {
            issueKeys = new[] { "PROJ-1" },
        });
        Assert.Equal("failed", reimport[0].GetProperty("outcome").GetString());
        Assert.Equal("site_mismatch", reimport[0].GetProperty("errorCode").GetString());

        var commentsError = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}/comments", expected: HttpStatusCode.Conflict);
        Assert.Equal("site_mismatch", commentsError.GetProperty("code").GetString());

        var watcher = ctx.F.App.Services.GetRequiredService<TicketWatcher>();
        await watcher.CheckDueAsync(CancellationToken.None);
        var watch = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}/workflow/watch");
        Assert.Equal("site_mismatch", watch.GetProperty("outcome").GetString());
        Assert.Equal(JsonValueKind.Null, watch.GetProperty("lastCheck").ValueKind);

        // None of those blocked cross-site checks contacted Jira for PROJ-1 on cloud-2.
        Assert.Empty(ctx.Fake.Calls);

        // Ticket A remains intact on version 1 with site A's requirement.
        var preserved = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}");
        Assert.Equal(1, preserved.GetProperty("version").GetInt32());
        Assert.Equal("Site A Login", preserved.GetProperty("title").GetString());
        Assert.Equal("cloud-1", preserved.GetProperty("jiraCloudId").GetString());

        // Switching back to site A allows normal refresh.
        await ctx.JsonAsync(HttpMethod.Put, "/api/jira/connection/site", new
        {
            cloudId = "cloud-1",
        });
        ctx.Fake.AddIssue("PROJ-1", "Site A Login v2", "## Acceptance Criteria\n- Updated on site A");
        var refreshed = await ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/refresh");
        Assert.Equal("updated", refreshed.GetProperty("outcome").GetString());
        Assert.Equal(2, refreshed.GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task F09_Migration_0027_upgrades_existing_db_and_protects_legacy_tickets_by_site_origin()
    {
        await using var t = new TestDb();
        var runner = new MigrationRunner(t.Db);
        var all = MigrationRunner.LoadEmbedded();
        var through26 = all.Where(m => m.Version <= 26).ToList();

        Assert.Equal(26, (await runner.MigrateAsync(through26)).Count);

        await t.Db.WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(
                """
                INSERT INTO tickets(id, project_id, issue_key, title, jira_url, board_column, current_ticket_version, ac_found, last_activity_at, created_at)
                VALUES ('t-legacy', 'p1', 'PROJ-1', 'Legacy ticket', 'https://acme.atlassian.net/browse/PROJ-1', 'backlog', 1, 0, 100, 100);
                """, transaction: tx);
        });

        var upgraded = await runner.MigrateAsync(all);
        Assert.Contains(27, upgraded);
        Assert.Empty(await runner.MigrateAsync(all));

        await using var r = await t.Db.OpenReadAsync();
        var cols = (await r.QueryAsync<string>("SELECT name FROM pragma_table_info('tickets')")).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("jira_cloud_id", cols);

        var legacyCloudId = await r.ExecuteScalarAsync<string?>("SELECT jira_cloud_id FROM tickets WHERE id = 't-legacy'");
        var legacyUrl = await r.ExecuteScalarAsync<string?>("SELECT jira_url FROM tickets WHERE id = 't-legacy'");
        Assert.Null(legacyCloudId);
        Assert.Equal("https://acme.atlassian.net/browse/PROJ-1", legacyUrl);

        // Legacy rows without jira_cloud_id still reject a different Jira site origin and accept the original site.
        Assert.True(JiraSiteIdentity.Matches(legacyCloudId, legacyUrl, "cloud-1", "https://acme.atlassian.net"));
        Assert.False(JiraSiteIdentity.Matches(legacyCloudId, legacyUrl, "cloud-2", "https://beta.atlassian.net"));
    }

    [Fact]
    public async Task F32_Mcp_proxy_cache_is_isolated_by_project_and_invalidated_on_site_switch_disconnect_and_reconnect()
    {
        await using var ctx = await IssueTrackingTests.SetupAsync();
        ctx.Fake.Sites.Add(new
        {
            id = "cloud-2",
            name = "beta",
            url = "https://beta.atlassian.net",
            scopes = new[] { "read:jira-work" },
        });
        await ctx.ConnectAsync();
        await ctx.JsonAsync(HttpMethod.Put, "/api/jira/connection/site", new
        {
            cloudId = "cloud-1",
        });

        ctx.Fake.AddIssue("PROJ-1", "Site A Issue", "Sensitive site A body");
        ctx.Fake.Calls.Clear();

        var proxy = ctx.F.App.Services.GetRequiredService<IAgentMcpProxy>();
        await using var projectAClient = await McpProxyTests.ConnectAgentAsync(proxy.Grant("s-a", "proj-a", null));
        await using var projectBClient = await McpProxyTests.ConnectAgentAsync(proxy.Grant("s-b", "proj-b", null));

        var args = new Dictionary<string, object?>
        {
            ["issueIdOrKey"] = "PROJ-1",
        };

        var firstA = await projectAClient.CallToolAsync("getJiraIssue", args);
        Assert.NotEqual(true, firstA.IsError);
        Assert.Contains("Site A Issue", McpProxyTests.Text(firstA), StringComparison.Ordinal);
        Assert.Equal(1, ctx.Fake.Calls.Count(c => c.Tool == "getJiraIssue"));

        // Same site, connection, and project hits the 60s cache.
        var cachedA = await projectAClient.CallToolAsync("getJiraIssue", args);
        Assert.NotEqual(true, cachedA.IsError);
        Assert.Contains("Site A Issue", McpProxyTests.Text(cachedA), StringComparison.Ordinal);
        Assert.Equal(1, ctx.Fake.Calls.Count(c => c.Tool == "getJiraIssue"));

        // Another project does not share proj-a's cached entry.
        var firstB = await projectBClient.CallToolAsync("getJiraIssue", args);
        Assert.NotEqual(true, firstB.IsError);
        Assert.Equal(2, ctx.Fake.Calls.Count(c => c.Tool == "getJiraIssue"));

        // Switching sites invalidates/scopes the cache so proj-a never sees cloud-1 data on cloud-2.
        await ctx.JsonAsync(HttpMethod.Put, "/api/jira/connection/site", new
        {
            cloudId = "cloud-2",
        });
        ctx.Fake.AddIssue("PROJ-1", "Site B Issue", "Site B body");

        var afterSwitch = await projectAClient.CallToolAsync("getJiraIssue", args);
        Assert.NotEqual(true, afterSwitch.IsError);
        Assert.Contains("Site B Issue", McpProxyTests.Text(afterSwitch), StringComparison.Ordinal);
        Assert.DoesNotContain("Site A Issue", McpProxyTests.Text(afterSwitch), StringComparison.Ordinal);
        Assert.Equal(3, ctx.Fake.Calls.Count(c => c.Tool == "getJiraIssue"));
        Assert.Equal("cloud-2", ctx.Fake.Calls.Last(c => c.Tool == "getJiraIssue").Args.GetProperty("cloudId").GetString());

        // Disconnecting Jira immediately stops cached responses from being served.
        await ctx.JsonAsync(HttpMethod.Delete, "/api/jira/connection", expected: HttpStatusCode.NoContent);
        var afterDisconnect = await projectAClient.CallToolAsync("getJiraIssue", args);
        Assert.True(afterDisconnect.IsError);
        Assert.Contains("Connect Jira first", McpProxyTests.Text(afterDisconnect), StringComparison.Ordinal);
        Assert.DoesNotContain("Site B Issue", McpProxyTests.Text(afterDisconnect), StringComparison.Ordinal);

        // Reconnecting (new connection id / generation) fetches fresh data even on the same site.
        await ctx.ConnectAsync();
        await ctx.JsonAsync(HttpMethod.Put, "/api/jira/connection/site", new
        {
            cloudId = "cloud-2",
        });
        ctx.Fake.AddIssue("PROJ-1", "Reconnected Issue", "Fresh after reconnect");

        var afterReconnect = await projectAClient.CallToolAsync("getJiraIssue", args);
        Assert.NotEqual(true, afterReconnect.IsError);
        Assert.Contains("Reconnected Issue", McpProxyTests.Text(afterReconnect), StringComparison.Ordinal);
        Assert.Equal(4, ctx.Fake.Calls.Count(c => c.Tool == "getJiraIssue"));
    }

    [Fact]
    public async Task F16_Committing_staged_rename_records_full_rename_and_leaves_no_leftover_deletion()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.GitAsync("mv", "src/app.txt", "src/renamed.txt");
        repo.Write("README.md", "# untouched unstaged edit\n");

        var git = new GitService(new SecretRedactor());
        var result = await git.CommitAsync(repo.Path, "PROJ-1: rename app", ["src/renamed.txt"]);

        Assert.Equal("PROJ-1: rename app", result.Summary);
        var show = await repo.GitAsync("show", "--name-status", "--find-renames", "--format=", "HEAD");
        Assert.Contains("R100\tsrc/app.txt\tsrc/renamed.txt", show, StringComparison.Ordinal);
        Assert.DoesNotContain("README.md", show, StringComparison.Ordinal);

        var status = await git.GetStatusAsync(repo.Path);
        Assert.DoesNotContain(status.Files, f => f.Kind == FileChangeKind.Staged);
        var remaining = Assert.Single(status.Files);
        Assert.Equal("README.md", remaining.Path);
        Assert.Equal(FileChangeKind.Unstaged, remaining.Kind);
    }

    [Fact]
    public async Task F16_Workflow_delivery_preserves_original_path_and_commits_staged_rename_cleanly()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        WorkflowTests.Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Login", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = WorkflowTests.Plan },
            new { match = "Current step: Implement.", structured = new { summary = "Done", filesChanged = Array.Empty<string>() } });
        await WorkflowTests.StartAsync(env);
        await WorkflowTests.MoveToPlanAfterExplainAsync(env);
        var workflow = await WorkflowTests.WaitAsync(env, "testing/blocked");
        var workspace = workflow.GetProperty("workspacePath").GetString()!;

        await GitTestRepo.RunAsync(workspace, "mv", "src/app.txt", "src/renamed.txt");

        var delivery = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/workflow/delivery");
        var file = Assert.Single(delivery.GetProperty("files").EnumerateArray());
        Assert.Equal("src/renamed.txt", file.GetProperty("path").GetString());
        Assert.Equal("staged", file.GetProperty("kind").GetString());
        Assert.Equal("src/app.txt", file.GetProperty("originalPath").GetString());

        var committed = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/delivery/commit", new
        {
            message = "PROJ-1: rename via delivery",
            paths = new[] { "src/renamed.txt" },
        });
        var after = committed.GetProperty("delivery");
        Assert.Equal(0, after.GetProperty("files").GetArrayLength());
        Assert.Equal("committed", after.GetProperty("status").GetString());

        var show = await GitTestRepo.RunAsync(workspace, "show", "--name-status", "--find-renames", "--format=", "HEAD");
        Assert.Contains("R100\tsrc/app.txt\tsrc/renamed.txt", show, StringComparison.Ordinal);
        Assert.Equal("", (await GitTestRepo.RunAsync(workspace, "status", "--porcelain")).Trim());
    }

    [Fact]
    public async Task F17_Explicit_remote_override_targets_selected_remote_instead_of_upstream()
    {
        using var repo = await GitTestRepo.CreateAsync();
        using var backup = new TempDir();
        await GitTestRepo.RunAsync(backup.Path, "init", "--bare", "-q", "-b", "main");
        await repo.GitAsync("remote", "add", "backup", backup.Path);

        repo.Write("backup-only.txt", "hello backup\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "-q", "-m", "commit for backup");

        var git = new GitService(new SecretRedactor());

        var preview = await git.PreviewPublishAsync(repo.Path, "backup");
        Assert.Equal("backup", preview.Remote);
        Assert.False(preview.HasUpstream);
        Assert.Equal("git push backup main", preview.Command);
        Assert.Equal(2, preview.CommitsToPush);

        var pushed = await git.PushAsync(repo.Path, "backup", acknowledgeSecrets: false);
        Assert.Equal("backup", pushed.Remote);
        Assert.Equal("main", pushed.Branch);

        var backupLog = await GitTestRepo.RunAsync(backup.Path, "log", "--format=%s", "main");
        Assert.Contains("commit for backup", backupLog, StringComparison.Ordinal);

        // Origin must NOT have received the push, and upstream tracking stays origin/main.
        var originLog = await GitTestRepo.RunAsync(repo.RemotePath, "log", "--format=%s", "main");
        Assert.DoesNotContain("commit for backup", originLog, StringComparison.Ordinal);
        Assert.Equal("origin/main", (await git.GetStatusAsync(repo.Path)).Upstream);

        // After pushing to backup, backup has 0 outgoing commits while default origin still has 1.
        var backupAfter = await git.PreviewPublishAsync(repo.Path, "backup");
        Assert.Equal(0, backupAfter.CommitsToPush);
        Assert.True(backupAfter.RemoteBranchExists);

        var originPreview = await git.PreviewPublishAsync(repo.Path, null);
        Assert.Equal("origin", originPreview.Remote);
        Assert.True(originPreview.HasUpstream);
        Assert.Equal(1, originPreview.CommitsToPush);
        Assert.Equal("git push", originPreview.Command);
    }

    [Fact]
    public async Task F39_Failed_outgoing_secret_scan_surfaces_warning_and_blocks_silent_push()
    {
        using var repo = await GitTestRepo.CreateAsync();
        repo.Write("outgoing.txt", "content to scan\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "-q", "-m", "outgoing commit");

        // Remove only the blob object so rev-list --count succeeds (1 commit) while git log --patch fails.
        var blobHash = (await repo.GitAsync("rev-parse", "HEAD:outgoing.txt")).Trim();
        var blobPath = Path.Combine(repo.Path, ".git", "objects", blobHash[..2], blobHash[2..]);
        File.SetAttributes(blobPath, FileAttributes.Normal);
        File.Delete(blobPath);

        var git = new GitService(new SecretRedactor());
        var preview = await git.PreviewPublishAsync(repo.Path, null);

        Assert.True(preview.SecretScanFailed);
        var warning = Assert.Single(preview.SecretWarnings);
        Assert.StartsWith("Could not scan outgoing commits for secrets:", warning, StringComparison.Ordinal);

        var ex = await Assert.ThrowsAsync<GitOperationException>(() => git.PushAsync(repo.Path, null, acknowledgeSecrets: false));
        Assert.Equal("secret_scan_failed", ex.Code);
        Assert.Contains("Could not scan outgoing commits for secrets:", ex.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task F18_Failed_outgoing_count_throws_rev_list_failed_instead_of_zero()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.GitAsync("commit", "-q", "--allow-empty", "-m", "lost");
        await repo.GitAsync("commit", "-q", "--allow-empty", "-m", "last");
        var lost = (await repo.GitAsync("rev-parse", "HEAD~1")).Trim();
        await repo.GitAsync("branch", "--unset-upstream");
        await repo.GitAsync("update-ref", "-d", "refs/remotes/origin/main");
        var file = Path.Combine(repo.Path, ".git", "objects", lost[..2], lost[2..]);
        File.SetAttributes(file, FileAttributes.Normal);
        File.Delete(file);

        var git = new GitService(new SecretRedactor());
        var ex = await Assert.ThrowsAsync<GitOperationException>(() => git.PreviewPublishAsync(repo.Path, null));

        Assert.Equal("rev_list_failed", ex.Code);
    }

    [Fact]
    public async Task An_upstream_that_is_gone_is_published_again()
    {
        using var repo = await GitTestRepo.CreateAsync();
        await repo.GitAsync("commit", "-q", "--allow-empty", "-m", "new");
        await repo.GitAsync("update-ref", "-d", "refs/remotes/origin/main");

        var preview = await new GitService(new SecretRedactor()).PreviewPublishAsync(repo.Path, null);

        Assert.Equal("git push -u origin main", preview.Command);
        Assert.Equal(int.Parse(await repo.GitAsync("rev-list", "--count", "HEAD"), CultureInfo.InvariantCulture), preview.CommitsToPush);
    }

    [Fact]
    public async Task F18_Workflow_delivery_does_not_report_pushed_when_upstream_ref_is_missing()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        WorkflowTests.Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Login", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = WorkflowTests.Plan },
            new { match = "Current step: Implement.", structured = new { summary = "Done", filesChanged = Array.Empty<string>() } });
        await WorkflowTests.StartAsync(env);
        await WorkflowTests.MoveToPlanAfterExplainAsync(env);
        var workflow = await WorkflowTests.WaitAsync(env, "testing/blocked");
        var workspace = workflow.GetProperty("workspacePath").GetString()!;
        var branch = workflow.GetProperty("branch").GetString()!;

        // The branch follows one that is gone on the remote.
        await GitTestRepo.RunAsync(workspace, "config", $"branch.{branch}.remote", "origin");
        await GitTestRepo.RunAsync(workspace, "config", $"branch.{branch}.merge", $"refs/heads/{branch}");

        var delivery = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/workflow/delivery");
        Assert.Equal(JsonValueKind.Null, delivery.GetProperty("status").ValueKind);
        Assert.Equal($"git push -u origin {branch}", delivery.GetProperty("pushCommand").GetString());
    }

    [Fact]
    public async Task F28_Untracked_file_diff_preserves_trailing_blank_lines_and_missing_final_newline()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        repo.Write("blanks.txt", "a\n\n\n");
        repo.Write("no-eol.txt", "a");
        repo.Write("single-blank.txt", "\n");
        repo.Write("empty.txt", "");

        var diff = new GitDiffService();

        var blanks = await diff.GetFileDiffAsync(repo.Path, DiffMode.Current, null, "blanks.txt");
        Assert.Equal("--- /dev/null\n+++ b/blanks.txt\n@@ -0,0 +1,3 @@\n+a\n+\n+\n", blanks.Patch);
        Assert.Equal(6, blanks.Lines);

        var noEol = await diff.GetFileDiffAsync(repo.Path, DiffMode.Current, null, "no-eol.txt");
        Assert.Equal("--- /dev/null\n+++ b/no-eol.txt\n@@ -0,0 +1,1 @@\n+a\n\\ No newline at end of file\n", noEol.Patch);
        Assert.Equal(5, noEol.Lines);

        var singleBlank = await diff.GetFileDiffAsync(repo.Path, DiffMode.Current, null, "single-blank.txt");
        Assert.Equal("--- /dev/null\n+++ b/single-blank.txt\n@@ -0,0 +1,1 @@\n+\n", singleBlank.Patch);
        Assert.Equal(4, singleBlank.Lines);

        var empty = await diff.GetFileDiffAsync(repo.Path, DiffMode.Current, null, "empty.txt");
        Assert.Equal("--- /dev/null\n+++ b/empty.txt\n", empty.Patch);
        Assert.Equal(2, empty.Lines);
    }
}
