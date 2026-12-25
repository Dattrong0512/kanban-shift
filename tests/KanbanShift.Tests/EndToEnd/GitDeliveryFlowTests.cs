using System.Net;
using System.Text.Json;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Tests;

/// <summary>Git delivery over HTTP with real repositories: base update, conflicts between tickets and with the base, and the pull request.</summary>
public sealed class GitDeliveryFlowTests
{
    private static readonly string[] Shared = ["shared.txt"];

    private sealed record Checkouts(SessionsTests.Env Env)
    {
        private string Url => $"/api/projects/{Env.ProjectId}/git/checkouts";

        public async Task<string> IdOfAsync(string branch)
        {
            var list = await Env.Ctx.JsonAsync(HttpMethod.Get, Url);
            return list.EnumerateArray().Single(c => c.GetProperty("branch").GetString() == branch).GetProperty("id").GetString()!;
        }

        public Task<JsonElement> PostAsync(string id, string action, object body, HttpStatusCode expected = HttpStatusCode.OK) =>
            Env.Ctx.JsonAsync(HttpMethod.Post, $"{Url}/{id}/{action}", body, expected);
    }

    private static async Task<JsonElement> ImplementedAsync(SessionsTests.Env env, int ticket = 0)
    {
        await WorkflowTests.StartAsync(env, ticket);
        await WorkflowTests.MoveToPlanAfterExplainAsync(env, ticket);
        return await WorkflowTests.WaitAsync(env, "testing/blocked", ticket);
    }

    private static object Step(string step, object structured) => new
    {
        match = $"Current step: {step}.",
        structured,
    };

    private static object Implement(string match, string file, string text) => new
    {
        match,
        structured = new
        {
            summary = "Done.",
            filesChanged = new[] { file },
        },
        writeFiles = new Dictionary<string, string> { [file] = text },
    };

