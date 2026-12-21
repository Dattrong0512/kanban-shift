using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Git;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.IssueTracking.Contracts;
using KanbanShift.Modules.McpProxy.Contracts;
using KanbanShift.Modules.Tickets;
using KanbanShift.Modules.Tickets.Contracts;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

public sealed class CodexReview2JiraGitTests
{
    [Fact]
    public async Task R2_32_Git_runner_uses_allowlisted_environment_and_hides_parent_secrets_from_pre_commit_hooks()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        var hook = Path.Combine(repo.Path, ".git", "hooks", "pre-commit");
        await File.WriteAllTextAsync(
            hook,
            "#!/bin/sh\necho \"LEAKED_ANTHROPIC=$ANTHROPIC_API_KEY\"\necho \"LEAKED_CUSTOM=$KS_R232_SECRET\"\necho \"PROMPT=$GIT_TERMINAL_PROMPT\"\n",
            new UTF8Encoding(false));
        repo.Write("change.txt", "hello\n");

        var prevAnthropic = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        var prevCustom = Environment.GetEnvironmentVariable("KS_R232_SECRET");
        try
        {
            Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", "sk-ant-r232-secret-value");
            Environment.SetEnvironmentVariable("KS_R232_SECRET", "r232-custom-secret-value");

            var git = new GitService(new SecretRedactor());
            var result = await git.CommitAsync(repo.Path, "PROJ-1: verify clean hook env", ["change.txt"]);

            Assert.DoesNotContain("sk-ant-r232-secret-value", result.HookOutput, StringComparison.Ordinal);
            Assert.DoesNotContain("r232-custom-secret-value", result.HookOutput, StringComparison.Ordinal);
            Assert.Contains("LEAKED_ANTHROPIC=", result.HookOutput, StringComparison.Ordinal);
            Assert.Contains("PROMPT=0", result.HookOutput, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", prevAnthropic);
            Environment.SetEnvironmentVariable("KS_R232_SECRET", prevCustom);
        }
    }

