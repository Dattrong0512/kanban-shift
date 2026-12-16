using System.Text.Json.Nodes;
using KanbanShift.Modules.Providers;
using KanbanShift.Modules.Providers.Agents;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions;

namespace KanbanShift.Tests;

/// <summary>M11 unit tests: stream parsers, capability mapping, AdditionalCli.Evaluate, config isolation and policy rules.</summary>
public sealed class AdditionalCliTest
{
    private static AgentSessionSpec Spec(ProviderKind kind, AgentMode mode = AgentMode.Ask, string? token = "tok-secret-123") =>
        new(
            "sess-1",
            @"C:\ks\wt\p1\PROJ-1",
            mode,
            new ResolvedProfile(kind, @"C:\bin\tool.exe", "sub", ProfileAuthMode.Subscription, null, null, null),
            kind == ProviderKind.GeminiCli ? "gemini-2.5-pro" : "anthropic/claude-sonnet",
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
    public void OpenCode_stream_parser_maps_steps_text_tools_usage_and_errors()
    {
        var parser = new OpenCodeAgent.StreamParser();
        var start = parser.Feed(JsonNode.Parse("""{"type":"step_start","sessionID":"ses_99","part":{"id":"p1","sessionID":"ses_99","type":"step-start"}}""")!.AsObject());
        Assert.Equal(AgentEventKind.Started, Assert.Single(start).Kind);
        Assert.Equal("ses_99", Assert.Single(start).CliSessionId);

        var t1 = parser.Feed(JsonNode.Parse("""{"type":"text","sessionID":"ses_99","part":{"messageID":"m1","text":"Hi "}}""")!.AsObject());
        var t2 = parser.Feed(JsonNode.Parse("""{"type":"text","sessionID":"ses_99","part":{"messageID":"m1","text":"there"}}""")!.AsObject());
        Assert.Equal("Hi ", Assert.Single(t1).Text);
        Assert.Equal("there", Assert.Single(t2).Text);

        var tool = parser.Feed(JsonNode.Parse("""
            {"type":"tool_use","sessionID":"ses_99","part":{"callID":"c1","tool":"read","state":{"status":"completed","input":{"filePath":"README.md"},"output":"# ok"}}}
            """)!.AsObject());
        Assert.Equal(3, tool.Count);
        Assert.Equal(AgentEventKind.MessageCompleted, tool[0].Kind);
        Assert.Equal("Hi there", tool[0].Text);
        Assert.Equal(AgentEventKind.ToolStarted, tool[1].Kind);
        Assert.Equal("read", tool[1].ToolName);
        Assert.Equal(AgentEventKind.ToolCompleted, tool[2].Kind);
        Assert.False(tool[2].IsError);

        var usage = parser.Feed(JsonNode.Parse("""
            {"type":"step_finish","sessionID":"ses_99","part":{"reason":"stop","cost":0.002,"tokens":{"input":100,"output":20}}}
            """)!.AsObject());
        Assert.Equal(AgentEventKind.Usage, Assert.Single(usage).Kind);

        var finished = parser.Complete(disposed: false, interrupted: false, exitCode: 0, stderr: string.Empty);
        Assert.Equal("completed", Assert.Single(finished).Status);
        Assert.NotNull(Assert.Single(finished).Usage);
    }

    [Theory]
    [InlineData("APIError", 429, "Rate limit exceeded", "rate_limited")]
    [InlineData("ProviderAuthError", 401, "Unauthorized", "auth_expired")]
    [InlineData("RuntimeError", 500, "Internal failure", "agent_error")]
    public void OpenCode_stream_parser_classifies_errors(string name, int statusCode, string message, string expectedCode)
    {
        var parser = new OpenCodeAgent.StreamParser();
        var err = parser.Feed(new JsonObject
        {
            ["type"] = "error",
            ["sessionID"] = "ses_1",
            ["error"] = new JsonObject
            {
                ["name"] = name,
                ["data"] = new JsonObject
                {
                    ["message"] = message,
                    ["statusCode"] = statusCode,
                },
            },
        });
        Assert.DoesNotContain(err, e => e.Kind == AgentEventKind.Error);

        var done = parser.Complete(disposed: false, interrupted: false, exitCode: 1, stderr: string.Empty);
        var completed = Assert.Single(done);
        Assert.Equal(AgentEventKind.TurnCompleted, completed.Kind);
        Assert.Equal("failed", completed.Status);
        Assert.True(completed.IsError);
        Assert.Equal(expectedCode, completed.Code);
        Assert.Equal(message, completed.Text);
    }

    [Theory]
    [InlineData(ProviderKind.GeminiCli, "gemini", "GEMINI_CLI_HOME")]
    [InlineData(ProviderKind.OpenCode, "opencode", "XDG_CONFIG_HOME")]
    public void M11_stop_details_direct_terminal_reauth_and_omit_in_app_signin_or_api_key_profiles(
        ProviderKind kind,
        string cliName,
        string homeEnv)
    {
        var auth = SessionManager.StopDetailFor(kind, "auth_expired");
        Assert.Contains(cliName, auth, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("terminal", auth, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("isolated provider home", auth, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(homeEnv, auth, StringComparison.Ordinal);
        Assert.DoesNotContain("Settings", auth, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("API key", auth, StringComparison.OrdinalIgnoreCase);

        var rateLimited = SessionManager.StopDetailFor(kind, "rate_limited");
        Assert.Contains("does not retry", rateLimited, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Settings", rateLimited, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("API key", rateLimited, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("profile", rateLimited, StringComparison.OrdinalIgnoreCase);

        var policy = SessionManager.StopDetailFor(kind, "provider_policy");
        Assert.DoesNotContain("Settings", policy, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("API key", policy, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("profile", policy, StringComparison.OrdinalIgnoreCase);

        var primaryAuth = SessionManager.StopDetailFor(ProviderKind.ClaudeCode, "auth_expired");
        Assert.Contains("Settings → Providers", primaryAuth, StringComparison.Ordinal);
    }

    [Fact]
    public void Gemini_and_OpenCode_configs_isolate_mcp_enforce_read_only_and_reject_write_mode()
    {
        var geminiSpec = Spec(ProviderKind.GeminiCli);
        var geminiSettings = GeminiCliAgent.BuildSystemSettings(geminiSpec);
        var geminiServers = geminiSettings["mcpServers"]!.AsObject();
        Assert.Equal(["kanbanshift"], geminiServers.Select(p => p.Key));
        Assert.Equal(["kanbanshift"], geminiSettings["mcp"]!["allowed"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Contains("write_file", geminiSettings["tools"]!["exclude"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.True(geminiSettings["security"]!["blockGitExtensions"]!.GetValue<bool>());
        Assert.Empty(geminiSettings["security"]!["allowedExtensions"]!.AsArray());

        var geminiArgs = GeminiCliAgent.BuildArguments(geminiSpec, "Explain", "gem_1", canResume: true, strictMcp: true);
        Assert.Contains("--approval-mode", geminiArgs);
        Assert.Contains("plan", geminiArgs);
        Assert.Contains("--resume", geminiArgs);
        Assert.Contains("--allowed-mcp-server-names", geminiArgs);
        Assert.DoesNotContain(geminiArgs, a => a.Contains("tok-secret-123", StringComparison.Ordinal));
        Assert.Throws<AgentStartException>(() => GeminiCliAgent.BuildArguments(Spec(ProviderKind.GeminiCli, AgentMode.Write), "Edit", null, true, true));

        var openCodeSpec = Spec(ProviderKind.OpenCode);
        var openCodeConfig = OpenCodeAgent.BuildConfig(openCodeSpec);
        Assert.Equal("deny", openCodeConfig["permission"]!["*"]!.GetValue<string>());
        Assert.Equal("deny", openCodeConfig["permission"]!["edit"]!.GetValue<string>());
        Assert.Equal("deny", openCodeConfig["permission"]!["bash"]!.GetValue<string>());
        Assert.Equal("deny", openCodeConfig["permission"]!["external_directory"]!.GetValue<string>());
        Assert.Equal("allow", openCodeConfig["permission"]!["read"]!.GetValue<string>());
        Assert.Equal("allow", openCodeConfig["permission"]!["kanbanshift_*"]!.GetValue<string>());
        var openCodeServers = openCodeConfig["mcp"]!.AsObject();
        Assert.Equal(["kanbanshift"], openCodeServers.Select(p => p.Key));
        Assert.Equal("remote", openCodeServers["kanbanshift"]!["type"]!.GetValue<string>());

        var openCodeArgs = OpenCodeAgent.BuildArguments(openCodeSpec, "-leading-dash", "ses_1", canResume: true);
        Assert.Equal("run", openCodeArgs[0]);
        Assert.Contains("--pure", openCodeArgs);
        Assert.Contains("--agent", openCodeArgs);
        Assert.Contains("--session", openCodeArgs);
        Assert.Contains("--", openCodeArgs);
        Assert.DoesNotContain(openCodeArgs, a => a.Contains("tok-secret-123", StringComparison.Ordinal));
        Assert.Throws<AgentStartException>(() => OpenCodeAgent.BuildArguments(Spec(ProviderKind.OpenCode, AgentMode.Write), "Edit", null, true));
    }

    [Fact]
    public void Permission_policy_covers_gemini_and_opencode_tool_names()
    {
        var context = new PolicyContext(@"C:\ks\wt\p1\PROJ-1", [], []);

        Assert.Equal(PolicyVerdict.Deny, PermissionPolicy.Evaluate("run_shell_command", new JsonObject { ["command"] = "git push origin main" }, context).Verdict);
        Assert.Equal(PolicyVerdict.Deny, PermissionPolicy.Evaluate("bash", new JsonObject { ["command"] = "git reset --hard HEAD~1" }, context).Verdict);
        Assert.Equal(PolicyVerdict.Deny, PermissionPolicy.Evaluate("write_file", new JsonObject { ["file_path"] = @"C:\other\a.txt" }, context).Verdict);
        Assert.Equal(PolicyVerdict.Deny, PermissionPolicy.Evaluate("edit", new JsonObject { ["filePath"] = @"C:\ks\wt\p1\PROJ-1\.git\HEAD" }, context).Verdict);
        Assert.Equal(PolicyVerdict.Deny, PermissionPolicy.Evaluate("read_file", new JsonObject { ["file_path"] = @"C:\Users\dev\.gemini\oauth_creds.json" }, context).Verdict);
        Assert.Equal(PolicyVerdict.Deny, PermissionPolicy.Evaluate("read", new JsonObject { ["filePath"] = @"C:\Users\dev\.local\share\opencode\auth.json" }, context).Verdict);

        Assert.True(PermissionPolicy.IsReadOnlyTool("read_file"));
        Assert.True(PermissionPolicy.IsReadOnlyTool("read"));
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
        var gemini = AdditionalCli.Evaluate("gemini", "0.73.0",
            "--prompt --output-format stream-json --approval-mode plan --resume --allowed-mcp-server-names", true, @"C:\bin\gemini.exe");
        Assert.True(gemini.ReadyForAsk);
        Assert.True(gemini.VersionVerified);
        Assert.True(gemini.Capabilities.Streaming);
        Assert.True(gemini.Capabilities.Resume);
        Assert.True(gemini.Capabilities.ReadOnly);
        Assert.True(gemini.Capabilities.StrictMcp);
        Assert.False(gemini.Capabilities.ApprovalRequests);
        Assert.False(gemini.Capabilities.NativeStructuredOutput);
        Assert.Equal("none", gemini.Capabilities.LiveSteering);

        var openCodeUnverifiedVersion = AdditionalCli.Evaluate("opencode", "1.20.0", "--format json --agent --pure", true, @"C:\bin\opencode.exe");
        Assert.True(openCodeUnverifiedVersion.ReadyForAsk);
        Assert.False(openCodeUnverifiedVersion.VersionVerified);
        Assert.False(openCodeUnverifiedVersion.Capabilities.Resume);
        Assert.False(openCodeUnverifiedVersion.Capabilities.ApprovalRequests);

        var paths = new KanbanShift.Infrastructure.AppPaths(@"C:\ks-home");
        Assert.Equal(@"C:\ks-home\providers\gemini", AdditionalCli.ProviderHome(ProviderKind.GeminiCli, paths));
        Assert.Equal(@"C:\ks-home\providers\opencode", AdditionalCli.ProviderHome(ProviderKind.OpenCode, paths));
    }
}
