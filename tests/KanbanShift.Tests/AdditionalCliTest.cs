using System.Diagnostics;
using System.Text.Json.Nodes;
using KanbanShift.Modules.Providers;
using KanbanShift.Modules.Providers.Agents;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Providers.Gemini;
using KanbanShift.Modules.Sessions;

namespace KanbanShift.Tests;

/// <summary>M11 unit tests: stream parsers, capability mapping, AdditionalCli.Evaluate, config isolation and policy rules.</summary>
public sealed class AdditionalCliTest
{
    [Fact]
    public async Task Gemini_retries_only_timeout_results_and_stops_after_two_retries()
    {
        var attempts = 0;
        var timedOut = new KanbanShift.Infrastructure.Processes.CommandOutput(null, "", "", true);
        var result = await AdditionalCli.RetryTimedOutAsync(() =>
        {
            attempts++;
            return Task.FromResult(timedOut);
        });
        Assert.True(result.TimedOut);
        Assert.Equal(3, attempts);
        attempts = 0;
        await AdditionalCli.RetryTimedOutAsync(() =>
        {
            attempts++;
            return Task.FromResult(timedOut with { TimedOut = false, ExitCode = 1 });
        });
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task Probe_cleanup_only_deletes_old_probe_trees_without_following_junctions()
    {
        using var temp = new TempDir();
        var old = Directory.CreateDirectory(Path.Combine(temp.Path, "ks-probe-01234567.abc"));
        var fresh = Directory.CreateDirectory(Path.Combine(temp.Path, "ks-probe-12345678.def"));
        var unrelated = Directory.CreateDirectory(Path.Combine(temp.Path, "ks-probe-owner"));
        File.WriteAllText(Path.Combine(old.CreateSubdirectory("nested").FullName, "probe.txt"), "output");
        var outside = Directory.CreateDirectory(Path.Combine(temp.Path, "outside"));
        var retained = Path.Combine(outside.FullName, "retained.txt");
        await File.WriteAllTextAsync(retained, "outside the probe");
        var linkPath = Path.Combine(old.FullName, "junction");
        using (var junction = Process.Start(new ProcessStartInfo("cmd.exe")
        {
            Arguments = $"/d /s /c \"mklink /J \"{linkPath}\" \"{outside.FullName}\"\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        })!)
        {
            await junction.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, junction.ExitCode);
        }

        old.LastWriteTimeUtc = unrelated.LastWriteTimeUtc = DateTime.UtcNow.AddDays(-2);
        AdditionalCli.CleanupOldProbes(new DirectoryInfo(temp.Path), DateTime.UtcNow.AddDays(-1));
        Assert.False(Directory.Exists(old.FullName));
        Assert.True(Directory.Exists(fresh.FullName));
        Assert.True(Directory.Exists(unrelated.FullName));
        Assert.Equal("outside the probe", await File.ReadAllTextAsync(retained));
    }

    private static AgentSessionSpec Spec(AgentMode mode = AgentMode.Ask, string? token = "tok-secret-123") =>
        new(
            "sess-1",
            @"C:\ks\wt\p1\PROJ-1",
            mode,
            new ResolvedProfile(ProviderKind.GeminiCli, @"C:\bin\tool.exe", "sub", ProfileAuthMode.Subscription, null, null, null),
            "gemini-2.5-pro",
            "Ticket brief",
            null,
            token is null ? null : new Uri("http://127.0.0.1:7420/mcp/agent"),
            token,
            null);

    [Fact]
    public void Gemini_stream_parser_maps_init_deltas_tools_usage_and_errors()
    {
        var parser = new GeminiCliAgent.StreamParser();
        var init = parser.Feed(JsonNode.Parse("""{"type":"init","session_id":"gem_abc","model":"gemini-2.5-pro"}""")!.AsObject());
        Assert.Equal(("gem_abc", "gemini-2.5-pro"), (Assert.Single(init).CliSessionId, Assert.Single(init).Model));

        var d1 = parser.Feed(JsonNode.Parse("""{"type":"message","role":"assistant","content":"Hel","delta":true}""")!.AsObject());
        var d2 = parser.Feed(JsonNode.Parse("""{"type":"message","role":"assistant","content":"lo","delta":true}""")!.AsObject());
        Assert.Equal(AgentEventKind.MessageDelta, Assert.Single(d1).Kind);
        Assert.Equal("Hel", Assert.Single(d1).Text);
        Assert.Equal("lo", Assert.Single(d2).Text);

        var toolStart = parser.Feed(JsonNode.Parse("""{"type":"tool_use","tool_id":"t1","tool_name":"read_file","parameters":{"file_path":"README.md"}}""")!.AsObject());
        Assert.Equal(2, toolStart.Count);
        Assert.Equal(AgentEventKind.MessageCompleted, toolStart[0].Kind);
        Assert.Equal("Hello", toolStart[0].Text);
        Assert.Equal(AgentEventKind.ToolStarted, toolStart[1].Kind);
        Assert.Equal("read_file", toolStart[1].ToolName);

        var toolDone = parser.Feed(JsonNode.Parse("""{"type":"tool_result","tool_id":"t1","status":"success","output":"# readme"}""")!.AsObject());
        Assert.Equal(AgentEventKind.ToolCompleted, Assert.Single(toolDone).Kind);
        Assert.False(Assert.Single(toolDone).IsError);

        var finalMsg = parser.Feed(JsonNode.Parse("""{"type":"message","role":"assistant","content":"Done."}""")!.AsObject());
        Assert.Equal(AgentEventKind.MessageCompleted, Assert.Single(finalMsg).Kind);
        Assert.Equal("Done.", Assert.Single(finalMsg).Text);

        var result = parser.Feed(JsonNode.Parse("""{"type":"result","status":"success","stats":{"total_tokens":42}}""")!.AsObject());
        Assert.Equal(2, result.Count);
        Assert.Equal(AgentEventKind.Usage, result[0].Kind);
        Assert.Equal(AgentEventKind.TurnCompleted, result[1].Kind);
        Assert.Equal("completed", result[1].Status);
        Assert.False(result[1].IsError);
    }

    [Theory]
    [InlineData("RESOURCE_EXHAUSTED", "429 RESOURCE_EXHAUSTED: Quota exceeded", "rate_limited")]
    [InlineData("UNAUTHENTICATED", "OAuth credentials expired", "auth_expired")]
    [InlineData("Error", "Something unexpected happened", "agent_error")]
    public void Gemini_stream_parser_classifies_result_errors(string type, string message, string expectedCode)
    {
        var parser = new GeminiCliAgent.StreamParser();
        var events = parser.Feed(new JsonObject
        {
            ["type"] = "result",
            ["status"] = "error",
            ["error"] = new JsonObject
            {
                ["type"] = type,
                ["message"] = message,
            },
        });
        var completed = Assert.Single(events);
        Assert.Equal(AgentEventKind.TurnCompleted, completed.Kind);
        Assert.Equal("failed", completed.Status);
        Assert.True(completed.IsError);
        Assert.Equal(expectedCode, completed.Code);
    }

    [Fact]
    public void Gemini_stream_parser_handles_abrupt_exit_and_interrupt()
    {
        var interrupted = new GeminiCliAgent.StreamParser();
        interrupted.Feed(JsonNode.Parse("""{"type":"message","role":"assistant","content":"Partial","delta":true}""")!.AsObject());
        var done = interrupted.Complete(disposed: false, interrupted: true, exitCode: 1, stderr: string.Empty);
        Assert.Equal(2, done.Count);
        Assert.Equal(AgentEventKind.MessageCompleted, done[0].Kind);
        Assert.Equal("interrupted", done[1].Status);

        var abruptAuth = new GeminiCliAgent.StreamParser();
        var failed = abruptAuth.Complete(disposed: false, interrupted: false, exitCode: 41, stderr: "UNAUTHENTICATED: invalid credentials");
        Assert.Equal("failed", Assert.Single(failed).Status);
        Assert.Equal("auth_expired", Assert.Single(failed).Code);
    }

    [Fact]
    public void M11_stop_details_direct_terminal_reauth_and_omit_in_app_signin_or_api_key_profiles()
    {
        var auth = SessionManager.StopDetailFor(ProviderKind.GeminiCli, "auth_expired");
        Assert.Contains("gemini", auth, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("terminal", auth, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("isolated provider home", auth, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("GEMINI_CLI_HOME", auth, StringComparison.Ordinal);
        Assert.DoesNotContain("Settings", auth, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("API key", auth, StringComparison.OrdinalIgnoreCase);

        var rateLimited = SessionManager.StopDetailFor(ProviderKind.GeminiCli, "rate_limited");
        Assert.Contains("does not retry", rateLimited, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Settings", rateLimited, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("API key", rateLimited, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("profile", rateLimited, StringComparison.OrdinalIgnoreCase);

        var policy = SessionManager.StopDetailFor(ProviderKind.GeminiCli, "provider_policy");
        Assert.DoesNotContain("Settings", policy, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("API key", policy, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("profile", policy, StringComparison.OrdinalIgnoreCase);

        var primaryAuth = SessionManager.StopDetailFor(ProviderKind.ClaudeCode, "auth_expired");
        Assert.Contains("Settings → Providers", primaryAuth, StringComparison.Ordinal);
    }

    [Fact]
    public void Gemini_config_isolates_mcp_builds_acp_args_and_enforces_layer1_policy()
    {
        var geminiSpec = Spec();
        var geminiSettings = GeminiCliAgent.BuildSystemSettings(geminiSpec);
        var geminiServers = geminiSettings["mcpServers"]!.AsObject();
        Assert.Equal(["kanbanshift"], geminiServers.Select(p => p.Key));
        Assert.Equal(["kanbanshift"], geminiSettings["mcp"]!["allowed"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Contains("write_file", geminiSettings["tools"]!["exclude"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.True(geminiSettings["security"]!["blockGitExtensions"]!.GetValue<bool>());
        Assert.False(geminiSettings["security"]!["enablePermanentToolApproval"]!.GetValue<bool>());
        Assert.True(geminiSettings["security"]!["disableAlwaysAllow"]!.GetValue<bool>());
        Assert.Empty(geminiSettings["security"]!["allowedExtensions"]!.AsArray());

        var writeSettings = GeminiCliAgent.BuildSystemSettings(Spec(AgentMode.Write));
        Assert.Null(writeSettings["tools"]);
        Assert.True(writeSettings["security"]!["blockGitExtensions"]!.GetValue<bool>());

        // Legacy headless arguments still enforce read-only plan mode and block write mode.
        var legacyArgs = GeminiCliAgent.BuildArguments(geminiSpec, "Explain", "gem_1", canResume: true, strictMcp: true);
        Assert.Contains("--approval-mode", legacyArgs);
        Assert.Contains("plan", legacyArgs);
        Assert.Contains("--resume", legacyArgs);
        Assert.Contains("--allowed-mcp-server-names", legacyArgs);
        Assert.DoesNotContain(legacyArgs, a => a.Contains("tok-secret-123", StringComparison.Ordinal));
        Assert.Throws<AgentStartException>(() => GeminiCliAgent.BuildArguments(Spec(AgentMode.Write), "Edit", null, true, true));

        // ACP arguments enforce mode mapping, --policy/--admin-policy, exclusive MCP, and never leak tokens in argv.
        var askAcpArgs = GeminiCliAgent.BuildAcpArguments(
            geminiSpec with { ApprovalMode = ApprovalMode.FullAccess },
            @"C:\ks\policy.toml",
            strictMcp: true,
            supportsAdminPolicy: true);
        Assert.Contains("--acp", askAcpArgs);
        Assert.Equal("plan", askAcpArgs[askAcpArgs.IndexOf("--approval-mode") + 1]);
        Assert.Contains("--policy", askAcpArgs);
        Assert.Contains("--admin-policy", askAcpArgs);
        Assert.Contains("--allowed-mcp-server-names", askAcpArgs);
        Assert.DoesNotContain(askAcpArgs, a => a.Contains("tok-secret-123", StringComparison.Ordinal));

        var policyToml = GeminiPolicy.BuildToml(AgentMode.Write);
        Assert.Contains("\"git push\"", policyToml, StringComparison.Ordinal);
        Assert.Contains("\"git commit\"", policyToml, StringComparison.Ordinal);
        Assert.Contains("\"git merge\"", policyToml, StringComparison.Ordinal);
        Assert.Contains("\"git rebase\"", policyToml, StringComparison.Ordinal);
        Assert.Contains("\"git cherry-pick\"", policyToml, StringComparison.Ordinal);
        Assert.Contains("\"git reset --hard\"", policyToml, StringComparison.Ordinal);
        Assert.Contains("priority = 999", policyToml, StringComparison.Ordinal);

        var readOnlyPolicy = GeminiPolicy.BuildToml(AgentMode.Ask);
        Assert.Contains("This KanbanShift session is read-only.", readOnlyPolicy, StringComparison.Ordinal);

        // D11 structured JSON extraction accepts raw JSON and fenced JSON blocks, and rejects free-text prose.
        Assert.Equal("approved", GeminiCliAgent.TryExtractStructuredOutput("""{"verdict":"approved"}""")?["verdict"]?.GetValue<string>());
        Assert.Equal("approved", GeminiCliAgent.TryExtractStructuredOutput("Here is the result:\n```json\n{\"verdict\":\"approved\"}\n```")?["verdict"]?.GetValue<string>());
        Assert.Null(GeminiCliAgent.TryExtractStructuredOutput("Looks good to me, approved!"));
    }

    [Fact]
    public void Permission_policy_covers_gemini_tool_names()
    {
        var context = new PolicyContext(@"C:\ks\wt\p1\PROJ-1", [], []);

        Assert.Equal(PolicyVerdict.Deny, PermissionPolicy.Evaluate("run_shell_command", new JsonObject { ["command"] = "git push origin main" }, context).Verdict);
        Assert.Equal(PolicyVerdict.Deny, PermissionPolicy.Evaluate("bash", new JsonObject { ["command"] = "git reset --hard HEAD~1" }, context).Verdict);
        Assert.Equal(PolicyVerdict.Deny, PermissionPolicy.Evaluate("write_file", new JsonObject { ["file_path"] = @"C:\other\a.txt" }, context).Verdict);
        Assert.Equal(PolicyVerdict.Deny, PermissionPolicy.Evaluate("edit", new JsonObject { ["filePath"] = @"C:\ks\wt\p1\PROJ-1\.git\HEAD" }, context).Verdict);
        Assert.Equal(PolicyVerdict.Deny, PermissionPolicy.Evaluate("read_file", new JsonObject { ["file_path"] = @"C:\Users\dev\.gemini\oauth_creds.json" }, context).Verdict);

        Assert.True(PermissionPolicy.IsReadOnlyTool("read_file"));
        Assert.True(PermissionPolicy.IsReadOnlyTool("mcp_kanbanshift_get_ticket_context"));
        Assert.True(PermissionPolicy.IsReadOnlyTool("kanbanshift_get_ticket_context"));
        Assert.False(PermissionPolicy.IsReadOnlyTool("run_shell_command"));
        Assert.False(PermissionPolicy.IsReadOnlyTool("write_file"));
        Assert.False(PermissionPolicy.IsReadOnlyTool("bash"));
        Assert.False(PermissionPolicy.IsReadOnlyTool("edit"));
    }

    [Fact]
    public void Additional_cli_evaluate_reports_version_and_capability_matrix_accurately()
    {
        var acpHelp = "--acp --approval-mode <default|auto_edit|yolo|plan> --policy --admin-policy --resume --allowed-mcp-server-names";
        var geminiAcp = AdditionalCli.Evaluate("gemini", "0.74.0", acpHelp, true, @"C:\bin\gemini.cmd");
        Assert.True(geminiAcp.ReadyForAsk);
        Assert.True(geminiAcp.VersionVerified);
        Assert.True(geminiAcp.Capabilities.Streaming);
        Assert.True(geminiAcp.Capabilities.Resume);
        Assert.True(geminiAcp.Capabilities.ReadOnly);
        Assert.True(geminiAcp.Capabilities.StrictMcp);
        Assert.True(geminiAcp.Capabilities.ApprovalRequests);
        Assert.False(geminiAcp.Capabilities.NativeStructuredOutput);
        Assert.Equal(["ask", "write"], geminiAcp.AllowedModes);
        Assert.Null(geminiAcp.WriteBlockedReason);
        Assert.Equal([ApprovalMode.Ask, ApprovalMode.AutoEdits, ApprovalMode.FullAccess], geminiAcp.SupportedApprovalModes);
        Assert.True(geminiAcp.SupportsAdminPolicy);
        Assert.Equal("none", geminiAcp.Capabilities.LiveSteering);

        // Legacy Gemini CLI without --acp or --policy stays restricted to Read only Ask mode.
        var legacyGemini = AdditionalCli.Evaluate("gemini", "0.73.0",
            "--prompt --output-format stream-json --approval-mode plan --allowed-mcp-server-names", true, @"C:\bin\gemini.exe");
        Assert.True(legacyGemini.ReadyForAsk);
        Assert.False(legacyGemini.VersionVerified);
        Assert.False(legacyGemini.Capabilities.Resume);
        Assert.False(legacyGemini.Capabilities.ApprovalRequests);
        Assert.Equal(["ask"], legacyGemini.AllowedModes);
        Assert.Equal([ApprovalMode.ReadOnly], legacyGemini.SupportedApprovalModes);

        var paths = new KanbanShift.Infrastructure.AppPaths(@"C:\ks-home");
        Assert.Equal(@"C:\ks-home\providers\gemini", AdditionalCli.ProviderHome(ProviderKind.GeminiCli, paths));
    }

    [Fact]
    public void Gemini_models_parser_extracts_metadata_and_handles_missing_subcommand_without_hardcoding()
    {
        var (models, reason) = AdditionalCli.ParseGeminiModelsJson("""
            [
              {
                "id": "models/gemini-2.5-pro",
                "displayName": "Gemini 2.5 Pro",
                "description": "Complex reasoning and coding",
                "isDefault": true
              },
              {
                "id": "gemini-2.5-flash",
                "displayName": "Gemini 2.5 Flash",
                "description": "Fast responses"
              }
            ]
            """);
        Assert.Null(reason);
        Assert.Equal(2, models.Count);
        Assert.Equal("gemini-2.5-pro", models[0].Id);
        Assert.Equal("Gemini 2.5 Pro", models[0].DisplayName);
        Assert.Equal("Complex reasoning and coding", models[0].Description);
        Assert.True(models[0].IsDefault);
        Assert.Empty(models[0].Efforts ?? []);

        Assert.Equal("gemini-2.5-flash", models[1].Id);
        Assert.False(models[1].IsDefault);

        var (wrappedModels, wrappedReason) = AdditionalCli.ParseGeminiModelsJson("""
            {"models":[{"id":"gemini-3.0-pro","displayName":"Gemini 3.0 Pro","description":"Next gen"}]}
            """);
        Assert.Null(wrappedReason);
        Assert.Single(wrappedModels);
        Assert.True(wrappedModels[0].IsDefault);

        var (unsupported, unsupportedReason) = AdditionalCli.ParseGeminiModels(
            new KanbanShift.Infrastructure.Processes.CommandOutput(1, "", "Unknown command: models", false));
        Assert.Empty(unsupported);
        Assert.NotNull(unsupportedReason);

        var (timedOut, timeoutReason) = AdditionalCli.ParseGeminiModels(
            new KanbanShift.Infrastructure.Processes.CommandOutput(-1, "", "", true));
        Assert.Empty(timedOut);
        Assert.NotNull(timeoutReason);

        // Gemini CLI does not accept --effort; BuildAcpArguments and BuildArguments must never pass it.
        var specWithEffort = Spec(AgentMode.Write) with { Effort = "high" };
        var acpArgs = GeminiCliAgent.BuildAcpArguments(specWithEffort, @"C:\ks\policy.toml", strictMcp: true);
        Assert.DoesNotContain("--effort", acpArgs);
        var legacyArgs = GeminiCliAgent.BuildArguments(Spec(AgentMode.Ask) with { Effort = "high" }, "Explain", null, true, true);
        Assert.DoesNotContain("--effort", legacyArgs);
    }
}