    private static object[] Script(params object[] implement) =>
    [
        Step("Explain", new { summary = "Sign-in.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() }),
        Step("Plan", WorkflowTests.Plan),
        Step("PlanReview", WorkflowTests.Review("approved", ("AC-1", "met"), ("AC-2", "met"))),
        .. implement,
    ];

    [Fact]
    public async Task Ai_resolves_a_conflict_with_the_base_and_the_user_finishes_the_merge()
    {
        await using var env = await SessionsTests.SetupAsync(tickets: 2, description: WorkflowTests.WithAc);
        WorkflowTests.Script(env.Claude, Script(
            Implement("Resolve the active Git conflicts", "shared.txt", "ticket and base\n"),
            Implement("Current step: Implement.", "shared.txt", "ticket\n")));
        var git = new Checkouts(env);
        var workflow = await ImplementedAsync(env);
        var branch = workflow.GetProperty("branch").GetString()!;
        var folder = workflow.GetProperty("workspacePath").GetString()!;
        var file = Path.Combine(folder, "shared.txt");
        var id = await git.IdOfAsync(branch);
        await git.PostAsync(id, "commit", new { scope = "all", message = "Ticket work" });
        await env.Repo.PushFromOtherCloneAsync("shared.txt", "base\n");
        await git.PostAsync(id, "fetch", new { });

        var comparison = await git.PostAsync(id, "compare", new { scope = "base" });
        Assert.Equal(Shared, comparison.GetProperty("preview").GetProperty("conflictingFiles").EnumerateArray().Select(f => f.GetString()));
        Assert.Equal("ticket\n", await File.ReadAllTextAsync(file));

        var token = comparison.GetProperty("token").GetString();
        await git.PostAsync(id, "prepare-conflicts", new { scope = "base", token, expected = env.Tickets[1] }, HttpStatusCode.Conflict);
        await git.PostAsync(id, "prepare-conflicts", new { scope = "base", token, expected = env.Tickets[0] });
        Assert.Contains("<<<<<<< ", await File.ReadAllTextAsync(file), StringComparison.Ordinal);

        // Files with conflict markers can be neither staged nor committed.
        id = await git.IdOfAsync(branch);
        var stage = await git.PostAsync(id, "stage", new { paths = Shared }, HttpStatusCode.Conflict);
        Assert.Equal("unresolved", stage.GetProperty("code").GetString());
        var all = await git.PostAsync(id, "commit", new { scope = "all", message = "Too early" }, HttpStatusCode.Conflict);
        Assert.Equal("unresolved_conflicts", all.GetProperty("code").GetString());

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/changeCode", new
        {
            text = "Resolve the active Git conflicts in this ticket workspace.",
        });
        workflow = await WorkflowTests.WaitAsync(env, "testing/blocked");
        Assert.Equal(2, workflow.GetProperty("revision").GetInt32());
        Assert.Equal("ticket and base\n", await File.ReadAllTextAsync(file));

        // The agent only edited the file. The merge is still open and waits for the user.
        await GitTestRepo.RunAsync(folder, "rev-parse", "--verify", "MERGE_HEAD");
        id = await git.IdOfAsync(branch);
        await git.PostAsync(id, "stage", new { paths = Shared });
        await git.PostAsync(id, "commit", new { scope = "staged", message = "Merge main" });
        Assert.Equal(3, (await GitTestRepo.RunAsync(folder, "rev-list", "--parents", "-n", "1", "HEAD")).Split(' ').Length);
        comparison = await git.PostAsync(await git.IdOfAsync(branch), "compare", new { scope = "base" });
        Assert.True(comparison.GetProperty("preview").GetProperty("alreadyUpToDate").GetBoolean());
    }

    [Fact]
    public async Task Two_tickets_show_their_conflict_and_one_merges_into_the_selected_branch()
    {
        await using var env = await SessionsTests.SetupAsync(tickets: 2, description: WorkflowTests.WithAc);
        WorkflowTests.Script(env.Claude, Script(Implement("Current step: Implement.", "shared.txt", "first\n")));
        var git = new Checkouts(env);
        var first = (await ImplementedAsync(env)).GetProperty("branch").GetString()!;
        WorkflowTests.Script(env.Claude, Script(Implement("Current step: Implement.", "shared.txt", "second\n")));
        var second = (await ImplementedAsync(env, 1)).GetProperty("branch").GetString()!;
        await git.PostAsync(await git.IdOfAsync(first), "commit", new { scope = "all", message = "First" });
        await git.PostAsync(await git.IdOfAsync(second), "commit", new { scope = "all", message = "Second" });

        var between = await git.PostAsync(await git.IdOfAsync(first), "compare", new { scope = "local", branch = second });
        Assert.Equal(Shared, between.GetProperty("preview").GetProperty("conflictingFiles").EnumerateArray().Select(f => f.GetString()));

        var main = await git.IdOfAsync("main");
        var plan = await git.PostAsync(main, "compare", new { scope = "local", branch = first });
        var token = plan.GetProperty("token").GetString();
        await git.PostAsync(main, "merge-policy", new { scope = "block" });
        var blocked = await git.PostAsync(main, "merge-current", new { branch = first, token }, HttpStatusCode.Conflict);
        Assert.Equal("merge_disabled", blocked.GetProperty("code").GetString());
        await git.PostAsync(main, "merge-policy", new { scope = "allow" });
        await git.PostAsync(main, "merge-current", new { branch = first, token });
        Assert.Equal("first\n", await File.ReadAllTextAsync(Path.Combine(env.Repo.Path, "shared.txt")));
        Assert.NotEqual(await env.Repo.GitAsync("rev-parse", "main"), await env.Repo.GitAsync("rev-parse", "origin/main"));

        var after = await git.PostAsync(await git.IdOfAsync("main"), "compare", new { scope = "local", branch = second });
        Assert.True(after.GetProperty("preview").GetProperty("hasConflicts").GetBoolean());

        // The user resolves that conflict here: abort leaves the branch as it was, continue finishes the merge.
        var file = Path.Combine(env.Repo.Path, "shared.txt");
        var request = new { branch = second, previewToken = after.GetProperty("preview").GetProperty("previewToken").GetString() };
        await git.PostAsync(await git.IdOfAsync("main"), "merge-policy", new { scope = "block" });
        blocked = await git.PostAsync(await git.IdOfAsync("main"), "resolve-local", request, HttpStatusCode.Conflict);
        Assert.Equal("merge_disabled", blocked.GetProperty("code").GetString());
        await git.PostAsync(await git.IdOfAsync("main"), "merge-policy", new { scope = "allow" });
        var pending = (await git.PostAsync(await git.IdOfAsync("main"), "resolve-local", request)).GetProperty("pendingMergeHead").GetString();
        await git.PostAsync(await git.IdOfAsync("main"), "abort-resolution", new { expected = pending });
        Assert.Equal("first\n", await File.ReadAllTextAsync(file));

        await git.PostAsync(await git.IdOfAsync("main"), "resolve-local", request);
        await git.PostAsync(await git.IdOfAsync("main"), "continue-resolution", new { expected = pending }, HttpStatusCode.Conflict);
        await File.WriteAllTextAsync(file, "first and second\n");
        await git.PostAsync(await git.IdOfAsync("main"), "stage", new { paths = Shared });
        await git.PostAsync(await git.IdOfAsync("main"), "continue-resolution", new { expected = pending });
        Assert.Equal(pending, (await env.Repo.GitAsync("rev-parse", "HEAD^2")).Trim());
    }

    [Fact]
    public async Task Update_from_base_brings_the_remote_commits_that_the_local_base_does_not_have()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        WorkflowTests.Script(env.Claude, Script(Implement("Current step: Implement.", "ticket.txt", "ticket\n")));
        var git = new Checkouts(env);
        var workflow = await ImplementedAsync(env);
        var branch = workflow.GetProperty("branch").GetString()!;
        await git.PostAsync(await git.IdOfAsync(branch), "commit", new { scope = "all", message = "Ticket work" });
        var local = await env.Repo.GitAsync("rev-parse", "main");
        await env.Repo.PushFromOtherCloneAsync("remote.txt", "remote\n");

        await git.PostAsync(await git.IdOfAsync(branch), "update-from-base", new { });

        Assert.True(File.Exists(Path.Combine(workflow.GetProperty("workspacePath").GetString()!, "remote.txt")));
        Assert.Equal(local, await env.Repo.GitAsync("rev-parse", "main"));
    }