    [Fact]
    public async Task R2_15_Bracketed_filenames_are_treated_as_literal_pathspecs_for_commit_and_diff()
    {
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        repo.Write("routes/[id].ts", "export const route = 'bracketed';\n");
        repo.Write("routes/i.ts", "export const sibling = 'i';\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "-q", "-m", "add route files");

        repo.Write("routes/[id].ts", "export const route = 'bracketed-v2';\n");
        repo.Write("routes/i.ts", "export const sibling = 'i-v2';\n");
        repo.Write("routes/d.ts", "export const untrackedSibling = 'd';\n");

        var diff = new GitDiffService();
        var fileDiff = await diff.GetFileDiffAsync(repo.Path, DiffMode.Current, null, "routes/[id].ts");
        Assert.False(fileDiff.Untracked);
        Assert.Contains("bracketed-v2", fileDiff.Patch, StringComparison.Ordinal);
        Assert.DoesNotContain("routes/i.ts", fileDiff.Patch, StringComparison.Ordinal);
        Assert.DoesNotContain("i-v2", fileDiff.Patch, StringComparison.Ordinal);

        var git = new GitService(new SecretRedactor());
        await git.CommitAsync(repo.Path, "PROJ-1: update bracketed route", ["routes/[id].ts"]);

        var committed = await repo.GitAsync("show", "--name-status", "--format=", "HEAD");
        Assert.Contains("M\troutes/[id].ts", committed, StringComparison.Ordinal);
        Assert.DoesNotContain("routes/i.ts", committed, StringComparison.Ordinal);
        Assert.DoesNotContain("routes/d.ts", committed, StringComparison.Ordinal);

        var status = await git.GetStatusAsync(repo.Path);
        Assert.DoesNotContain(status.Files, f => f.Path == "routes/[id].ts");
        Assert.Contains(status.Files, f => f.Path == "routes/i.ts" && f.Kind == FileChangeKind.Unstaged);
        Assert.Contains(status.Files, f => f.Path == "routes/d.ts" && f.Kind == FileChangeKind.Untracked);
    }

    [Fact]
    public async Task R2_35_Workspace_junction_is_rejected_by_git_diff_plan_export_and_verification_cwd()
    {
        using var outside = new TempDir();
        var outsideSecret = Path.Combine(outside.Path, "secret.txt");
        await File.WriteAllTextAsync(outsideSecret, "TOP_SECRET_OUTSIDE_DATA\n", new UTF8Encoding(false));

        // 1. Direct PathContainment + GitDiffService untracked file read through a junction.
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        var repoJunction = Path.Combine(repo.Path, "linked");
        await CreateJunctionAsync(repoJunction, outside.Path);
        try
        {
            Assert.False(PathContainment.TryResolveInsideRoot(repo.Path, "linked/secret.txt", out _, allowRoot: false));
            Assert.Throws<InvalidOperationException>(() => PathContainment.EnsureSafePathInsideRoot(repo.Path, "linked/secret.txt", allowRoot: false));

            var diff = new GitDiffService();
            var diffEx = await Assert.ThrowsAsync<GitOperationException>(() => diff.GetFileDiffAsync(repo.Path, DiffMode.Current, null, "linked/secret.txt"));
            Assert.Equal("invalid_path", diffEx.Code);
        }
        finally
        {
            RemoveJunction(repoJunction);
        }

        // 2 & 3. Workflow ExportPlanAsync and verification cwd both reject workspace junctions.
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        WorkflowTests.Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Login", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = WorkflowTests.Plan },
            new { match = "Current step: PlanReview.", structured = WorkflowTests.Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new { match = "Current step: Implement.", structured = new { summary = "Done", filesChanged = Array.Empty<string>() } });

        await WorkflowTests.StartAsync(env);
        await WorkflowTests.MoveToPlanAfterExplainAsync(env);
        var wf = await WorkflowTests.WaitAsync(env, "testing/blocked");
        var workspace = wf.GetProperty("workspacePath").GetString()!;

        var docsJunction = Path.Combine(workspace, "docs");
        var cwdJunction = Path.Combine(workspace, "escape");
        await CreateJunctionAsync(docsJunction, outside.Path);
        await CreateJunctionAsync(cwdJunction, outside.Path);
        try
        {
            var exportErr = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/plan/export", expected: HttpStatusCode.BadRequest);
            Assert.Equal("invalid_path", exportErr.GetProperty("code").GetString());
            Assert.False(Directory.Exists(Path.Combine(outside.Path, "plans")));

            var markerFile = Path.Combine(outside.Path, "ran.txt");
            var added = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification", new
            {
                name = "junction-cwd",
                command = "echo escaped > ran.txt",
                cwd = "escape",
                timeoutSeconds = 30,
                required = true,
            });
            Assert.Equal("approved", added.GetProperty("status").GetString());

            await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/retry");
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            System.Text.Json.JsonElement blocked = default;
            while (DateTime.UtcNow < deadline)
            {
                blocked = await WorkflowTests.GetAsync(env);
                if (blocked.GetProperty("substate").GetString() == "blocked"
                    && blocked.GetProperty("reason").GetString() == "verificationError")
                {
                    break;
                }

                await Task.Delay(100);
            }

            Assert.Equal("verificationError", blocked.GetProperty("reason").GetString());
            Assert.Contains("does not exist in the workspace", blocked.GetProperty("detail").GetString(), StringComparison.Ordinal);
            Assert.False(File.Exists(markerFile));
        }
        finally
        {
            RemoveJunction(docsJunction);
            RemoveJunction(cwdJunction);
        }
    }

