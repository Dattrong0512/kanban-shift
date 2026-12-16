using System.Text;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Git;
using KanbanShift.Modules.Git.Contracts;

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
}
