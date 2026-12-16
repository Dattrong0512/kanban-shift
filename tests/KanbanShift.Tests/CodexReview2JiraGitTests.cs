using System.Text;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Git;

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
}
