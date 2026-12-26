using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.Providers.Contracts;
using Microsoft.Extensions.Logging;
using static KanbanShift.Modules.Providers.Agents.AgentJson;

namespace KanbanShift.Modules.Providers.Agents;

/// <summary>
/// Claude Code over stream-json (PoC-Claude F8): one long-lived <c>claude -p</c> process per session, user turns on stdin,
/// permission prompts as <c>can_use_tool</c> control requests, interrupt as a control request.
/// </summary>
internal sealed class ClaudeCodeAgent : IAgentSession
{
    public static readonly AgentCapabilities Caps = new(SteeringMode.Queued, Resume: true, Interrupt: true, NativeStructuredOutput: true,
        ApprovalRequests: true)
    {
        Fork = true,
    };

    /// <summary>D15 always-denied Git and credential commands mapped to their switchable built-in rule ID.</summary>
    internal static readonly (string RuleId, string Command)[] AlwaysDeniedCommandEntries =
    [
        (BuiltInPermissionRuleIds.DenyGitHistoryMutations, "git push"),
        (BuiltInPermissionRuleIds.DenyGitHistoryMutations, "git commit"),
        (BuiltInPermissionRuleIds.DenyGitHistoryMutations, "git merge"),
        (BuiltInPermissionRuleIds.DenyGitHistoryMutations, "git rebase"),
        (BuiltInPermissionRuleIds.DenyGitHistoryMutations, "git cherry-pick"),
        (BuiltInPermissionRuleIds.DenyGitHistoryMutations, "git reset --hard"),
        (BuiltInPermissionRuleIds.DenyGitHistoryMutations, "git clean"),
        (BuiltInPermissionRuleIds.DenyGitBranchWorktree, "git switch"),
        (BuiltInPermissionRuleIds.DenyGitBranchWorktree, "git checkout"),
        (BuiltInPermissionRuleIds.DenyGitBranchWorktree, "git branch -d"),
        (BuiltInPermissionRuleIds.DenyGitBranchWorktree, "git branch -D"),
        (BuiltInPermissionRuleIds.DenyGitBranchWorktree, "git branch --delete"),
        (BuiltInPermissionRuleIds.DenyGitBranchWorktree, "git branch -m"),
        (BuiltInPermissionRuleIds.DenyGitBranchWorktree, "git branch -M"),
        (BuiltInPermissionRuleIds.DenyGitBranchWorktree, "git branch --move"),
        (BuiltInPermissionRuleIds.DenyGitBranchWorktree, "git branch -f"),
        (BuiltInPermissionRuleIds.DenyGitBranchWorktree, "git branch --force"),
        (BuiltInPermissionRuleIds.DenyGitBranchWorktree, "git worktree remove"),
        (BuiltInPermissionRuleIds.DenyGitBranchWorktree, "git worktree prune"),
        (BuiltInPermissionRuleIds.DenyGitBranchWorktree, "git worktree move"),
        (BuiltInPermissionRuleIds.DenyGitRefRewrite, "git update-ref"),
        (BuiltInPermissionRuleIds.DenyGitRefRewrite, "git filter-branch"),
        (BuiltInPermissionRuleIds.DenyGitRefRewrite, "git filter-repo"),
        (BuiltInPermissionRuleIds.DenyCredentials, "git credential"),
        (BuiltInPermissionRuleIds.DenyCredentials, "cmdkey"),
        (BuiltInPermissionRuleIds.DenyCredentials, "vaultcmd"),
        (BuiltInPermissionRuleIds.DenyCredentials, "security"),
    ];

    /// <summary>D15 always-denied file rules mapped to their switchable built-in rule ID (.git and credential folders).</summary>
    internal static readonly (string RuleId, string Rule)[] AlwaysDeniedFileRuleEntries =
    [
        (BuiltInPermissionRuleIds.DenyWorkspaceBoundary, "Edit(.git/**)"),
        (BuiltInPermissionRuleIds.DenyWorkspaceBoundary, "Write(.git/**)"),
        (BuiltInPermissionRuleIds.DenyWorkspaceBoundary, "MultiEdit(.git/**)"),
        (BuiltInPermissionRuleIds.DenyWorkspaceBoundary, "NotebookEdit(.git/**)"),
        (BuiltInPermissionRuleIds.DenyWorkspaceBoundary, "Edit(**/.git/**)"),
        (BuiltInPermissionRuleIds.DenyWorkspaceBoundary, "Write(**/.git/**)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Read(~/.ssh/**)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Edit(~/.ssh/**)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Write(~/.ssh/**)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Read(~/.aws/**)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Edit(~/.aws/**)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Write(~/.aws/**)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Read(~/.azure/**)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Edit(~/.azure/**)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Write(~/.azure/**)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Read(~/.gnupg/**)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Edit(~/.gnupg/**)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Write(~/.gnupg/**)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Read(~/.git-credentials)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Edit(~/.git-credentials)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Write(~/.git-credentials)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Read(~/.npmrc)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Edit(~/.npmrc)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Write(~/.npmrc)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Read(~/.netrc)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Edit(~/.netrc)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Write(~/.netrc)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Read(~/.claude/.credentials*)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Edit(~/.claude/.credentials*)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Write(~/.claude/.credentials*)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Read(~/.codex/auth.json)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Edit(~/.codex/auth.json)"),
        (BuiltInPermissionRuleIds.DenyCredentials, "Write(~/.codex/auth.json)"),
    ];

