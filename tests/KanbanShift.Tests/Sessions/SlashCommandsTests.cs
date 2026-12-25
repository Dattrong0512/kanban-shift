using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using KanbanShift.Modules.Providers.Agents;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.SlashCommands;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

/// <summary>Unit and API tests for provider slash command discovery, security guardrails and live overrides.</summary>
public sealed class SlashCommandsTests
{
    [Fact]
    public void Built_in_catalogs_map_real_app_actions_and_keep_review_in_terminal()
    {
        var claude = SlashCommandService.BuiltInsFor(ProviderKind.ClaudeCode);
        var codex = SlashCommandService.BuiltInsFor(ProviderKind.Codex);
        var gemini = SlashCommandService.BuiltInsFor(ProviderKind.GeminiCli);

        Assert.Contains(claude, c => c.Name == "model" && c.Action == "app" && c.AppAction == "model");
        Assert.Contains(claude, c => c.Name == "effort" && c.Action == "app" && c.AppAction == "model");
        Assert.Contains(claude, c => c.Name == "permissions" && c.Action == "app" && c.AppAction == "permissions");
        Assert.Contains(claude, c => c.Name == "compact" && c.Action == "app" && c.AppAction == "compact");
        Assert.Contains(claude, c => c.Name == "clear" && c.Action == "app" && c.AppAction == "clear");
        Assert.Contains(claude, c => c.Name == "context" && c.Action == "app" && c.AppAction == "stats");
        Assert.Contains(claude, c => c.Name == "cost" && c.Action == "app" && c.AppAction == "stats");
        Assert.Contains(claude, c => c.Name == "diff" && c.Action == "app" && c.AppAction == "diff");
        Assert.Contains(claude, c => c.Name == "plan" && c.Action == "app" && c.AppAction == "plan");
        Assert.Contains(claude, c => c.Name == "review" && c.Action == "terminal");

        Assert.Contains(codex, c => c.Name == "approvals" && c.Action == "app" && c.AppAction == "permissions");
        Assert.Contains(codex, c => c.Name == "new" && c.Action == "app" && c.AppAction == "clear");
        Assert.Contains(codex, c => c.Name == "status" && c.Action == "app" && c.AppAction == "stats");
        Assert.Contains(codex, c => c.Name == "review" && c.Action == "terminal");

        Assert.Contains(gemini, c => c.Name == "model" && c.Action == "app" && c.AppAction == "model");
        Assert.Contains(gemini, c => c.Name == "permissions" && c.Action == "app" && c.AppAction == "permissions");
        Assert.Contains(gemini, c => c.Name == "review" && c.Action == "terminal");
    }

    [Fact]
    public void Scanner_reads_front_matter_only_for_claude_codex_and_gemini_custom_files()
    {
        using var workspace = new TempDir();
        using var home = new TempDir();

        // Claude project + user commands & skills.
        WriteFile(Path.Combine(workspace.Path, ".claude", "commands", "git", "commit-msg.md"), """
            ---
            description: Draft a commit message
            argument-hint: "[scope]"
            ---
            BODY_SHOULD_NEVER_BE_RETURNED
            """);
        WriteFile(Path.Combine(workspace.Path, ".claude", "skills", "deploy", "SKILL.md"), """
            ---
            name: deploy-app
            description: Deploy the release build
            ---
            SECRET_BODY_LINE
            """);
        WriteFile(Path.Combine(home.Path, ".claude", "commands", "standup.md"), """
            ---
            description: Summarize yesterday's work
            ---
            Body text
            """);

        // Codex user prompts + project/user skills.
        WriteFile(Path.Combine(home.Path, ".codex", "prompts", "triage.md"), """
            ---
            description: Triage open issues
            argumentHint: "<team>"
            ---
            Prompt body
            """);
        WriteFile(Path.Combine(workspace.Path, ".agents", "skills", "lint-fix", "SKILL.md"), """
            ---
            description: Fix lint warnings
            ---
            Skill body
            """);
        WriteFile(Path.Combine(workspace.Path, ".codex", "skills", "refactor", "SKILL.md"), """
            ---
            description: Refactor helper module
            ---
            Skill body
            """);

        // Gemini/agy TOML commands + workflows + skills.
        WriteFile(Path.Combine(workspace.Path, ".gemini", "commands", "qa", "smoke.toml"), """
            description = "Run smoke checklist"
            argument_hint = "[url]"
            prompt = "SUPER_SECRET_PROMPT_BODY"
            """);
        WriteFile(Path.Combine(workspace.Path, ".agents", "workflows", "release.md"), """
            ---
            description: Release workflow checklist
            ---
            Workflow steps
            """);

        var claude = SlashCommandFileScanner.Scan(ProviderKind.ClaudeCode, workspace.Path, home.Path);
        var commitCmd = Assert.Single(claude, c => c.Name == "git:commit-msg");
        Assert.Equal("Draft a commit message", commitCmd.Description);
        Assert.Equal("[scope]", commitCmd.ArgumentHint);
        Assert.Equal("project", commitCmd.Source);
        Assert.Equal("send", commitCmd.Action);

        var deploySkill = Assert.Single(claude, c => c.Name == "deploy-app");
        Assert.Equal("Deploy the release build", deploySkill.Description);
        Assert.Equal("skill", deploySkill.Source);
        Assert.Equal("send", deploySkill.Action);

        var standupCmd = Assert.Single(claude, c => c.Name == "standup");
        Assert.Equal("user", standupCmd.Source);
        Assert.Equal("send", standupCmd.Action);

        var codex = SlashCommandFileScanner.Scan(ProviderKind.Codex, workspace.Path, home.Path);
        var triagePrompt = Assert.Single(codex, c => c.Name == "prompts:triage");
        Assert.Equal("Triage open issues", triagePrompt.Description);
        Assert.Equal("<team>", triagePrompt.ArgumentHint);
        Assert.Equal("user", triagePrompt.Source);
        Assert.Equal("terminal", triagePrompt.Action);
        Assert.Contains(codex, c => c.Name == "lint-fix" && c.Source == "skill" && c.Action == "terminal");
        Assert.Contains(codex, c => c.Name == "refactor" && c.Source == "skill" && c.Action == "terminal");

        var gemini = SlashCommandFileScanner.Scan(ProviderKind.GeminiCli, workspace.Path, home.Path);
        var smoke = Assert.Single(gemini, c => c.Name == "qa:smoke");
        Assert.Equal("Run smoke checklist", smoke.Description);
        Assert.Equal("[url]", smoke.ArgumentHint);
        Assert.Equal("project", smoke.Source);
        Assert.Equal("terminal", smoke.Action);
        Assert.DoesNotContain("SUPER_SECRET_PROMPT_BODY", smoke.Description);
        Assert.Contains(gemini, c => c.Name == "release" && c.Source == "project" && c.Action == "terminal");
        Assert.Contains(gemini, c => c.Name == "lint-fix" && c.Source == "skill" && c.Action == "terminal");
    }