    [Fact]
    public async Task R2_16_Worktree_removal_fails_closed_when_unpushed_commit_check_fails()
    {
        using var repo = await GitTestRepo.CreateAsync();
        using var worktreeRoot = new TempDir();
        var git = new GitService(new SecretRedactor());
        var worktrees = new WorktreeService(git);

        var created = await worktrees.CreateAsync(
            repo.Path,
            worktreeRoot.Path,
            "proj1",
            new WorkspaceRequest("PROJ-16", "Guard removal", WorkspaceMode.Worktree, "main", ReuseExisting: false));
        Assert.True(Directory.Exists(created.Path));

        // Corrupt an unrelated remote-tracking ref so `git status` still reports clean while `rev-list --count HEAD --not --remotes` fails.
        var brokenRef = Path.Combine(repo.Path, ".git", "refs", "remotes", "origin", "broken");
        Directory.CreateDirectory(Path.GetDirectoryName(brokenRef)!);
        await File.WriteAllTextAsync(brokenRef, "deadbeefdeadbeefdeadbeefdeadbeefdeadbeef\n", new UTF8Encoding(false));

        var ex = await Assert.ThrowsAsync<GitOperationException>(() => worktrees.RemoveAsync(repo.Path, created.Path));
        Assert.Equal("unpushed_check_failed", ex.Code);
        Assert.True(Directory.Exists(created.Path));
    }