    internal static string[] BuildAlwaysDeniedTools(IReadOnlySet<string>? disabledBuiltInRules) =>
        AlwaysDeniedCommandEntries
            .Where(e => BuiltInPermissionRuleIds.IsEnabled(disabledBuiltInRules, e.RuleId))
            .SelectMany(e => new[]
            {
                $"Bash({e.Command})",
                $"Bash({e.Command} *)",
                $"PowerShell({e.Command})",
                $"PowerShell({e.Command} *)",
            })
            .Concat(AlwaysDeniedFileRuleEntries
                .Where(e => BuiltInPermissionRuleIds.IsEnabled(disabledBuiltInRules, e.RuleId))
                .Select(e => e.Rule))
            .ToArray();

    private static readonly TimeSpan ControlTimeout = TimeSpan.FromSeconds(15);
    private const int MaxStderrLines = 20;
    internal const int MaxStderrChars = 2000;
    private const int MaxReportedStderrChars = 1000;

    /// <summary>Read-only steps (D8, D11): only reading tools, never a permission prompt.</summary>
    internal static readonly string[] ReadOnlyTools = ["Read", "Grep", "Glob"];

    private readonly ManagedProcess _process;
    private readonly AgentSessionSpec _spec;
    private readonly SecretRedactor _redactor;
    private readonly ILogger _log;
    private readonly Channel<AgentEvent> _events = Channel.CreateUnbounded<AgentEvent>(new UnboundedChannelOptions { SingleReader = true });
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Dictionary<string, JsonNode?> _approvalInputs = [];
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _pendingControls = new();
    private readonly Lock _stderrLock = new();
    private readonly Queue<string> _stderrLines = new();
    private readonly Task _stderrTask;
    private int _stderrChars;
    private volatile bool _disposing;
    private volatile bool _turnResultSeen;
    private string? _messageId;

    // The latest request of the main conversation. The result's own usage adds up every request of the turn, so it is not the context size.
    private JsonObject? _contextUsage;
    private string? _contextMessageId;
    private string? _contextModel;
    private string? _initModel;
    private string? _turnAssistantError;
    private string? _turnApiErrorType;
    private int? _turnApiErrorStatus;
    private bool _turnRateLimitRejected;
    private volatile bool _interruptRequested;
    private int _controlId;
    private readonly BackgroundProcesses _background;
    private readonly string? _mcpConfigPath;
    private readonly string? _settingsPath;

    private ClaudeCodeAgent(ManagedProcess process, AgentSessionSpec spec, string cliSessionId, string? mcpConfigPath, string? settingsPath,
        SecretRedactor redactor, ILogger log)
    {
        _process = process;
        _background = BackgroundProcesses.Of(process);
        _mcpConfigPath = mcpConfigPath;
        _settingsPath = settingsPath;
        _spec = spec;
        _redactor = redactor;
        _log = log;
        CliSessionId = cliSessionId;
        _stderrTask = Task.Run(DrainStderrAsync);
        _ = Task.Run(ReadLoopAsync);
    }

    public AgentCapabilities Capabilities => Caps;

    public string? CliSessionId { get; private set; }

    public ChannelReader<AgentEvent> Events => _events.Reader;

    public bool HasBackgroundWork => _background.Any();

    public static async Task<ClaudeCodeAgent> StartAsync(ProcessLauncher launcher, AgentSessionSpec spec, SecretRedactor redactor, string mcpConfigDirectory,
        ILogger log, CancellationToken ct)
    {
        var cliSessionId = NewSessionId(spec);

        // The bearer token goes in a user-only file, never on the command line (visible to every process of the user).
        var mcpConfigPath = PrivateFile.Write(mcpConfigDirectory, "claude-" + spec.SessionId, McpConfig(spec).ToJsonString());
        string? settingsPath = null;
        if (spec.Mode == AgentMode.Write)
        {
            try
            {
                settingsPath = PrivateFile.Write(mcpConfigDirectory, "claude-settings-" + spec.SessionId, BuildSettings(spec.DisabledBuiltInRules).ToJsonString());
            }
            catch
            {
                PrivateFile.Delete(mcpConfigPath);
                throw;
            }
        }

        List<string> args;
        try
        {
            args = BuildArguments(spec, cliSessionId, mcpConfigPath, settingsPath);
        }
        catch
        {
            PrivateFile.Delete(mcpConfigPath);
            PrivateFile.Delete(settingsPath);
            throw;
        }

        var env = BuildEnvironment(spec);
        if (spec.McpToken is not null)
        {
            redactor.RegisterScope("mcp:" + spec.SessionId, spec.McpToken);
        }

        ManagedProcess process;
        try
        {
            process = await launcher.StartAsync(new ProcessSpec(spec.Profile.ExecutablePath, args, spec.WorkspacePath, "agent", env,
                SessionId: spec.SessionId), ct).ConfigureAwait(false);
        }
        catch
        {
            PrivateFile.Delete(mcpConfigPath);
            PrivateFile.Delete(settingsPath);
            throw;
        }

        return new ClaudeCodeAgent(process, spec, cliSessionId, mcpConfigPath, settingsPath, redactor, log);
    }