    [Fact]
    public void Scanner_enforces_size_count_credential_and_symlink_boundary_limits()
    {
        using var workspace = new TempDir();
        using var outside = new TempDir();

        var commandsDir = Path.Combine(workspace.Path, ".claude", "commands");
        Directory.CreateDirectory(commandsDir);

        // Oversized file should be skipped.
        WriteFile(Path.Combine(commandsDir, "huge.md"), "---\ndescription: Huge\n---\n" + new string('a', (int)SlashCommandFileScanner.MaxFileBytes + 100));

        // Credential-named files should be skipped.
        WriteFile(Path.Combine(commandsDir, "credentials.md"), "---\ndescription: Leak\n---\n");
        WriteFile(Path.Combine(commandsDir, ".env.md"), "---\ndescription: Leak\n---\n");
        WriteFile(Path.Combine(commandsDir, "secret-token.md"), "---\ndescription: Leak\n---\n");

        // Directory link escaping the workspace root should be skipped.
        WriteFile(Path.Combine(outside.Path, "escaped.md"), "---\ndescription: Escaped\n---\n");
        var escapeLink = Path.Combine(commandsDir, "outside-link");
        TryCreateDirectoryLink(escapeLink, outside.Path);

        // Valid files beyond the scan limit should be capped.
        for (var i = 0; i < SlashCommandFileScanner.MaxFilesPerScan + 15; i++)
        {
            WriteFile(Path.Combine(commandsDir, $"cmd-{i:D3}.md"), $"---\ndescription: Command {i}\n---\n");
        }

        var scanned = SlashCommandFileScanner.Scan(ProviderKind.ClaudeCode, workspace.Path, null);
        Assert.True(scanned.Count <= SlashCommandFileScanner.MaxFilesPerScan);
        Assert.DoesNotContain(scanned, c => c.Name == "huge");
        Assert.DoesNotContain(scanned, c => c.Name == "credentials");
        Assert.DoesNotContain(scanned, c => c.Name == ".env");
        Assert.DoesNotContain(scanned, c => c.Name == "secret-token");
        Assert.DoesNotContain(scanned, c => c.Name.Contains("escaped", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Live_observed_commands_override_static_send_and_terminal_lists()
    {
        var claudeParsed = ClaudeCodeAgent.ParseSlashCommands(JsonNode.Parse("""["/init", "model", "custom-live"]""") as JsonArray);
        Assert.NotNull(claudeParsed);
        Assert.Equal(["init", "model", "custom-live"], claudeParsed.Select(c => c.Name));

        var claudeMerged = SlashCommandService.Merge(ClaudeBuiltInCommands.All, [], claudeParsed);
        Assert.Contains(claudeMerged, c => c.Name == "init" && c.Action == "send");
        Assert.Contains(claudeMerged, c => c.Name == "model" && c.Action == "app" && c.AppAction == "model");
        Assert.Contains(claudeMerged, c => c.Name == "custom-live" && c.Action == "send");
        // Static send command not reported by live CLI is downgraded to terminal.
        Assert.Contains(claudeMerged, c => c.Name == "pr-comments" && c.Action == "terminal");

        var acpParsed = GeminiCliAgent.ParseAvailableCommands(JsonNode.Parse("""
            [
              { "name": "help", "description": "Live ACP help", "input": { "hint": "[topic]" } },
              { "name": "plan", "description": "Switch to plan" }
            ]
            """) as JsonArray);
        var geminiMerged = SlashCommandService.Merge(GeminiBuiltInCommands.All, [], acpParsed);
        var help = Assert.Single(geminiMerged, c => c.Name == "help");
        Assert.Equal("send", help.Action);
        Assert.Equal("Live ACP help", help.Description);
        Assert.Equal("[topic]", help.ArgumentHint);
        Assert.Contains(geminiMerged, c => c.Name == "plan" && c.Action == "app" && c.AppAction == "plan");
    }

    [Fact]
    public async Task Slash_commands_endpoint_returns_provider_commands_custom_files_and_live_overrides()
    {
        using var home = new TempDir();
        WriteFile(Path.Combine(home.Path, ".claude", "commands", "user-note.md"), """
            ---
            description: User note command
            argument-hint: "<topic>"
            ---
            body
            """);

        await using var env = await SessionsTests.SetupAsync(
            tickets: 1,
            configure: services => services.AddSingleton(new SlashCommandOptions
            {
                UserHomeDirectory = home.Path,
            }));

        WriteFile(Path.Combine(env.Repo.Path, ".claude", "commands", "proj-check.md"), """
            ---
            description: Run project check
            ---
            body
            """);

        // Invalid provider -> 400.
        await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/slash-commands?provider=unknown", null, HttpStatusCode.BadRequest);

        // Missing project -> 404.
        await env.Ctx.JsonAsync(HttpMethod.Get, "/api/projects/no-such-project/slash-commands?provider=claudeCode", null, HttpStatusCode.NotFound);

        // Claude Code includes app actions, project/user commands and terminal commands.
        var claudeJson = await env.Ctx.JsonAsync(
            HttpMethod.Get,
            $"/api/projects/{env.ProjectId}/slash-commands?provider=claudeCode&ticketId={env.Tickets[0]}");
        var claudeList = claudeJson.EnumerateArray().ToList();
        Assert.Contains(claudeList, item =>
            item.GetProperty("name").GetString() == "model"
            && item.GetProperty("action").GetString() == "app"
            && item.GetProperty("appAction").GetString() == "model");
        Assert.Contains(claudeList, item =>
            item.GetProperty("name").GetString() == "proj-check"
            && item.GetProperty("source").GetString() == "project"
            && item.GetProperty("action").GetString() == "send");
        Assert.Contains(claudeList, item =>
            item.GetProperty("name").GetString() == "user-note"
            && item.GetProperty("source").GetString() == "user"
            && item.GetProperty("argumentHint").GetString() == "<topic>");

        // Codex returns Codex-specific commands (like /approvals) and does not leak Claude user commands.
        var codexJson = await env.Ctx.JsonAsync(
            HttpMethod.Get,
            $"/api/projects/{env.ProjectId}/slash-commands?provider=codex");
        var codexList = codexJson.EnumerateArray().ToList();
        Assert.Contains(codexList, item =>
            item.GetProperty("name").GetString() == "approvals"
            && item.GetProperty("action").GetString() == "app"
            && item.GetProperty("appAction").GetString() == "permissions");
        Assert.DoesNotContain(codexList, item => item.GetProperty("name").GetString() == "user-note");

        // Recording observed commands for Gemini updates the endpoint response.
        var observed = env.Ctx.F.App.Services.GetRequiredService<ObservedSlashCommands>();
        observed.Record(ProviderKind.GeminiCli, env.ProjectId, [new AgentSlashCommand("live-agy", "Reported by ACP", "[arg]")]);
        var geminiJson = await env.Ctx.JsonAsync(
            HttpMethod.Get,
            $"/api/projects/{env.ProjectId}/slash-commands?provider=geminiCli");
        var geminiList = geminiJson.EnumerateArray().ToList();
        Assert.Contains(geminiList, item =>
            item.GetProperty("name").GetString() == "live-agy"
            && item.GetProperty("action").GetString() == "send"
            && item.GetProperty("description").GetString() == "Reported by ACP"
            && item.GetProperty("argumentHint").GetString() == "[arg]");
    }

    private static void WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static void TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var process = Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                });
                process?.WaitForExit(3000);
            }
            else
            {
                Directory.CreateSymbolicLink(linkPath, targetPath);
            }
        }
        catch
        {
            // Ignore if the test environment blocks link creation.
        }
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ks-slash-" + Guid.NewGuid().ToString("N"));

        public TempDir()
        {
            Directory.CreateDirectory(Path);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }
}