    [Fact]
    public async Task R2_33_Push_uses_explicit_non_forced_refspec_ignoring_push_default_and_push_remote()
    {
        using var repo = await GitTestRepo.CreateAsync();
        using var decoy = new TempDir();
        await GitTestRepo.RunAsync(decoy.Path, "init", "--bare", "-q", "-b", "main");
        await repo.GitAsync("remote", "add", "decoy", decoy.Path);

        // Create a second local branch that also exists on origin, then add an unpushed commit to it.
        await repo.GitAsync("switch", "-q", "-c", "extra");
        repo.Write("extra.txt", "extra-initial\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "-q", "-m", "extra initial");
        await repo.GitAsync("push", "-q", "-u", "origin", "extra");
        repo.Write("extra.txt", "extra-unpushed\n");
        await repo.GitAsync("commit", "-q", "-am", "extra unpushed commit");

        // Switch back to main, add one commit, and configure aggressive implicit push settings.
        await repo.GitAsync("switch", "-q", "main");
        repo.Write("main-change.txt", "main commit\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "-q", "-m", "main previewed commit");
        await repo.GitAsync("config", "push.default", "matching");
        await repo.GitAsync("config", "remote.pushDefault", "decoy");
        await repo.GitAsync("config", "branch.main.pushRemote", "decoy");

        var git = new GitService(new SecretRedactor());
        var preview = await git.PreviewPublishAsync(repo.Path, null);
        Assert.Equal("origin", preview.Remote);
        Assert.True(preview.HasUpstream);
        Assert.Equal(1, preview.CommitsToPush);

        var pushed = await git.PushAsync(repo.Path, null, acknowledgeSecrets: false);
        Assert.Equal("origin", pushed.Remote);
        Assert.Equal("main", pushed.Branch);

        // Only origin/main received the previewed commit; extra was NOT pushed and decoy received NOTHING.
        var originMain = await GitTestRepo.RunAsync(repo.RemotePath, "log", "--format=%s", "main");
        Assert.Contains("main previewed commit", originMain, StringComparison.Ordinal);

        var originExtra = await GitTestRepo.RunAsync(repo.RemotePath, "log", "--format=%s", "extra");
        Assert.DoesNotContain("extra unpushed commit", originExtra, StringComparison.Ordinal);

        var decoyRefs = await GitTestRepo.RunAsync(decoy.Path, "for-each-ref");
        Assert.Equal(string.Empty, decoyRefs.Trim());
    }

    [Fact]
    public async Task R2_34_Secret_acknowledgement_is_bound_to_preview_token_and_rejects_stale_or_missing_tokens()
    {
        using var repo = await GitTestRepo.CreateAsync();
        const string firstToken = "ghp_111111111111111111111111111111111111";
        const string secondToken = "ghp_222222222222222222222222222222222222";
        repo.Write("a.txt", $"token = {firstToken}\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "-q", "-m", "commit A with secret");

        var git = new GitService(new SecretRedactor());
        var previewA = await git.PreviewPublishAsync(repo.Path, null);
        Assert.Single(previewA.SecretWarnings);
        Assert.False(string.IsNullOrWhiteSpace(previewA.PreviewToken));

        // Missing token cannot acknowledge secrets.
        var missingTokenEx = await Assert.ThrowsAsync<GitOperationException>(() =>
            git.PushAsync(repo.Path, null, acknowledgeSecrets: true, previewToken: null));
        Assert.Equal("preview_stale", missingTokenEx.Code);

        // Add commit B with a second secret after commit A was previewed.
        repo.Write("b.txt", $"token = {secondToken}\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "-q", "-m", "commit B with new secret");

        // Reusing commit A's token is rejected as stale and does NOT push.
        var staleEx = await Assert.ThrowsAsync<GitOperationException>(() =>
            git.PushAsync(repo.Path, null, acknowledgeSecrets: true, previewToken: previewA.PreviewToken));
        Assert.Equal("preview_stale", staleEx.Code);
        var remoteBefore = await GitTestRepo.RunAsync(repo.RemotePath, "log", "--format=%s", "main");
        Assert.DoesNotContain("commit A", remoteBefore, StringComparison.Ordinal);

        // Reviewing the refreshed preview binds consent to the new token and succeeds.
        var previewB = await git.PreviewPublishAsync(repo.Path, null);
        Assert.Equal(2, previewB.SecretWarnings.Count);
        Assert.NotEqual(previewA.PreviewToken, previewB.PreviewToken);

        var pushed = await git.PushAsync(repo.Path, null, acknowledgeSecrets: true, previewToken: previewB.PreviewToken);
        Assert.Equal("main", pushed.Branch);
        var remoteAfter = await GitTestRepo.RunAsync(repo.RemotePath, "log", "--format=%s", "main");
        Assert.Contains("commit B with new secret", remoteAfter, StringComparison.Ordinal);
    }

    [Fact]
    public async Task R2_18_Removing_ticket_during_in_flight_refresh_does_not_recreate_ticket()
    {
        await using var t = new TestDb();
        await new MigrationRunner(t.Db).MigrateAsync();

        var fetchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFetch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseNextFetch = false;
        var tracker = new BlockingIssueTracker(async () =>
        {
            if (pauseNextFetch)
            {
                fetchStarted.TrySetResult();
                await releaseFetch.Task;
            }
        });

        using var service = new TicketsService(t.Db, new OutboxSignal(), tracker, TimeProvider.System);
        var imported = await service.ImportAsync("proj-r2-18", ["PROJ-18"]);
        var ticketId = imported[0].TicketId!;
        Assert.Equal(ImportOutcome.Imported, imported[0].Outcome);

        pauseNextFetch = true;
        var refreshTask = service.RefreshAsync(ticketId);
        await fetchStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(await service.RemoveAsync(ticketId));
        releaseFetch.TrySetResult();

        var refreshed = await refreshTask;
        Assert.Null(refreshed);
        Assert.Null(await service.GetAsync(ticketId));
        Assert.Empty(await service.ListAsync("proj-r2-18"));

        await using var conn = await t.Db.OpenReadAsync();
        var activeRows = await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM tickets WHERE project_id = 'proj-r2-18' AND removed_at IS NULL");
        var totalRows = await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM tickets WHERE project_id = 'proj-r2-18'");
        Assert.Equal(0, activeRows);
        Assert.Equal(1, totalRows);
    }

    private sealed class BlockingIssueTracker(Func<Task> onFetch) : IIssueTracker
    {
        private int _version;

        public Task<JiraConnectionDto> GetConnectionAsync(CancellationToken ct = default) =>
            Task.FromResult(new JiraConnectionDto(
                JiraConnectionStatus.Connected,
                JiraAuthKind.ApiToken,
                "user@example.invalid",
                "cloud-1",
                "https://acme.atlassian.net",
                [new JiraSiteDto("cloud-1", "acme", "https://acme.atlassian.net")],
                null,
                null,
                1));

        public Task<ProjectJiraSettingsDto> GetProjectSettingsAsync(string projectId, CancellationToken ct = default) =>
            Task.FromResult(new ProjectJiraSettingsDto("PROJ", AcSourceDto.Default));

        public Task<JiraSearchPage> SearchAsync(string jql, string? nextPageToken, int maxResults, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<IReadOnlyList<JiraProjectDto>> ListVisibleProjectsAsync(CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<JsonElement> GetIssueAsync(string issueKey, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public async Task<JiraIssueContent> FetchIssueContentAsync(string projectId, string issueKey, CancellationToken ct = default)
        {
            await onFetch();
            var n = Interlocked.Increment(ref _version);
            return new JiraIssueContent(
                issueKey,
                $"Refresh race title v{n}",
                $"Updated description v{n}",
                "Task",
                "Medium",
                "To Do",
                [],
                "2026-12-16T00:00:00Z",
                [$"AC item v{n}"],
                AcFound: true,
                AcSourceDto.Heading,
                $"https://acme.atlassian.net/browse/{issueKey}",
                JsonElement.Parse("{}"))
            {
                CloudId = "cloud-1",
            };
        }

        public Task<IReadOnlyList<JiraFieldDto>> ListIssueFieldsAsync(string issueKey, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<JsonElement> ListCommentsAsync(string issueKey, int startAt, int maxResults, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<JiraCommentPage> GetCommentsAsync(string issueKey, int startAt, int maxResults, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<JiraToolResult> CallReadToolAsync(string tool, IReadOnlyDictionary<string, JsonElement> arguments, string? expectedCloudId = null,
            CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<JiraCacheScope> GetActiveCacheScopeAsync(CancellationToken ct = default) =>
            Task.FromResult(new JiraCacheScope("conn-1", "cloud-1", 1, "https://acme.atlassian.net"));
    }

    [Fact]
    public async Task R2_29_Ticket_bound_mcp_grant_rejects_jira_reads_after_global_site_switch_with_site_mismatch()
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

        ctx.Fake.AddIssue("PROJ-29", "Site A Secret Spec", "## Acceptance Criteria\n- Stay on site A");
        var imported = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/tickets/import", new
        {
            issueKeys = new[] { "PROJ-29" },
        });
        var ticketId = imported[0].GetProperty("ticketId").GetString()!;

        var proxy = ctx.F.App.Services.GetRequiredService<IAgentMcpProxy>();
        await using var client = await McpProxyTests.ConnectAgentAsync(proxy.Grant("s-r2-29", projectId, ticketId));

        var args = new Dictionary<string, object?>
        {
            ["issueIdOrKey"] = "PROJ-29",
        };
        var siteAResult = await client.CallToolAsync("getJiraIssue", args);
        Assert.NotEqual(true, siteAResult.IsError);
        Assert.Contains("Site A Secret Spec", McpProxyTests.Text(siteAResult), StringComparison.Ordinal);

        // Switch active global Jira site to Site B with a colliding issue key.
        await ctx.JsonAsync(HttpMethod.Put, "/api/jira/connection/site", new
        {
            cloudId = "cloud-2",
        });
        ctx.Fake.AddIssue("PROJ-29", "Site B Confidential Billing", "Confidential site B body");
        ctx.Fake.Calls.Clear();

        var switchedResult = await client.CallToolAsync("getJiraIssue", args);
        Assert.True(switchedResult.IsError);
        var switchedText = McpProxyTests.Text(switchedResult);
        Assert.Contains("site_mismatch", switchedText, StringComparison.Ordinal);
        Assert.DoesNotContain("Site B Confidential Billing", switchedText, StringComparison.Ordinal);
        Assert.DoesNotContain("Site A Secret Spec", switchedText, StringComparison.Ordinal);
        Assert.Empty(ctx.Fake.Calls);

        // Switching back to Site A restores access for the bound ticket's grant.
        await ctx.JsonAsync(HttpMethod.Put, "/api/jira/connection/site", new
        {
            cloudId = "cloud-1",
        });
        ctx.Fake.AddIssue("PROJ-29", "Site A Restored", "Back on site A");
        var restored = await client.CallToolAsync("getJiraIssue", args);
        Assert.NotEqual(true, restored.IsError);
        Assert.Contains("Site A Restored", McpProxyTests.Text(restored), StringComparison.Ordinal);
    }

    [Fact]
    public async Task R2_20_Second_bootstrap_exchange_reuses_valid_browser_session_and_preserves_existing_tab_csrf()
    {
        await using var f = await HostFixture.StartAsync();
        var (cookie, firstCsrf) = await f.LoginAsync();
        var sessions = f.App.Services.GetRequiredService<SessionStore>();
        Assert.Equal(1, sessions.Count);

        using var client = f.Client();
        var secondToken = f.IssueToken();
        using var secondExchange = await client.SendAsync(f.Post("/api/auth/exchange", new
        {
            token = secondToken,
        }, cookie: cookie));
        Assert.Equal(HttpStatusCode.OK, secondExchange.StatusCode);
        Assert.False(secondExchange.Headers.Contains("Set-Cookie"));

        var secondCsrf = (await secondExchange.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("csrfToken").GetString();
        Assert.Equal(firstCsrf, secondCsrf);
        Assert.Equal(1, sessions.Count);

        // The second bootstrap token was still consumed single-use.
        using var replay = await client.SendAsync(f.Post("/api/auth/exchange", new
        {
            token = secondToken,
        }, cookie: cookie));
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);

        // Tab 1 can still submit authenticated POST mutations using its original cookie and CSRF token.
        using var mutation = await client.SendAsync(f.Post("/api/auth/logout", cookie: cookie, csrf: firstCsrf));
        Assert.Equal(HttpStatusCode.NoContent, mutation.StatusCode);
    }

    [Fact]
    public async Task R2_38_Logout_aborts_established_signalr_connections_and_rejects_revoked_subscriptions()
    {
        await using var f = await HostFixture.StartAsync();
        var (cookie1, csrf1) = await f.LoginAsync();
        var (cookie2, _) = await f.LoginAsync();

        HubConnection BuildHub(string cookie) => new HubConnectionBuilder()
            .WithUrl(f.Origin + "/hubs/app", o =>
            {
                o.Headers["Cookie"] = cookie;
                o.Headers["Origin"] = f.Origin;
            })
            .Build();

        // Part 1: Logout immediately aborts session 1's active SignalR hub without affecting session 2.
        await using var hub1 = BuildHub(cookie1);
        await using var hub2 = BuildHub(cookie2);
        var hub1Closed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hub2Closed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub1.Closed += ex =>
        {
            hub1Closed.TrySetResult(ex);
            return Task.CompletedTask;
        };
        hub2.Closed += ex =>
        {
            hub2Closed.TrySetResult(ex);
            return Task.CompletedTask;
        };

        await hub1.StartAsync();
        await hub2.StartAsync();
        await hub1.InvokeAsync("SubscribeProject", "proj1");
        await hub2.InvokeAsync("SubscribeProject", "proj1");

        using var client = f.Client();
        using var logout = await client.SendAsync(f.Post("/api/auth/logout", cookie: cookie1, csrf: csrf1));
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);

        await hub1Closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<Exception>(() => hub1.InvokeAsync("SubscribeProject", "proj2"));

        // Session 2 remains connected and can still subscribe.
        Assert.False(hub2Closed.Task.IsCompleted);
        await hub2.InvokeAsync("SubscribeTicket", "ticket2");

        // Part 2: Even before transport abort completes, AppHub methods reject calls whose session was revoked.
        var sessions = f.App.Services.GetRequiredService<SessionStore>();
        var rawSession2 = cookie2[(cookie2.IndexOf('=', StringComparison.Ordinal) + 1)..];
        Assert.NotNull(sessions.Remove(rawSession2));

        var hubEx = await Assert.ThrowsAsync<HubException>(() => hub2.InvokeAsync("SubscribeProject", "proj3"));
        Assert.Contains("unauthorized", hubEx.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task CreateJunctionAsync(string linkPath, string targetPath)
    {
        var psi = new ProcessStartInfo(Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe")
        {
            Arguments = $"/d /s /c \"mklink /J \"{linkPath}\" \"{targetPath}\"\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(psi);
        Assert.NotNull(process);
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
    }

    private static void RemoveJunction(string linkPath)
    {
        if (Directory.Exists(linkPath))
        {
            Directory.Delete(linkPath, recursive: false);
        }
    }
}