    /// <summary>D4: the few variables injected explicitly; everything else comes from the allowlist.</summary>
    internal static Dictionary<string, string>? BuildEnvironment(AgentSessionSpec spec)
    {
        var env = new Dictionary<string, string>();
        if (spec.Profile.AuthMode == ProfileAuthMode.ApiKey && spec.Profile.ApiKey is { } key)
        {
            env["ANTHROPIC_API_KEY"] = key;
        }
        else if (spec.Profile.SignInEnvironment is { } signIn)
        {
            foreach (var (name, value) in signIn)
            {
                env[name] = value;
            }
        }

        if (spec.AutoCompactAtTokens is { } window)
        {
            // https://code.claude.com/docs/en/model-config#set-the-auto-compact-window. The variable instead of --autocompact:
            // a CLI that does not know it ignores it, while an unknown flag stops the CLI from starting.
            env["CLAUDE_CODE_AUTO_COMPACT_WINDOW"] = window.ToString(CultureInfo.InvariantCulture);
        }

        return env.Count == 0 ? null : env;
    }

    /// <summary>D14: the agent sees only the KanbanShift MCP proxy, never the user's or the repository's MCP servers.</summary>
    internal static JsonObject McpConfig(AgentSessionSpec spec)
    {
        var mcp = new JsonObject
        {
            ["mcpServers"] = new JsonObject(),
        };
        if (spec.McpEndpoint is not null && spec.McpToken is not null)
        {
            mcp["mcpServers"]!["kanbanshift"] = new JsonObject
            {
                ["type"] = "http",
                ["url"] = spec.McpEndpoint.ToString(),
                ["headers"] = new JsonObject
                {
                    ["Authorization"] = "Bearer " + spec.McpToken,
                },
            };
        }

        return mcp;
    }

    /// <summary>D15 Layer 1 settings file: hard permissions.deny floor enforced before allow/bypass.</summary>
    internal static JsonObject BuildSettings(IReadOnlySet<string>? disabledBuiltInRules = null)
    {
        var deny = new JsonArray();
        foreach (var rule in BuildAlwaysDeniedTools(disabledBuiltInRules))
        {
            deny.Add(rule);
        }

        return new JsonObject
        {
            ["permissions"] = new JsonObject
            {
                ["deny"] = deny,
            },
            ["showThinkingSummaries"] = true,
        };
    }

    /// <summary>Without this Claude Code sends no readable thinking. As a setting, not a flag, so that older versions ignore it.</summary>
    internal const string ThinkingSettings = """{"showThinkingSummaries":true}""";

    internal static string CliPermissionMode(ApprovalMode mode) => mode switch
    {
        ApprovalMode.Ask => "manual",
        ApprovalMode.AutoEdits => "acceptEdits",
        ApprovalMode.FullAccess => "bypassPermissions",
        _ => throw new AgentStartException("unsupported_approval_mode", $"Approval mode '{mode}' is not valid for a Claude Code write session."),
    };

    /// <summary>The id of the conversation that this run writes to.</summary>
    internal static string NewSessionId(AgentSessionSpec spec) =>
        spec is { ResumeCliSessionId: { } resumed, Fork: false } ? resumed : Guid.NewGuid().ToString();

    internal static string[] ConversationArguments(AgentSessionSpec spec, string cliSessionId) => spec switch
    {
        { ResumeCliSessionId: null } => ["--session-id", cliSessionId],
        { Fork: true } => ["--resume", spec.ResumeCliSessionId, "--fork-session", "--session-id", cliSessionId],
        _ => ["--resume", cliSessionId],
    };

    internal static List<string> BuildArguments(AgentSessionSpec spec, string cliSessionId, string mcpConfigPath, string? settingsPath = null)
    {
        var args = new List<string>
        {
            "-p",
            "--input-format",
            "stream-json",
            "--output-format",
            "stream-json",
            "--verbose",
            "--include-partial-messages",
            "--setting-sources",
            "",
        };
        args.AddRange(ConversationArguments(spec, cliSessionId));
        if (!string.IsNullOrWhiteSpace(spec.Model))
        {
            args.AddRange(["--model", spec.Model]);
        }

        if (EffortLevels.IsValid(spec.Effort))
        {
            args.AddRange(["--effort", spec.Effort!]);
        }

        args.AddRange(["--strict-mcp-config", "--mcp-config", mcpConfigPath]);
        if (!string.IsNullOrWhiteSpace(spec.SystemPrompt))
        {
            args.AddRange(["--append-system-prompt", spec.SystemPrompt]);
        }

        if (spec.Mode == AgentMode.Write)
        {
            var permissionMode = CliPermissionMode(spec.ApprovalMode);

            // --allow-dangerously-skip-permissions enables live set_permission_mode switching into bypassPermissions
            // without changing the requested startup --permission-mode (verified against Claude Code 2.1.346).
            args.AddRange([
                "--permission-mode",
                permissionMode,
                "--permission-prompts",
                "host",
                "--permission-prompt-tool",
                "stdio",
                "--allow-dangerously-skip-permissions",
            ]);

            // D15 defence in depth: Claude refuses enabled built-in denials itself even under bypassPermissions, and Layer 2 denies them too.
            var disallowedTools = BuildAlwaysDeniedTools(spec.DisabledBuiltInRules);
            if (disallowedTools.Length > 0)
            {
                args.AddRange(["--disallowedTools", string.Join(',', disallowedTools)]);
            }

            if (!string.IsNullOrWhiteSpace(settingsPath))
            {
                args.AddRange(["--settings", settingsPath]);
            }
        }
        else
        {
            args.AddRange(["--tools", string.Join(',', ReadOnlyTools), "--permission-mode", "dontAsk", "--permission-prompts", "none"]);
            args.AddRange(["--settings", ThinkingSettings]);
            if (spec.AllowedMcpTools.Count > 0)
            {
                args.AddRange(["--allowedTools", string.Join(',', spec.AllowedMcpTools.Select(t => "mcp__kanbanshift__" + t))]);
            }
        }

        if (!string.IsNullOrWhiteSpace(spec.OutputJsonSchema))
        {
            args.AddRange(["--json-schema", spec.OutputJsonSchema]);
        }

        return args;
    }