    [Fact]
    public async Task Pull_request_uses_the_published_branches_and_github_cli()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        using var cli = FakeAgent.Create(ProviderKind.ClaudeCode);
        var path = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", cli.AsGitHubCli() + Path.PathSeparator + path);
        try
        {
            // A GitHub address whose SSH command reaches the local repository.
            var ssh = Path.Combine(env.Repo.Root, "ssh.sh").Replace('\\', '/');
            var origin = env.Repo.RemotePath.Replace('\\', '/');
            await File.WriteAllTextAsync(ssh, $"#!/bin/sh\ncase \"$2\" in *receive*) exec git-receive-pack '{origin}';; *) exec git-upload-pack '{origin}';; esac\n");
            await env.Repo.GitAsync("config", "core.sshCommand", $"sh '{ssh}'");
            await env.Repo.GitAsync("config", "ssh.variant", "simple");
            await env.Repo.GitAsync("remote", "set-url", "origin", "git@github.com:team/app.git");
            await env.Repo.GitAsync("switch", "-q", "-c", "topic/a&b");
            await env.Repo.GitAsync("commit", "-q", "--allow-empty", "-m", "Topic");
            var git = new Checkouts(env);
            await git.PostAsync(await git.IdOfAsync("topic/a&b"), "pr-preview", new { }, HttpStatusCode.Conflict);
            await env.Repo.GitAsync("push", "-q", "-u", "origin", "topic/a&b");
            await env.Repo.GitAsync("fetch", "-q");

            var id = await git.IdOfAsync("topic/a&b");
            var preview = await git.PostAsync(id, "pr-preview", new { });
            Assert.Equal(("team/app", "topic/a&b", "main"), (preview.GetProperty("repository").GetString(), preview.GetProperty("head").GetString(),
                preview.GetProperty("target").GetString()));
            var token = preview.GetProperty("token").GetString();
            await git.PostAsync(id, "create-pr", new { token = "old", message = "Title" }, HttpStatusCode.Conflict);
            Assert.Empty(cli.Log());
            var created = await git.PostAsync(id, "create-pr", new { token, message = "Title & more", content = "@file \"quoted\"\nline" });

            Assert.Equal("https://github.com/team/app/pull/7", created.GetProperty("url").GetString());
            var args = Assert.Single(cli.Log())["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToList();
            Assert.Equal(["head=topic/a&b", "base=main", "title=Title & more", "body=@file \"quoted\"\nline"], args.Where((_, i) => i > 0 && args[i - 1] == "-f"));

            // Someone pushed to the base in between: the reviewed branches are out of date.
            await env.Repo.PushFromOtherCloneAsync("late.txt", "late\n");
            var stale = await git.PostAsync(id, "create-pr", new { token, message = "Again" }, HttpStatusCode.Conflict);
            Assert.Equal("preview_stale", stale.GetProperty("code").GetString());
            Assert.Single(cli.Log());
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", path);
        }
    }
}