    public Task SendAsync(string text, CancellationToken ct = default)
    {
        _interruptRequested = false;
        _turnResultSeen = false;
        _turnAssistantError = null;
        _turnApiErrorType = null;
        _turnApiErrorStatus = null;
        _turnRateLimitRejected = false;
        return WriteAsync(new JsonObject
        {
            ["type"] = "user",
            ["message"] = new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = text,
                }),
            },
        }, ct);
    }

    public Task SteerAsync(string text, CancellationToken ct = default) =>
        throw new NotSupportedException("Claude Code queues messages sent during a turn; it cannot inject them.");

    public Task InterruptAsync(CancellationToken ct = default)
    {
        _interruptRequested = true;
        return WriteAsync(new JsonObject
        {
            ["type"] = "control_request",
            ["request_id"] = "ks-interrupt-" + Interlocked.Increment(ref _controlId),
            ["request"] = new JsonObject
            {
                ["subtype"] = "interrupt",
            },
        }, ct);
    }

    public Task ResolveApprovalAsync(string requestId, ApprovalDecision decision, string? reason, CancellationToken ct = default)
    {
        JsonNode? input;
        lock (_approvalInputs)
        {
            _approvalInputs.Remove(requestId, out input);
        }

        var response = decision != ApprovalDecision.Deny
            ? new JsonObject
            {
                ["behavior"] = "allow",
                ["updatedInput"] = input?.DeepClone() ?? new JsonObject(),
            }
            : new JsonObject
            {
                ["behavior"] = "deny",
                ["message"] = reason ?? "Denied by the user in KanbanShift.",
            };
        return WriteAsync(new JsonObject
        {
            ["type"] = "control_response",
            ["response"] = new JsonObject
            {
                ["subtype"] = "success",
                ["request_id"] = requestId,
                ["response"] = response,
            },
        }, ct);
    }

    public async Task SetApprovalModeAsync(ApprovalMode mode, CancellationToken ct = default)
    {
        if (_spec.Mode != AgentMode.Write)
        {
            throw new AgentStartException("read_only", "Read-only sessions cannot change approval mode.");
        }

        var cliMode = CliPermissionMode(mode);
        var requestId = "ks-perm-" + Interlocked.Increment(ref _controlId);
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingControls[requestId] = tcs;
        try
        {
            await WriteAsync(new JsonObject
            {
                ["type"] = "control_request",
                ["request_id"] = requestId,
                ["request"] = new JsonObject
                {
                    ["subtype"] = "set_permission_mode",
                    ["mode"] = cliMode,
                },
            }, ct).ConfigureAwait(false);
            var reply = await tcs.Task.WaitAsync(ControlTimeout, ct).ConfigureAwait(false);
            if (Str(reply["subtype"]) != "success")
            {
                var err = Str(reply["error"]) ?? "Claude Code rejected the permission mode change.";
                throw new AgentStartException("approval_mode_failed", _redactor.Redact(err));
            }
        }
        catch (TimeoutException)
        {
            throw new AgentStartException("approval_mode_failed", "Claude Code did not confirm the permission mode change.");
        }
        finally
        {
            _pendingControls.TryRemove(requestId, out _);
        }
    }

    public async Task<bool> UpdateSettingsAsync(string? model, bool updateModel, string? effort, bool updateEffort, CancellationToken ct = default)
    {
        if (updateEffort)
        {
            // Claude Code takes --effort at process startup; restart cleanly with --resume before the next turn.
            return false;
        }

        if (!updateModel)
        {
            return true;
        }

        var trimmed = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
        if (trimmed is null)
        {
            return false;
        }

        var requestId = "ks-model-" + Interlocked.Increment(ref _controlId);
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingControls[requestId] = tcs;
        try
        {
            await WriteAsync(new JsonObject
            {
                ["type"] = "control_request",
                ["request_id"] = requestId,
                ["request"] = new JsonObject
                {
                    ["subtype"] = "set_model",
                    ["model"] = trimmed,
                },
            }, ct).ConfigureAwait(false);
            var reply = await tcs.Task.WaitAsync(ControlTimeout, ct).ConfigureAwait(false);
            return Str(reply["subtype"]) == "success";
        }
        catch (Exception ex) when (ex is TimeoutException or AgentStartException)
        {
            _log.LogDebug("Claude Code set_model control request fell back to resume restart: {Message}", _redactor.Redact(ex.Message));
            return false;
        }
        finally
        {
            _pendingControls.TryRemove(requestId, out _);
        }
    }

    private async Task WriteAsync(JsonObject message, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _process.Process.StandardInput.WriteLineAsync(message.ToJsonString().AsMemory(), ct).ConfigureAwait(false);
            await _process.Process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new AgentStartException("process_exited", "Claude Code is not running: " + ex.Message);
        }
        catch (ObjectDisposedException)
        {
            throw new AgentStartException("process_exited", "Claude Code is not running.");
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (await _process.Process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.Length == 0)
                {
                    continue;
                }

                JsonObject? msg;
                try
                {
                    msg = JsonNode.Parse(line) as JsonObject;
                }
                catch (JsonException)
                {
                    _log.LogDebug("Claude Code wrote a non-JSON line.");
                    continue;
                }

                if (msg is not null)
                {
                    await HandleAsync(msg).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            _log.LogDebug("Claude Code stdout closed: {Type}", ex.GetType().Name);
        }

        int? exitCode = null;
        try
        {
            await _process.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            exitCode = _process.Process.ExitCode;
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException)
        {
            // Still exiting; the session is ending anyway.
        }

        try
        {
            await _stderrTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Keep whatever stderr lines were already drained.
        }

        if (!_disposing && !_interruptRequested && !_turnResultSeen && exitCode is not null and not 0)
        {
            var stderrDiag = FormatActionableStderr(DrainCapturedStderr(), includeFallback: true);
            if (!string.IsNullOrWhiteSpace(stderrDiag))
            {
                Emit(new AgentEvent(AgentEventKind.Error)
                {
                    Code = ProviderSignals.Classify(stderrDiag, null),
                    Text = stderrDiag,
                });
            }
        }

        foreach (var (_, pending) in _pendingControls)
        {
            pending.TrySetException(new AgentStartException("process_exited", "Claude Code exited before answering the control request."));
        }

        _events.Writer.TryWrite(new AgentEvent(AgentEventKind.Exited)
        {
            ExitCode = exitCode,
        });
        _events.Writer.TryComplete();
    }

    private async Task HandleAsync(JsonObject msg)
    {
        switch (Str(msg["type"]))
        {
            case "system" when Str(msg["subtype"]) == "init":
                _background.Answered();
                CliSessionId = Str(msg["session_id"]) ?? CliSessionId;
                _initModel = Str(msg["model"]) ?? _initModel;
                Emit(new AgentEvent(AgentEventKind.Started)
                {
                    CliSessionId = CliSessionId,
                    Model = Str(msg["model"]),
                    SlashCommands = ParseSlashCommands(msg["slash_commands"] as JsonArray),
                });
                await CheckApiKeySourceAsync(Str(msg["apiKeySource"])).ConfigureAwait(false);
                break;
            case "system" when Str(msg["subtype"]) == "compact_boundary":
                // The size after a compaction is unknown until the next request reports it.
                _contextUsage = null;
                _contextMessageId = null;
                break;
            case "system" when Str(msg["subtype"]) == "api_retry":
                HandleRetry(msg);
                break;
            case "stream_event":
                CaptureStreamUsage(msg);
                HandleStream(msg["event"] as JsonObject);
                break;
            case "assistant":
                CaptureAssistantError(msg);
                CaptureAssistantUsage(msg);
                HandleAssistant(msg["message"] as JsonObject);
                break;
            case "user":
                HandleToolResults(msg["message"] as JsonObject);
                break;
            case "control_request" when Str(msg["request"]?["subtype"]) == "can_use_tool":
                HandlePermission(Str(msg["request_id"]) ?? "", (JsonObject)msg["request"]!);
                break;
            case "control_response":
                if (msg["response"] is JsonObject ctrlResp
                    && Str(ctrlResp["request_id"]) is { Length: > 0 } ctrlId
                    && _pendingControls.TryRemove(ctrlId, out var pending))
                {
                    pending.TrySetResult((JsonObject)ctrlResp.DeepClone());
                }

                break;
            case "rate_limit_event":
                if (ProviderSignals.FromClaude(msg["rate_limit_info"], DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) is { } quota)
                {
                    _turnRateLimitRejected = quota.Limited && !quota.UsingOverage;
                    Emit(new AgentEvent(AgentEventKind.Quota)
                    {
                        Quota = quota,
                    });
                }

                break;
            case "result" when _turnResultSeen:
                // The turn already ended with a refused sign-in.
                break;
            case "result":
                HandleResult(msg);
                break;
            default:
                break;
        }
    }

    /// <summary>
    /// The CLI repeats a failed request up to ten times, for minutes, and says nothing else meanwhile. Show that, and end the turn when
    /// the sign-in is refused twice: after one repeat the CLI had its chance to refresh it, so more repeats do not help.
    /// </summary>
    private void HandleRetry(JsonObject msg)
    {
        var attempt = Number(msg["attempt"]) ?? 1;
        var code = ProviderSignals.ClassifyClaude(null, Str(msg["error"]), null, (int?)Number(msg["error_status"]));
        if (code == ProviderSignals.AuthExpired && attempt >= 2)
        {
            if (_turnResultSeen)
            {
                return;
            }

            _turnResultSeen = true;
            Emit(new AgentEvent(AgentEventKind.TurnCompleted)
            {
                Status = "failed",
                Code = code,
                Text = "The provider refused this sign-in (401).",
                IsError = true,
            });
            return;
        }

        Emit(new AgentEvent(AgentEventKind.Notice)
        {
            Text = RetryNotice(code, Number(msg["error_status"]), attempt, Number(msg["max_retries"]), Number(msg["retry_delay_ms"])),
        });
    }

    internal static IReadOnlyList<AgentSlashCommand>? ParseSlashCommands(JsonArray? array)
    {
        if (array is null)
        {
            return null;
        }

        var result = new List<AgentSlashCommand>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in array)
        {
            string? rawName = null;
            string? description = null;
            string? argumentHint = null;
            if (item is JsonValue value && value.TryGetValue<string>(out var str))
            {
                rawName = str;
            }
            else if (item is JsonObject obj)
            {
                rawName = Str(obj["name"]);
                description = Str(obj["description"]);
                argumentHint = Str(obj["argumentHint"]) ?? Str(obj["argument_hint"]) ?? Str(obj["input"]?["hint"]);
            }

            var name = rawName?.Trim().TrimStart('/');
            if (string.IsNullOrWhiteSpace(name) || !seen.Add(name))
            {
                continue;
            }

            result.Add(new AgentSlashCommand(name, description, argumentHint));
        }

        return result;
    }

    internal static string RetryNotice(string code, long? status, long attempt, long? max, long? delayMs)
    {
        var reason = code switch
        {
            ProviderSignals.AuthExpired => "The provider refused the sign-in",
            ProviderSignals.RateLimited => "The provider limits requests",
            _ => status == 529 ? "The provider is overloaded" : "The provider did not answer",
        };
        var details = status is { } s ? $" ({s})" : "";
        var count = max is { } m ? $"{attempt} of {m}" : $"{attempt}";
        var wait = delayMs is { } d ? $" in {Math.Max(1, (d + 500) / 1000)} s" : "";
        return $"{reason}{details}. Try {count}{wait}.";
    }

    private static long? Number(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<long>(out var whole))
        {
            return whole;
        }

        return value.TryGetValue<double>(out var fraction) ? (long)fraction : null;
    }

    /// <summary>D4 second layer: the credential source the CLI picked must match the profile, otherwise the session stops.</summary>
    private async Task CheckApiKeySourceAsync(string? source)
    {
        var expectKey = _spec.Profile.AuthMode == ProfileAuthMode.ApiKey;
        var usesKey = source is not null && source != "none";
        if (expectKey == usesKey)
        {
            return;
        }

        Emit(new AgentEvent(AgentEventKind.Error)
        {
            Code = "auth_source_mismatch",
            Text = expectKey
                ? "Claude Code did not use the profile's API key."
                : $"Claude Code used an API key ({_redactor.Redact(source ?? "")}) instead of the subscription login.",
        });
        await _process.KillAsync().ConfigureAwait(false);
    }

    private void HandleStream(JsonObject? evt)
    {
        switch (Str(evt?["type"]))
        {
            case "message_start":
                _messageId = Str(evt?["message"]?["id"]) ?? Guid.NewGuid().ToString("N");
                break;
            case "content_block_delta" when Str(evt?["delta"]?["type"]) == "text_delta":
                _messageId ??= Guid.NewGuid().ToString("N");
                Emit(new AgentEvent(AgentEventKind.MessageDelta)
                {
                    MessageId = _messageId,
                    Text = Str(evt?["delta"]?["text"]) ?? "",
                });
                break;
            case "content_block_delta" when Str(evt?["delta"]?["type"]) == "thinking_delta":
                {
                    var thinking = Str(evt?["delta"]?["thinking"]) ?? Str(evt?["delta"]?["text"]);
                    if (!string.IsNullOrEmpty(thinking))
                    {
                        _messageId ??= Guid.NewGuid().ToString("N");
                        Emit(new AgentEvent(AgentEventKind.ReasoningDelta)
                        {
                            MessageId = _messageId,
                            Text = thinking,
                        });
                    }

                    break;
                }
            default:
                break;
        }
    }

    /// <summary>Subagents have their own context; only messages without a parent tool call belong to the main conversation.</summary>
    private static bool IsMainConversation(JsonObject msg) => Str(msg["parent_tool_use_id"]) is null;

    private void CaptureStreamUsage(JsonObject msg)
    {
        if (!IsMainConversation(msg) || msg["event"] is not JsonObject evt)
        {
            return;
        }

        if (Str(evt["type"]) == "message_start")
        {
            CaptureContextUsage(evt["message"] as JsonObject);
        }
        else if (Str(evt["type"]) == "message_delta" && _contextUsage is not null && evt["usage"]?["output_tokens"] is JsonValue output)
        {
            _contextUsage["output_tokens"] = output.DeepClone();
        }
    }

    private void CaptureAssistantUsage(JsonObject msg)
    {
        // The stream already reported this message, with the final output count.
        if (IsMainConversation(msg) && msg["message"] is JsonObject message && (Str(message["id"]) is not { } id || id != _contextMessageId))
        {
            CaptureContextUsage(message);
        }
    }

    private void CaptureContextUsage(JsonObject? message)
    {
        if (message?["usage"] is not JsonObject usage)
        {
            return;
        }

        var captured = new JsonObject();
        var input = 0L;
        foreach (var name in (string[])["input_tokens", "cache_creation_input_tokens", "cache_read_input_tokens"])
        {
            if (usage[name] is JsonValue value && value.TryGetValue<long>(out var tokens) && tokens > 0)
            {
                captured[name] = tokens;
                input += tokens;
            }
        }

        // Messages the CLI writes itself, such as API errors, report zeros.
        if (input == 0)
        {
            return;
        }

        captured["output_tokens"] = usage["output_tokens"]?.DeepClone() ?? 0;
        _contextUsage = captured;
        _contextMessageId = Str(message["id"]);
        _contextModel = Str(message["model"]);
    }

    /// <summary>The context window the CLI reports for the session's model; <c>modelUsage</c> also lists the models of subagents.</summary>
    private long? ReportedContextWindow(JsonObject? modelUsage)
    {
        if (modelUsage is null)
        {
            return null;
        }

        var entry = (_initModel is null ? null : modelUsage[_initModel])
            ?? (_contextModel is null ? null : modelUsage[_contextModel])
            ?? modelUsage.Select(m => m.Value).FirstOrDefault(m => _contextModel is not null && Str(m?["canonicalModel"]) == _contextModel)
            ?? (modelUsage.Count == 1 ? modelUsage.First().Value : null);
        return entry?["contextWindow"] is JsonValue value && value.TryGetValue<long>(out var window) && window > 0 ? window : null;
    }

    private void CaptureAssistantError(JsonObject msg)
    {
        if (Str(msg["error"]) is { Length: > 0 } err)
        {
            _turnAssistantError = err;
        }

        if (Str(msg["api_error_type"]) is { Length: > 0 } type)
        {
            _turnApiErrorType = type;
        }

        if (msg["api_error_status"] is JsonValue v && v.TryGetValue<int>(out var status))
        {
            _turnApiErrorStatus = status;
        }
    }

    private void HandleAssistant(JsonObject? message)
    {
        var parts = message?["content"] as JsonArray ?? [];
        var text = string.Concat(parts.OfType<JsonObject>().Where(p => Str(p["type"]) == "text").Select(p => Str(p["text"]) ?? ""));
        if (text.Length > 0)
        {
            Emit(new AgentEvent(AgentEventKind.MessageCompleted)
            {
                MessageId = Str(message?["id"]) ?? _messageId ?? Guid.NewGuid().ToString("N"),
                Text = text,
            });
            _messageId = null;
        }

        foreach (var tool in parts.OfType<JsonObject>().Where(p => Str(p["type"]) == "tool_use"))
        {
            _background.ToolStarts();
            Emit(new AgentEvent(AgentEventKind.ToolStarted)
            {
                CallId = Str(tool["id"]),
                ToolName = Str(tool["name"]),
                Input = tool["input"]?.DeepClone(),
            });
        }
    }

    private void HandleToolResults(JsonObject? message)
    {
        foreach (var result in (message?["content"] as JsonArray ?? []).OfType<JsonObject>().Where(p => Str(p["type"]) == "tool_result"))
        {
            var content = result["content"];
            var text = content is JsonValue
                ? Str(content)
                : string.Join("\n", (content as JsonArray ?? []).OfType<JsonObject>().Select(c => Str(c["text"]) ?? ""));
            Emit(new AgentEvent(AgentEventKind.ToolCompleted)
            {
                CallId = Str(result["tool_use_id"]),
                Text = text,
                IsError = result["is_error"] is JsonValue v && v.TryGetValue<bool>(out var e) && e,
            });
        }
    }

    private void HandlePermission(string requestId, JsonObject request)
    {
        var input = request["input"]?.DeepClone();
        lock (_approvalInputs)
        {
            _approvalInputs[requestId] = input;
        }

        Emit(new AgentEvent(AgentEventKind.ApprovalRequested)
        {
            RequestId = requestId,
            ToolName = Str(request["tool_name"]),
            CallId = Str(request["tool_use_id"]),
            Input = input,
            Description = Str(request["description"]),
        });
    }

    private void HandleResult(JsonObject msg)
    {
        _turnResultSeen = true;
        _background.Answered();
        var stderrLines = DrainCapturedStderr();
        var isError = msg["is_error"] is JsonValue v && v.TryGetValue<bool>(out var e) && e;
        var text = ProviderSignals.ExtractClaudeErrorMessage(msg);
        string? code = null;
        string status;
        if (_interruptRequested && Str(msg["subtype"]) != "success")
        {
            status = "interrupted";
        }
        else if (isError)
        {
            status = "failed";
            var stderrDiag = FormatActionableStderr(stderrLines, includeFallback: string.IsNullOrWhiteSpace(text));
            if (!string.IsNullOrWhiteSpace(stderrDiag))
            {
                if (string.IsNullOrWhiteSpace(text))
                {
                    text = stderrDiag;
                }
                else if (!text.Contains(stderrDiag, StringComparison.OrdinalIgnoreCase))
                {
                    text = text + "\n" + stderrDiag;
                }
            }

            code = ProviderSignals.ClassifyClaude(msg, _turnAssistantError, _turnApiErrorType, _turnApiErrorStatus, _turnRateLimitRejected);
            if (code == ProviderSignals.AgentError && !string.IsNullOrWhiteSpace(stderrDiag))
            {
                code = ProviderSignals.Classify(stderrDiag, null);
            }
        }
        else
        {
            status = "completed";
        }

        _interruptRequested = false;
        _turnAssistantError = null;
        _turnApiErrorType = null;
        _turnApiErrorStatus = null;
        _turnRateLimitRejected = false;
        long? durationApiMs = null;
        if (msg["duration_api_ms"] is JsonValue apiVal)
        {
            if (apiVal.TryGetValue<long>(out var apiLong))
            {
                durationApiMs = apiLong;
            }
            else if (apiVal.TryGetValue<double>(out var apiDouble))
            {
                durationApiMs = (long)Math.Round(apiDouble);
            }
        }

        Emit(new AgentEvent(AgentEventKind.TurnCompleted)
        {
            Status = status,
            Code = code,
            Text = text,
            IsError = isError,
            Structured = msg["structured_output"]?.DeepClone(),
            DurationApiMs = durationApiMs,
            Usage = new JsonObject
            {
                ["usage"] = msg["usage"]?.DeepClone(),
                ["contextUsage"] = _contextUsage?.DeepClone(),
                ["contextWindow"] = ReportedContextWindow(msg["modelUsage"] as JsonObject),
                ["costUsd"] = msg["total_cost_usd"]?.DeepClone(),
                ["durationMs"] = msg["duration_ms"]?.DeepClone(),
                ["durationApiMs"] = msg["duration_api_ms"]?.DeepClone(),
            },
        });
    }

    private void Emit(AgentEvent e) => _events.Writer.TryWrite(e);

    private async Task DrainStderrAsync()
    {
        try
        {
            while (await _process.Process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                var cleaned = SanitizeStderrLine(line, _redactor);
                if (string.IsNullOrEmpty(cleaned))
                {
                    continue;
                }

                if (IsActionableStderrLine(cleaned))
                {
                    _log.LogWarning("claude stderr: {Line}", cleaned);
                }
                else
                {
                    _log.LogDebug("claude stderr: {Line}", cleaned);
                }

                CaptureStderrLine(cleaned);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Process ended.
        }
    }

    internal static string SanitizeStderrLine(string? line, SecretRedactor redactor)
    {
        var stripped = CleanStderrLine(line);
        if (string.IsNullOrEmpty(stripped))
        {
            return string.Empty;
        }

        return redactor.Redact(stripped);
    }

    internal static string TruncateStderrLine(string line) =>
        line.Length <= MaxStderrChars ? line : line[..(MaxStderrChars - 1)] + "…";

    private void CaptureStderrLine(string line)
    {
        var bounded = TruncateStderrLine(line);
        lock (_stderrLock)
        {
            _stderrLines.Enqueue(bounded);
            _stderrChars += bounded.Length;
            while (_stderrLines.Count > MaxStderrLines || (_stderrChars > MaxStderrChars && _stderrLines.Count > 1))
            {
                _stderrChars -= _stderrLines.Dequeue().Length;
            }
        }
    }

    private List<string> DrainCapturedStderr()
    {
        lock (_stderrLock)
        {
            if (_stderrLines.Count == 0)
            {
                return [];
            }

            var snapshot = new List<string>(_stderrLines);
            _stderrLines.Clear();
            _stderrChars = 0;
            return snapshot;
        }
    }

    private static readonly string[] ActionableStderrMarkers =
    [
        "error",
        "failed",
        "fatal",
        "exception",
        "oauth",
        "auth",
        "login",
        "log in",
        "logged in",
        "logged out",
        "token",
        "refresh",
        "401",
        "403",
        "429",
        "unauthorized",
        "unauthenticated",
        "expired",
        "permission",
        "denied",
        "invalid",
        "missing",
        "not found",
        "cannot",
        "unable to",
        "refused",
        "timeout",
        "timed out",
        "econnrefused",
        "enotfound",
        "mcp",
        "rate limit",
        "rate_limit",
        "usage limit",
    ];

    internal static string CleanStderrLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return string.Empty;
        }

        if (!line.Contains('\x1B'))
        {
            return line.Trim();
        }

        var sb = new StringBuilder(line.Length);
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '\x1B' && i + 1 < line.Length && line[i + 1] == '[')
            {
                i += 2;
                while (i < line.Length && (line[i] < '@' || line[i] > '~'))
                {
                    i++;
                }

                continue;
            }

            sb.Append(line[i]);
        }

        return sb.ToString().Trim();
    }

    internal static bool IsNoiseStderrLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return true;
        }

        return line.Contains("ExperimentalWarning", StringComparison.OrdinalIgnoreCase)
            || line.Contains("DeprecationWarning", StringComparison.OrdinalIgnoreCase)
            || line.Contains("MaxListenersExceededWarning", StringComparison.OrdinalIgnoreCase)
            || line.Contains("trace-deprecation", StringComparison.OrdinalIgnoreCase)
            || line.Contains("Debugger listening", StringComparison.OrdinalIgnoreCase)
            || line.StartsWith("[DEBUG]", StringComparison.OrdinalIgnoreCase)
            || line.StartsWith("DEBUG:", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsActionableStderrLine(string line)
    {
        if (IsNoiseStderrLine(line))
        {
            return false;
        }

        foreach (var marker in ActionableStderrMarkers)
        {
            if (line.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static string? FormatActionableStderr(IReadOnlyList<string> lines, bool includeFallback = false)
    {
        if (lines.Count == 0)
        {
            return null;
        }

        var selected = new List<string>();
        foreach (var raw in lines)
        {
            var cleaned = CleanStderrLine(raw);
            if (!IsActionableStderrLine(cleaned))
            {
                continue;
            }

            if (selected.Count == 0 || !string.Equals(selected[^1], cleaned, StringComparison.Ordinal))
            {
                selected.Add(cleaned);
            }
        }

        if (selected.Count == 0 && includeFallback)
        {
            foreach (var raw in lines)
            {
                var cleaned = CleanStderrLine(raw);
                if (IsNoiseStderrLine(cleaned))
                {
                    continue;
                }

                if (selected.Count == 0 || !string.Equals(selected[^1], cleaned, StringComparison.Ordinal))
                {
                    selected.Add(cleaned);
                }
            }

            if (selected.Count > 5)
            {
                selected = selected.GetRange(selected.Count - 5, 5);
            }
        }

        if (selected.Count == 0)
        {
            return null;
        }

        var sb = new StringBuilder();
        foreach (var item in selected)
        {
            if (sb.Length > 0)
            {
                sb.Append('\n');
            }

            if (sb.Length + item.Length > MaxReportedStderrChars)
            {
                var remaining = MaxReportedStderrChars - sb.Length;
                if (remaining > 1)
                {
                    sb.Append(item.AsSpan(0, remaining - 1)).Append('…');
                }

                break;
            }

            sb.Append(item);
        }

        return sb.Length > 0 ? sb.ToString() : null;
    }

    public async ValueTask DisposeAsync()
    {
        _disposing = true;
        try
        {
            _process.Process.StandardInput.Close();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            // Already closed.
        }

        await _process.StopAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        await _process.DisposeAsync().ConfigureAwait(false);
        PrivateFile.Delete(_mcpConfigPath);
        PrivateFile.Delete(_settingsPath);
        _writeLock.Dispose();
    }
}
