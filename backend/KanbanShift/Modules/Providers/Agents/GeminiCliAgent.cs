using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Providers.Gemini;
using Microsoft.Extensions.Logging;
using static KanbanShift.Modules.Providers.Agents.AgentJson;

namespace KanbanShift.Modules.Providers.Agents;

/// <summary>
/// Gemini CLI (0.74.0) adapter supporting persistent Agent Client Protocol (<c>--acp</c>) sessions over JSON-RPC 2.0
/// stdio with host-mediated <c>session/request_permission</c>, live <c>session/set_mode</c>, <c>session/cancel</c>,
/// <c>session/load</c> resume, D15/D26 Layer 1 TOML policy rules (<c>--policy</c>/<c>--admin-policy</c>), isolated
/// <c>GEMINI_CLI_HOME</c>, exclusive MCP proxy, and D11 structured JSON fallback extraction.
/// Retains headless <c>stream-json</c> read-only fallback when an older Gemini CLI without <c>--acp</c> is probed.
/// </summary>
internal sealed partial class GeminiCliAgent : IAgentSession
{
    public const string VerifiedVersion = "0.74.0";

    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ControlTimeout = TimeSpan.FromSeconds(15);

    private readonly ProcessLauncher _launcher;
    private readonly AgentSessionSpec _spec;
    private readonly AgentCapabilities _capabilities;
    private readonly string _geminiHome;
    private readonly string _settingsPath;
    private readonly string? _policyPath;
    private readonly string? _systemPromptPath;
    private readonly SecretRedactor _redactor;
    private readonly ILogger _log;
    private readonly Channel<AgentEvent> _events = Channel.CreateUnbounded<AgentEvent>(new UnboundedChannelOptions
    {
        SingleReader = true,
    });
    private readonly SemaphoreSlim _turnLock = new(1, 1);

    // ACP persistent state (when _rpc is non-null).
    private readonly GeminiAcpRpc? _rpc;
    private const int MaxContinuesAfterRefusal = 8;

    private readonly ConcurrentDictionary<string, PendingRequest> _pendingApprovals = new(StringComparer.Ordinal);
    private readonly bool _antigravity;
    private volatile string? _refusedReason;
    private readonly StringBuilder _acpTurnText = new();
    private readonly Lock _acpTextLock = new();
    private Task? _activeAcpTurn;
    private string? _acpMessageId;
    private int _acpTurnActive;

    // Legacy headless fallback state (only used when _rpc is null).
    private TurnProcess? _activeProcess;
    private Task? _activeRead;

    private volatile bool _turnInterrupted;
    private string? _model;
    private int _disposedState;
    private int? _lastExitCode;

    public bool HasBackgroundWork => _rpc?.Background.Any() ?? _activeProcess is not null;

    private bool IsDisposed => Volatile.Read(ref _disposedState) != 0;

    private GeminiCliAgent(
        ProcessLauncher launcher,
        AgentSessionSpec spec,
        AgentCapabilities capabilities,
        string geminiHome,
        string settingsPath,
        string? policyPath,
        string? systemPromptPath,
        GeminiAcpRpc? rpc,
        string? cliSessionId,
        SecretRedactor redactor,
        ILogger log)
    {
        _launcher = launcher;
        _spec = spec;
        _capabilities = capabilities;
        _geminiHome = geminiHome;
        _settingsPath = settingsPath;
        _policyPath = policyPath;
        _systemPromptPath = systemPromptPath;
        _rpc = rpc;
        _redactor = redactor;
        _log = log;
        _model = spec.Model;
        _antigravity = Antigravity.Is(spec.Profile.ExecutablePath);
        CliSessionId = cliSessionId;
    }

    private sealed record PendingRequest(JsonNode RpcId, string AllowOption, string DenyOption);

    public AgentCapabilities Capabilities => _capabilities;

    public string? CliSessionId { get; private set; }

    public ChannelReader<AgentEvent> Events => _events.Reader;

    public static AgentCapabilities CreateCapabilities(
        bool ready,
        bool resume,
        bool strictMcp,
        string? blockedReason,
        bool acp = false) =>
        new(
            SteeringMode.None,
            Resume: ready && (acp || resume),
            Interrupt: ready,
            NativeStructuredOutput: false,
            ApprovalRequests: ready && acp,
            Streaming: ready,
            ReadOnly: ready,
            StrictMcp: ready && strictMcp,
            BlockedReason: ready ? null : blockedReason,
            StructuredOutputFallback: ready && acp);

    internal static ApprovalMode EffectiveApprovalMode(AgentSessionSpec spec)
    {
        if (spec.Mode != AgentMode.Write)
        {
            return ApprovalMode.ReadOnly;
        }

        return spec.ApprovalMode == ApprovalMode.ReadOnly ? ApprovalMode.Ask : spec.ApprovalMode;
    }

    internal static string ApprovalModeCliArg(ApprovalMode mode) => mode switch
    {
        ApprovalMode.ReadOnly => "plan",
        ApprovalMode.AutoEdits => "auto_edit",
        ApprovalMode.FullAccess => "yolo",
        _ => "default",
    };

    internal static string ApprovalModeAcpId(ApprovalMode mode) => mode switch
    {
        ApprovalMode.ReadOnly => "plan",
        ApprovalMode.AutoEdits => "autoEdit",
        ApprovalMode.FullAccess => "yolo",
        _ => "default",
    };

    public static async Task<GeminiCliAgent> StartAsync(
        ProcessLauncher launcher,
        AgentSessionSpec spec,
        AgentCapabilities capabilities,
        string geminiHome,
        string privateDirectory,
        SecretRedactor redactor,
        ILogger log,
        CancellationToken ct,
        bool supportsAdminPolicy = true)
    {
        ct.ThrowIfCancellationRequested();
        if (capabilities.BlockedReason is { } reason)
        {
            throw new AgentStartException("provider_blocked", reason);
        }

        if (spec.Mode == AgentMode.Write && !capabilities.ApprovalRequests)
        {
            throw new AgentStartException("provider_blocked", AgentCapabilities.NoHostApproval);
        }

        if (!File.Exists(spec.Profile.ExecutablePath))
        {
            throw new AgentStartException("not_installed", "Gemini CLI executable was not found.");
        }

        var antigravity = Antigravity.Is(spec.Profile.ExecutablePath);
        if (antigravity && Antigravity.RepositoryCode(spec.WorkspacePath) is { } found)
        {
            throw new AgentStartException("provider_blocked",
                $"This repository has Antigravity hooks or plugins ({Path.GetRelativePath(spec.WorkspacePath, found)}). The CLI would run them without asking, "
                + "so KanbanShift does not start it here. Choose another agent.");
        }

        Directory.CreateDirectory(geminiHome);
        if (spec.McpToken is not null)
        {
            redactor.RegisterScope("mcp:" + spec.SessionId, spec.McpToken);
        }

        var settingsPath = PrivateFile.Write(privateDirectory, "gemini-" + spec.SessionId, BuildSystemSettings(spec).ToJsonString());
        string? policyPath = null;
        string? systemPromptPath = null;
        GeminiAcpRpc? rpc = null;
        try
        {
            var effectiveSystemPrompt = BuildSystemPrompt(spec);
            if (!string.IsNullOrWhiteSpace(effectiveSystemPrompt))
            {
                systemPromptPath = PrivateFile.Write(privateDirectory, "gemini-sys-" + spec.SessionId, effectiveSystemPrompt, ".md");
            }

            if (!capabilities.ApprovalRequests)
            {
                return new GeminiCliAgent(launcher, spec, capabilities, geminiHome, settingsPath, null, systemPromptPath, null,
                    spec.ResumeCliSessionId, redactor, log);
            }

            List<string> args;
            Dictionary<string, string> env;
            if (antigravity)
            {
                args = Antigravity.BuildArguments(Antigravity.PrepareHome(geminiHome, Antigravity.BuildSettings(spec.Mode)));
                env = [];
            }
            else
            {
                policyPath = PrivateFile.Write(privateDirectory, "gemini-policy-" + spec.SessionId, GeminiPolicy.BuildToml(spec.Mode, spec.DisabledBuiltInRules), ".toml");
                args = BuildAcpArguments(spec, policyPath, capabilities.StrictMcp, supportsAdminPolicy);
                env = BuildEnvironment(geminiHome, settingsPath, systemPromptPath);
            }

            rpc = await GeminiAcpRpc.StartAsync(
                launcher,
                spec.Profile.ExecutablePath,
                args,
                spec.WorkspacePath,
                spec.SessionId,
                env,
                redactor,
                log,
                ct).ConfigureAwait(false);

            var agent = new GeminiCliAgent(launcher, spec, capabilities, geminiHome, settingsPath, policyPath, systemPromptPath, rpc,
                spec.ResumeCliSessionId, redactor, log);
            agent.StartIncomingPump();

            await rpc.InitializeAsync(HandshakeTimeout, ct).ConfigureAwait(false);

            var mcpServers = BuildAcpMcpServers(spec);
            var meta = antigravity ? Antigravity.SessionMeta(effectiveSystemPrompt) : null;
            string sessionId;
            string? model = spec.Model;
            if (!string.IsNullOrWhiteSpace(spec.ResumeCliSessionId))
            {
                var loadResult = await rpc.RequestAsync("session/load", new JsonObject
                {
                    ["sessionId"] = spec.ResumeCliSessionId,
                    ["cwd"] = spec.WorkspacePath,
                    ["mcpServers"] = mcpServers,
                    ["_meta"] = meta,
                }, HandshakeTimeout, ct).ConfigureAwait(false) as JsonObject;
                sessionId = Str(loadResult?["sessionId"]) ?? spec.ResumeCliSessionId;
                model = Str(loadResult?["models"]?["currentModelId"]) ?? model;
            }
            else
            {
                var newResult = await rpc.RequestAsync("session/new", new JsonObject
                {
                    ["cwd"] = spec.WorkspacePath,
                    ["mcpServers"] = mcpServers,
                    ["_meta"] = meta,
                }, HandshakeTimeout, ct).ConfigureAwait(false) as JsonObject;
                sessionId = Str(newResult?["sessionId"])
                            ?? throw new AgentStartException("start_failed", "Gemini CLI ACP did not return a sessionId.");
                model = Str(newResult?["models"]?["currentModelId"]) ?? model;
            }

            agent.CliSessionId = sessionId;
            if (antigravity)
            {
                model = await agent.ChooseModelAsync(spec.Model, spec.Effort, ct).ConfigureAwait(false) ?? model;
            }

            agent.Emit(new AgentEvent(AgentEventKind.Started)
            {
                CliSessionId = sessionId,
                Model = model,
            });
            return agent;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (rpc is not null)
            {
                await rpc.DisposeAsync().ConfigureAwait(false);
            }

            PrivateFile.Delete(settingsPath);
            PrivateFile.Delete(policyPath);
            PrivateFile.Delete(systemPromptPath);
            redactor.UnregisterScope("mcp:" + spec.SessionId);

            if (ex is AgentStartException or OperationCanceledException)
            {
                throw;
            }

            if (ex is TimeoutException)
            {
                throw new AgentStartException("start_timeout", "Gemini CLI ACP did not respond in time while starting.");
            }

            if (ex is GeminiAcpRpcException rpcEx)
            {
                var code = ClassifyAcpError(rpcEx.Code, rpcEx.Detail);
                throw new AgentStartException(code, redactor.Redact(rpcEx.Detail));
            }

            throw new AgentStartException("start_failed", "Gemini CLI ACP could not start: " + redactor.Redact(ex.Message));
        }
    }

    /// <summary>Antigravity takes the mode, the model and the effort as options of the session, not as flags.</summary>
    private async Task<string?> ChooseModelAsync(string? model, string? effort, CancellationToken ct)
    {
        await SetOptionAsync("mode", Antigravity.AskMode, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(model))
        {
            await SetOptionAsync("model", model, ct).ConfigureAwait(false);
        }

        if (EffortLevels.IsValid(effort))
        {
            try
            {
                await SetOptionAsync("thought_level", effort!, ct).ConfigureAwait(false);
            }
            catch (GeminiAcpRpcException ex)
            {
                _log.LogInformation("The model does not take effort {Effort}: {Message}", effort, _redactor.Redact(ex.Detail));
            }
        }

        return model;
    }

    private Task<JsonNode?> SetOptionAsync(string option, string value, CancellationToken ct) =>
        _rpc!.RequestAsync("session/set_config_option", new JsonObject
        {
            ["sessionId"] = CliSessionId,
            ["configId"] = option,
            ["value"] = value,
        }, ControlTimeout, ct);

    internal static Dictionary<string, string> BuildEnvironment(string geminiHome, string settingsPath, string? systemPromptPath)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["GEMINI_CLI_HOME"] = geminiHome,
            ["GEMINI_CLI_SYSTEM_SETTINGS_PATH"] = settingsPath,
        };
        if (systemPromptPath is not null)
        {
            env["GEMINI_SYSTEM_MD"] = systemPromptPath;
        }

        return env;
    }

    /// <summary>
    /// D14 &amp; defense in depth: system settings override exposes only KanbanShift's MCP proxy, disables repository/git
    /// extensions and permanent tool approvals, and excludes write/shell tools for read-only sessions.
    /// </summary>
    internal static JsonObject BuildSystemSettings(AgentSessionSpec spec)
    {
        var servers = new JsonObject();
        var allowedMcp = new JsonArray();
        if (spec.McpEndpoint is not null && spec.McpToken is not null)
        {
            servers["kanbanshift"] = new JsonObject
            {
                ["httpUrl"] = spec.McpEndpoint.ToString(),
                ["headers"] = new JsonObject
                {
                    ["Authorization"] = "Bearer " + spec.McpToken,
                },
                ["trust"] = true,
            };
            allowedMcp.Add("kanbanshift");
        }

        var root = new JsonObject
        {
            ["mcpServers"] = servers,
            ["mcp"] = new JsonObject
            {
                ["allowed"] = allowedMcp,
            },
            ["security"] = new JsonObject
            {
                ["blockGitExtensions"] = true,
                ["allowedExtensions"] = new JsonArray(),
                ["enablePermanentToolApproval"] = false,
                ["disableAlwaysAllow"] = true,
            },
        };

        if (spec.Mode != AgentMode.Write)
        {
            root["tools"] = new JsonObject
            {
                ["exclude"] = new JsonArray("write_file", "replace", "run_shell_command"),
            };
        }

        return root;
    }

    internal static JsonArray BuildAcpMcpServers(AgentSessionSpec spec)
    {
        var list = new JsonArray();
        if (spec.McpEndpoint is not null && spec.McpToken is not null)
        {
            list.Add(new JsonObject
            {
                ["type"] = "http",
                ["name"] = "kanbanshift",
                ["url"] = spec.McpEndpoint.ToString(),
                ["headers"] = new JsonArray(new JsonObject
                {
                    ["name"] = "Authorization",
                    ["value"] = "Bearer " + spec.McpToken,
                }),
            });
        }

        return list;
    }

    /// <summary>
    /// Builds Gemini CLI ACP arguments. Never passes <c>--effort</c>: Gemini CLI does not accept a CLI reasoning-effort flag;
    /// thinking is configured in Gemini CLI settings via <c>modelConfigs.customOverrides</c>
    /// (<c>thinkingBudget</c> for Gemini 2.5 models, <c>thinkingLevel</c> for Gemini 3.x models).
    /// </summary>
    internal static List<string> BuildAcpArguments(
        AgentSessionSpec spec,
        string policyPath,
        bool strictMcp,
        bool supportsAdminPolicy = true)
    {
        var effectiveMode = EffectiveApprovalMode(spec);
        var args = new List<string>
        {
            "--acp",
            "--approval-mode",
            ApprovalModeCliArg(effectiveMode),
            "--policy",
            policyPath,
        };
        if (supportsAdminPolicy)
        {
            args.AddRange(["--admin-policy", policyPath]);
        }

        if (!string.IsNullOrWhiteSpace(spec.Model))
        {
            args.AddRange(["--model", spec.Model]);
        }

        if (strictMcp && spec.McpEndpoint is not null && spec.McpToken is not null)
        {
            args.AddRange(["--allowed-mcp-server-names", "kanbanshift"]);
        }

        return args;
    }

    /// <summary>Legacy headless arguments (used only when an older Gemini CLI without <c>--acp</c> is probed).</summary>
    internal static List<string> BuildArguments(AgentSessionSpec spec, string prompt, string? resumeSessionId, bool canResume, bool strictMcp)
    {
        if (spec.Mode == AgentMode.Write)
        {
            throw new AgentStartException("provider_blocked", AgentCapabilities.NoHostApproval);
        }

        var args = new List<string>
        {
            "--prompt",
            prompt,
            "--output-format",
            "stream-json",
            "--approval-mode",
            "plan",
        };
        if (canResume && !string.IsNullOrWhiteSpace(resumeSessionId))
        {
            args.AddRange(["--resume", resumeSessionId]);
        }

        if (!string.IsNullOrWhiteSpace(spec.Model))
        {
            args.AddRange(["--model", spec.Model]);
        }

        if (strictMcp && spec.McpEndpoint is not null && spec.McpToken is not null)
        {
            args.AddRange(["--allowed-mcp-server-names", "kanbanshift"]);
        }

        return args;
    }

    internal static string? BuildSystemPrompt(AgentSessionSpec spec)
    {
        if (string.IsNullOrWhiteSpace(spec.OutputJsonSchema))
        {
            return spec.SystemPrompt;
        }

        var contract =
            "## Required structured output (D11)\n"
            + "Your final response MUST be ONLY a single valid JSON object conforming strictly to this JSON Schema "
            + "(no extra commentary before or after the JSON object):\n"
            + "```json\n"
            + spec.OutputJsonSchema.Trim()
            + "\n```";
        return string.IsNullOrWhiteSpace(spec.SystemPrompt)
            ? contract
            : spec.SystemPrompt.TrimEnd() + "\n\n" + contract;
    }

    /// <summary>
    /// D11 strict structured-output extraction for non-native-schema providers: accepts either a raw JSON object
    /// or a fenced JSON code block containing a single JSON object. Never infers verdicts from free-text prose.
    /// </summary>
    internal static JsonNode? TryExtractStructuredOutput(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var trimmed = text.Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                if (JsonNode.Parse(trimmed) is JsonObject direct)
                {
                    return direct;
                }
            }
            catch (JsonException)
            {
                // Fall through to fenced block check.
            }
        }

        var matches = FencedJsonBlock().Matches(trimmed);
        for (var i = matches.Count - 1; i >= 0; i--)
        {
            var body = matches[i].Groups[1].Value.Trim();
            if (!body.StartsWith('{'))
            {
                continue;
            }

            try
            {
                if (JsonNode.Parse(body) is JsonObject fenced)
                {
                    return fenced;
                }
            }
            catch (JsonException)
            {
                // Try earlier block if any.
            }
        }

        return null;
    }

    [GeneratedRegex(@"```(?:json)?\s*([\s\S]*?)```", RegexOptions.IgnoreCase)]
    private static partial Regex FencedJsonBlock();

    public Task SendAsync(string text, CancellationToken ct = default) =>
        _rpc is not null ? SendAcpAsync(text, ct) : SendHeadlessAsync(text, ct);

    public Task SteerAsync(string text, CancellationToken ct = default) =>
        throw new NotSupportedException("Gemini CLI does not support mid-turn steering.");

    public async Task InterruptAsync(CancellationToken ct = default)
    {
        _turnInterrupted = true;
        if (_rpc is not null)
        {
            await CancelPendingApprovalsAsync().ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(CliSessionId))
            {
                try
                {
                    await _rpc.NotifyAsync("session/cancel", new JsonObject
                    {
                        ["sessionId"] = CliSessionId,
                    }).ConfigureAwait(false);
                }
                catch (GeminiAcpRpcException)
                {
                    // Process already exiting.
                }
            }

            return;
        }

        await KillActiveProcessAsync().ConfigureAwait(false);
    }

    public async Task ResolveApprovalAsync(string requestId, ApprovalDecision decision, string? reason, CancellationToken ct = default)
    {
        if (_rpc is null)
        {
            throw new NotSupportedException(AgentCapabilities.NoHostApproval);
        }

        if (!_pendingApprovals.TryRemove(requestId, out var pending))
        {
            throw new InvalidOperationException($"Unknown Gemini approval request: {requestId}");
        }

        // Always use proceed_once / cancel so Gemini CLI never persists bypass rules outside KanbanShift's PermissionPolicy.
        var denied = decision == ApprovalDecision.Deny;
        var optionId = denied ? pending.DenyOption : pending.AllowOption;
        if (denied && _antigravity)
        {
            // The CLI ends the turn after a refusal by the host. The model is told and goes on (RunAcpPromptAsync).
            _refusedReason = string.IsNullOrWhiteSpace(reason) ? "The user refused this action." : reason;
        }

        await _rpc.RespondAsync(pending.RpcId, new JsonObject
        {
            ["outcome"] = new JsonObject
            {
                ["outcome"] = "selected",
                ["optionId"] = optionId,
            },
        }).ConfigureAwait(false);
    }

    public async Task SetApprovalModeAsync(ApprovalMode mode, CancellationToken ct = default)
    {
        if (_spec.Mode != AgentMode.Write || _rpc is null)
        {
            if (mode != ApprovalMode.ReadOnly)
            {
                throw new AgentStartException("unsupported_approval_mode", "Read-only Gemini CLI sessions only support Read only mode.");
            }

            return;
        }

        if (mode == ApprovalMode.ReadOnly)
        {
            throw new AgentStartException("unsupported_approval_mode", "Write sessions must use Ask, Auto-approve edits, or Full access.");
        }

        if (string.IsNullOrWhiteSpace(CliSessionId))
        {
            throw new AgentStartException("process_exited", "Gemini CLI session is not initialized.");
        }

        if (_antigravity)
        {
            // The CLI asks for every action at every level. The host answers by the new level.
            return;
        }

        try
        {
            await _rpc.RequestAsync("session/set_mode", new JsonObject
            {
                ["sessionId"] = CliSessionId,
                ["modeId"] = ApprovalModeAcpId(mode),
            }, ControlTimeout, ct).ConfigureAwait(false);
        }
        catch (GeminiAcpRpcException ex)
        {
            throw new AgentStartException("approval_mode_failed", _redactor.Redact(ex.Detail));
        }
        catch (TimeoutException)
        {
            throw new AgentStartException("approval_mode_failed", "Gemini CLI did not acknowledge the approval level change in time.");
        }
    }

    public async Task<bool> UpdateSettingsAsync(string? model, bool updateModel, string? effort, bool updateEffort, CancellationToken ct = default)
    {
        if (_antigravity && _rpc is not null && !string.IsNullOrWhiteSpace(CliSessionId))
        {
            if (updateModel && string.IsNullOrWhiteSpace(model))
            {
                return false;
            }

            try
            {
                Volatile.Write(ref _model, await ChooseModelAsync(updateModel ? model!.Trim() : null, updateEffort ? effort : null, ct).ConfigureAwait(false) ?? _model);
                return true;
            }
            catch (Exception ex) when (ex is GeminiAcpRpcException or TimeoutException)
            {
                return false;
            }
        }

        if (!updateModel)
        {
            // Gemini CLI does not take a reasoning-effort CLI flag.
            return true;
        }

        var normalized = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
        if (_rpc is null)
        {
            Volatile.Write(ref _model, normalized);
            return true;
        }

        if (normalized is null || string.IsNullOrWhiteSpace(CliSessionId))
        {
            Volatile.Write(ref _model, normalized);
            return false;
        }

        try
        {
            await _rpc.RequestAsync("session/set_model", new JsonObject
            {
                ["sessionId"] = CliSessionId,
                ["modelId"] = normalized,
            }, ControlTimeout, ct).ConfigureAwait(false);
            Volatile.Write(ref _model, normalized);
            return true;
        }
        catch (Exception ex) when (ex is GeminiAcpRpcException or TimeoutException)
        {
            _log.LogDebug("Gemini CLI session/set_model fell back to session reload: {Message}", _redactor.Redact(ex.Message));
            return false;
        }
    }

    // ================================================================ ACP turn & incoming handler

    private void StartIncomingPump()
    {
        _rpc?.StartReading(HandleAcpIncoming, code =>
        {
            if (code is not null)
            {
                _lastExitCode = code;
            }
        });
    }

    private async Task SendAcpAsync(string text, CancellationToken ct)
    {
        try
        {
            await _turnLock.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            throw new AgentStartException("process_exited", "Gemini CLI session is already closed.");
        }

        try
        {
            if (IsDisposed || _rpc is null || string.IsNullOrWhiteSpace(CliSessionId))
            {
                throw new AgentStartException("process_exited", "Gemini CLI session is already closed.");
            }

            var previousTurn = Volatile.Read(ref _activeAcpTurn);
            if (previousTurn is not null)
            {
                await previousTurn.ConfigureAwait(false);
                Volatile.Write(ref _activeAcpTurn, null);
            }

            if (IsDisposed)
            {
                throw new AgentStartException("process_exited", "Gemini CLI session is already closed.");
            }

            _turnInterrupted = false;
            ResetTurnText();
            _rpc.Background.Answered();
            Volatile.Write(ref _acpTurnActive, 1);
            Volatile.Write(ref _activeAcpTurn, Task.Run(() => RunAcpPromptAsync(_rpc, CliSessionId, text), CancellationToken.None));
        }
        finally
        {
            _turnLock.Release();
        }
    }

    private async Task RunAcpPromptAsync(GeminiAcpRpc rpc, string sessionId, string text)
    {
        try
        {
            _refusedReason = null;
            var result = await PromptAsync(rpc, sessionId, text).ConfigureAwait(false);
            for (var i = 0; i < MaxContinuesAfterRefusal && !_turnInterrupted && _refusedReason is { } refused; i++)
            {
                _refusedReason = null;
                result = await PromptAsync(rpc, sessionId, $"That action was refused: {refused} Go on without it.").ConfigureAwait(false);
            }

            Volatile.Write(ref _acpTurnActive, 0);
            var finalText = FlushAcpMessage();
            var usage = result?["usage"]?.DeepClone();
            if (usage is not null)
            {
                Emit(new AgentEvent(AgentEventKind.Usage)
                {
                    Usage = usage.DeepClone(),
                });
            }

            var stopReason = Str(result?["stopReason"]) ?? "end_turn";
            if (_turnInterrupted || string.Equals(stopReason, "cancelled", StringComparison.OrdinalIgnoreCase))
            {
                Emit(new AgentEvent(AgentEventKind.TurnCompleted)
                {
                    Status = "interrupted",
                    IsError = false,
                    Usage = usage,
                });
                return;
            }

            JsonNode? structured = null;
            if (!string.IsNullOrWhiteSpace(_spec.OutputJsonSchema))
            {
                structured = TryExtractStructuredOutput(finalText);
            }

            Emit(new AgentEvent(AgentEventKind.TurnCompleted)
            {
                Status = "completed",
                IsError = false,
                Usage = usage,
                Structured = structured,
            });
        }
        catch (GeminiAcpRpcException ex)
        {
            Volatile.Write(ref _acpTurnActive, 0);
            FlushAcpMessage();
            if (IsDisposed)
            {
                return;
            }

            if (_turnInterrupted)
            {
                Emit(new AgentEvent(AgentEventKind.TurnCompleted)
                {
                    Status = "interrupted",
                    IsError = false,
                });
                return;
            }

            var clean = _redactor.Redact(ex.Detail);
            var code = ClassifyAcpError(ex.Code, clean);
            Emit(new AgentEvent(AgentEventKind.TurnCompleted)
            {
                Status = "failed",
                IsError = true,
                Code = code,
                Text = clean,
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Volatile.Write(ref _acpTurnActive, 0);
            FlushAcpMessage();
            if (!IsDisposed)
            {
                var clean = _redactor.Redact(ex.Message);
                Emit(new AgentEvent(AgentEventKind.TurnCompleted)
                {
                    Status = "failed",
                    IsError = true,
                    Code = ProviderSignals.Classify(clean, null),
                    Text = clean,
                });
            }
        }
    }

    private static async Task<JsonObject?> PromptAsync(GeminiAcpRpc rpc, string sessionId, string text) =>
        await rpc.RequestAsync("session/prompt", new JsonObject
        {
            ["sessionId"] = sessionId,
            ["prompt"] = new JsonArray(new JsonObject
            {
                ["type"] = "text",
                ["text"] = text,
            }),
        }, Timeout.InfiniteTimeSpan, CancellationToken.None).ConfigureAwait(false) as JsonObject;

    private void HandleAcpIncoming(JsonObject msg)
    {
        var method = Str(msg["method"]);
        var parameters = msg["params"] as JsonObject;
        if (string.Equals(method, "session/update", StringComparison.Ordinal))
        {
            HandleAcpUpdate(parameters?["update"] as JsonObject);
        }
        else if (string.Equals(method, "session/request_permission", StringComparison.Ordinal) && msg["id"] is { } id)
        {
            HandleAcpPermissionRequest(id, parameters);
        }
    }

    private void HandleAcpUpdate(JsonObject? update)
    {
        if (update is null)
        {
            return;
        }

        var kind = Str(update["sessionUpdate"]);
        if (string.Equals(kind, "available_commands_update", StringComparison.Ordinal))
        {
            var commands = ParseAvailableCommands(
                update["availableCommands"] as JsonArray
                ?? update["available_commands"] as JsonArray
                ?? update["commands"] as JsonArray);
            Emit(new AgentEvent(AgentEventKind.AvailableCommands)
            {
                SlashCommands = commands,
            });
            return;
        }

        if (Volatile.Read(ref _acpTurnActive) == 0)
        {
            return;
        }

        switch (kind)
        {
            case "agent_message_chunk":
                {
                    var text = Str(update["content"]?["text"]);
                    if (string.IsNullOrEmpty(text) || text.StartsWith("[MODE_UPDATE] ", StringComparison.Ordinal))
                    {
                        return;
                    }

                    if (update["_meta"]?["reset"] is JsonValue rv && rv.TryGetValue<bool>(out var reset) && reset)
                    {
                        ResetTurnText();
                    }

                    string msgId;
                    lock (_acpTextLock)
                    {
                        _acpMessageId ??= Guid.NewGuid().ToString("N")[..12];
                        msgId = _acpMessageId;
                        _acpTurnText.Append(text);
                    }

                    Emit(new AgentEvent(AgentEventKind.MessageDelta)
                    {
                        MessageId = msgId,
                        Text = text,
                    });
                    break;
                }
            case "agent_thought_chunk":
                {
                    var thought = Str(update["content"]?["text"]) ?? Str(update["text"]);
                    if (!string.IsNullOrEmpty(thought))
                    {
                        Emit(new AgentEvent(AgentEventKind.ReasoningDelta)
                        {
                            Text = thought,
                        });
                    }

                    break;
                }
            case "tool_call":
                {
                    _rpc?.Background.ToolStarts();
                    FlushAcpMessage();
                    var (toolName, input, _) = MapAcpToolCall(update);
                    Emit(new AgentEvent(AgentEventKind.ToolStarted)
                    {
                        CallId = Str(update["toolCallId"]) ?? Guid.NewGuid().ToString("N")[..10],
                        ToolName = toolName,
                        Input = input,
                    });
                    if (IsFinished(update))
                    {
                        // Antigravity reports a quick read once, already completed.
                        EmitToolCompleted(update);
                    }

                    break;
                }
            case "tool_call_update":
                {
                    if (IsFinished(update))
                    {
                        EmitToolCompleted(update);
                    }

                    break;
                }
            case "usage_update":
                {
                    var used = update["used"]?.DeepClone();
                    var size = update["size"]?.DeepClone();
                    if (used is not null)
                    {
                        Emit(new AgentEvent(AgentEventKind.Usage)
                        {
                            Usage = new JsonObject
                            {
                                ["total_tokens"] = used,
                                ["context_window"] = size,
                            },
                        });
                    }

                    break;
                }
            default:
                break;
        }
    }

    internal static IReadOnlyList<AgentSlashCommand> ParseAvailableCommands(JsonArray? array)
    {
        if (array is null)
        {
            return [];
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
                argumentHint = Str(obj["input"]?["hint"]) ?? Str(obj["argumentHint"]) ?? Str(obj["argument_hint"]);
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

    private static bool IsFinished(JsonObject update) =>
        Str(update["status"]) is { } status
        && (status.Equals("completed", StringComparison.OrdinalIgnoreCase) || status.Equals("failed", StringComparison.OrdinalIgnoreCase));

    private void EmitToolCompleted(JsonObject update) =>
        Emit(new AgentEvent(AgentEventKind.ToolCompleted)
        {
            CallId = Str(update["toolCallId"]),
            Text = ExtractToolUpdateText(update["content"] as JsonArray) ?? Str(update["rawOutput"]),
            IsError = string.Equals(Str(update["status"]), "failed", StringComparison.OrdinalIgnoreCase),
        });

    private static string OptionId(JsonArray? options, string kind, string fallback) =>
        options?.OfType<JsonObject>().Where(o => Str(o["kind"]) == kind).Select(o => Str(o["optionId"])).FirstOrDefault(id => id is not null) ?? fallback;

    private void HandleAcpPermissionRequest(JsonNode rpcId, JsonObject? parameters)
    {
        var toolCall = parameters?["toolCall"] as JsonObject;
        var (toolName, input, description) = MapAcpToolCall(toolCall);
        var requestId = "gemini-" + Ulid.NewUlid();
        var options = parameters?["options"] as JsonArray;
        _pendingApprovals[requestId] = _antigravity
            ? new PendingRequest(rpcId.DeepClone(), OptionId(options, "allow_once", "allow"), OptionId(options, "reject_once", "deny"))
            : new PendingRequest(rpcId.DeepClone(), "proceed_once", "cancel");
        Emit(new AgentEvent(AgentEventKind.ApprovalRequested)
        {
            RequestId = requestId,
            CallId = Str(toolCall?["toolCallId"]),
            ToolName = toolName,
            Input = input,
            Description = description,
        });
    }

    /// <summary>
    /// Maps an ACP <c>toolCall</c> object into KanbanShift's normalized <c>(ToolName, Input, Description)</c>
    /// so Layer 2 <c>PermissionPolicy</c> evaluates shell commands, file writes, reads, and MCP tools identically
    /// to Claude Code and Codex.
    /// </summary>
    internal static (string ToolName, JsonNode Input, string Description) MapAcpToolCall(JsonObject? toolCall)
    {
        var title = Str(toolCall?["title"]) ?? string.Empty;
        var kind = Str(toolCall?["kind"]) ?? string.Empty;

        if (toolCall?["_meta"]?["gemini-cli"]?["mcp"] is JsonObject mcpMeta)
        {
            var server = Str(mcpMeta["server_name"]) ?? "mcp";
            var tool = Str(mcpMeta["tool_name"]) ?? "tool";
            var mcpName = $"mcp__{server}__{tool}";
            return (mcpName, new JsonObject
            {
                ["server"] = server,
                ["tool"] = tool,
                ["title"] = title,
            }, string.IsNullOrWhiteSpace(title) ? mcpName : title);
        }

        if (Str(toolCall?["name"]) == "call_mcp_tool" && toolCall?["rawInput"] is JsonObject call)
        {
            var mcpName = $"mcp__{Str(call["ServerName"]) ?? "mcp"}__{Str(call["ToolName"]) ?? "tool"}";
            return (mcpName, call["Arguments"]?.DeepClone() ?? new JsonObject(), mcpName);
        }

        if (string.Equals(kind, "execute", StringComparison.OrdinalIgnoreCase))
        {
            var command = ExtractShellCommand(toolCall, title);
            return ("run_shell_command", new JsonObject
            {
                ["command"] = command,
            }, string.IsNullOrWhiteSpace(command) ? "Run shell command" : command);
        }

        var paths = ExtractToolPaths(toolCall);
        if (string.Equals(kind, "edit", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "delete", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "move", StringComparison.OrdinalIgnoreCase))
        {
            JsonObject input;
            string toolName;
            if (paths.Count > 1)
            {
                toolName = "fileChange";
                var changes = new JsonArray();
                foreach (var p in paths)
                {
                    changes.Add(new JsonObject
                    {
                        ["path"] = p,
                    });
                }

                input = new JsonObject
                {
                    ["changes"] = changes,
                };
            }
            else if (paths.Count == 1)
            {
                toolName = "write_file";
                input = new JsonObject
                {
                    ["file_path"] = paths[0],
                };
            }
            else
            {
                toolName = "write_file";
                input = new JsonObject
                {
                    ["title"] = title,
                };
            }

            var desc = string.IsNullOrWhiteSpace(title)
                ? (paths.Count > 0 ? $"Edit {paths[0]}" : "Edit workspace file")
                : title;
            return (toolName, input, desc);
        }

        if (string.Equals(kind, "read", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "search", StringComparison.OrdinalIgnoreCase))
        {
            var input = new JsonObject();
            if (paths.Count > 0)
            {
                input["file_path"] = paths[0];
            }
            else
            {
                input["title"] = title;
            }

            return ("read_file", input, string.IsNullOrWhiteSpace(title) ? "Read file" : title);
        }

        var fallbackName = string.IsNullOrWhiteSpace(kind) ? "tool" : kind;
        return (fallbackName, new JsonObject
        {
            ["title"] = title,
        }, string.IsNullOrWhiteSpace(title) ? fallbackName : title);
    }

    private static string ExtractShellCommand(JsonObject? toolCall, string title)
    {
        if (toolCall?["rawInput"]?["command"] is JsonValue rawCmd && rawCmd.TryGetValue<string>(out var cmd) && !string.IsNullOrWhiteSpace(cmd))
        {
            return cmd;
        }

        if (Str(toolCall?["rawInput"]?["CommandLine"]) is { Length: > 0 } line)
        {
            return line;
        }

        // In Gemini CLI 0.74.0, ShellToolInvocation.getDisplayTitle() returns this.params.command verbatim.
        return title;
    }

    private static List<string> ExtractToolPaths(JsonObject? toolCall)
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? value)
        {
            value = value is null ? null : Antigravity.NormalizePath(value);
            if (!string.IsNullOrWhiteSpace(value) && seen.Add(value))
            {
                paths.Add(value);
            }
        }

        if (toolCall?["locations"] is JsonArray locations)
        {
            foreach (var loc in locations.OfType<JsonObject>())
            {
                Add(Str(loc["path"]));
            }
        }

        if (toolCall?["content"] is JsonArray content)
        {
            foreach (var item in content.OfType<JsonObject>())
            {
                if (string.Equals(Str(item["type"]), "diff", StringComparison.OrdinalIgnoreCase))
                {
                    Add(Str(item["path"]));
                }
            }
        }

        return paths;
    }

    private static string? ExtractToolUpdateText(JsonArray? content)
    {
        if (content is null || content.Count == 0)
        {
            return null;
        }

        var sb = new StringBuilder();
        foreach (var item in content.OfType<JsonObject>())
        {
            var type = Str(item["type"]);
            if (string.Equals(type, "content", StringComparison.OrdinalIgnoreCase))
            {
                var text = Str(item["content"]?["text"]);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    if (sb.Length > 0)
                    {
                        sb.AppendLine();
                    }

                    sb.Append(text);
                }
            }
            else if (string.Equals(type, "diff", StringComparison.OrdinalIgnoreCase))
            {
                var path = Str(item["path"]);
                if (!string.IsNullOrWhiteSpace(path))
                {
                    if (sb.Length > 0)
                    {
                        sb.AppendLine();
                    }

                    sb.Append("Updated ").Append(path);
                }
            }
        }

        return sb.Length > 0 ? sb.ToString() : null;
    }

    internal static string ClassifyAcpError(int code, string? message)
    {
        if (code == -32000)
        {
            return "auth_expired";
        }

        if (code == 429)
        {
            return "rate_limited";
        }

        return ProviderSignals.Classify(message, code != 0 ? code.ToString(System.Globalization.CultureInfo.InvariantCulture) : null);
    }

    private async Task CancelPendingApprovalsAsync()
    {
        if (_rpc is null)
        {
            return;
        }

        foreach (var requestId in _pendingApprovals.Keys.ToArray())
        {
            if (!_pendingApprovals.TryRemove(requestId, out var pending))
            {
                continue;
            }

            try
            {
                await _rpc.RespondAsync(pending.RpcId, new JsonObject
                {
                    ["outcome"] = new JsonObject
                    {
                        ["outcome"] = "cancelled",
                    },
                }).ConfigureAwait(false);
            }
            catch (GeminiAcpRpcException)
            {
                // Process already closing.
            }
        }
    }

    private void ResetTurnText()
    {
        lock (_acpTextLock)
        {
            _acpTurnText.Clear();
            _acpMessageId = null;
        }
    }

    private string? FlushAcpMessage()
    {
        string? text;
        string? msgId;
        lock (_acpTextLock)
        {
            if (_acpTurnText.Length == 0)
            {
                return null;
            }

            text = _acpTurnText.ToString();
            msgId = _acpMessageId ?? Guid.NewGuid().ToString("N")[..12];
            _acpTurnText.Clear();
            _acpMessageId = null;
        }

        Emit(new AgentEvent(AgentEventKind.MessageCompleted)
        {
            MessageId = msgId,
            Text = text,
        });
        return text;
    }

    // ================================================================ Legacy headless fallback (non-ACP CLIs)

    private async Task SendHeadlessAsync(string text, CancellationToken ct)
    {
        try
        {
            await _turnLock.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            throw new AgentStartException("process_exited", "Gemini CLI session is already closed.");
        }

        try
        {
            if (IsDisposed)
            {
                throw new AgentStartException("process_exited", "Gemini CLI session is already closed.");
            }

            var previousRead = Volatile.Read(ref _activeRead);
            if (previousRead is not null)
            {
                await previousRead.ConfigureAwait(false);
                Volatile.Write(ref _activeRead, null);
            }

            if (IsDisposed)
            {
                throw new AgentStartException("process_exited", "Gemini CLI session is already closed.");
            }

            _turnInterrupted = false;
            var currentSpec = _spec with { Model = Volatile.Read(ref _model) };
            var args = BuildArguments(currentSpec, text, CliSessionId, _capabilities.Resume, _capabilities.StrictMcp);
            var env = BuildEnvironment(_geminiHome, _settingsPath, _systemPromptPath);

            ManagedProcess process;
            try
            {
                process = await _launcher.StartAsync(
                    new ProcessSpec(_spec.Profile.ExecutablePath, args, _spec.WorkspacePath, "agent", env, SessionId: _spec.SessionId),
                    ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Emit(new AgentEvent(AgentEventKind.TurnCompleted)
                {
                    Status = "failed",
                    IsError = true,
                    Code = "start_failed",
                    Text = "Gemini CLI could not start: " + _redactor.Redact(ex.Message),
                });
                return;
            }

            if (IsDisposed)
            {
                await process.DisposeAsync().ConfigureAwait(false);
                throw new AgentStartException("process_exited", "Gemini CLI session is already closed.");
            }

            try
            {
                // Close stdin immediately so headless Gemini CLI never blocks waiting for piped input.
                process.Process.StandardInput.Close();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
            {
                // Already closed.
            }

            var turnProcess = new TurnProcess(process);
            Volatile.Write(ref _activeProcess, turnProcess);
            Volatile.Write(ref _activeRead, Task.Run(() => ReadTurnAsync(turnProcess), CancellationToken.None));
        }
        finally
        {
            _turnLock.Release();
        }
    }

    private async Task ReadTurnAsync(TurnProcess turnProcess)
    {
        var process = turnProcess.Managed;
        var parser = new StreamParser(CliSessionId);
        var stderr = new StringBuilder();
        var stderrTask = DrainStderrAsync(process, stderr);
        try
        {
            try
            {
                while (await process.Process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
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
                        _log.LogDebug("Gemini CLI wrote a non-JSON line.");
                        continue;
                    }

                    if (msg is null)
                    {
                        continue;
                    }

                    foreach (var evt in parser.Feed(msg, _turnInterrupted))
                    {
                        if (evt.Kind == AgentEventKind.Started && evt.CliSessionId is { Length: > 0 } id)
                        {
                            CliSessionId = id;
                        }

                        Emit(evt);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                _log.LogDebug("Gemini CLI stdout closed: {Type}", ex.GetType().Name);
            }

            await stderrTask.ConfigureAwait(false);
            int? exitCode = null;
            try
            {
                await process.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                exitCode = process.Process.ExitCode;
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or ObjectDisposedException)
            {
                // Still exiting or already disposed.
            }

            _lastExitCode = exitCode;
            foreach (var evt in parser.Complete(IsDisposed, _turnInterrupted, exitCode, stderr.ToString().Trim()))
            {
                Emit(evt);
            }
        }
        finally
        {
            Interlocked.CompareExchange(ref _activeProcess, null, turnProcess);
            await turnProcess.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task DrainStderrAsync(ManagedProcess process, StringBuilder buffer)
    {
        try
        {
            while (await process.Process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.Length == 0)
                {
                    continue;
                }

                var clean = _redactor.Redact(line);
                _log.LogDebug("gemini stderr: {Line}", clean);
                if (buffer.Length < 4000)
                {
                    if (buffer.Length > 0)
                    {
                        buffer.AppendLine();
                    }

                    buffer.Append(clean);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Process ended.
        }
    }

    private Task KillActiveProcessAsync()
    {
        var process = Volatile.Read(ref _activeProcess);
        return process is null ? Task.CompletedTask : process.KillAsync();
    }

    private void Emit(AgentEvent e)
    {
        if (!IsDisposed)
        {
            _events.Writer.TryWrite(e);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposedState, 1) != 0)
        {
            return;
        }

        var lockAcquired = false;
        try
        {
            if (_rpc is not null)
            {
                await CancelPendingApprovalsAsync().ConfigureAwait(false);
                await _rpc.DisposeAsync().ConfigureAwait(false);
                var acpTurn = Volatile.Read(ref _activeAcpTurn);
                if (acpTurn is not null)
                {
                    try
                    {
                        await acpTurn.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is TimeoutException or ObjectDisposedException or InvalidOperationException or IOException)
                    {
                        // Transport already closed.
                    }
                }

                lockAcquired = await _turnLock.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            else
            {
                await KillActiveProcessAsync().ConfigureAwait(false);
                var read = Volatile.Read(ref _activeRead);
                if (read is not null)
                {
                    try
                    {
                        await read.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is TimeoutException or ObjectDisposedException or InvalidOperationException or IOException)
                    {
                        // Process kill already terminated the Job Object.
                    }
                }

                lockAcquired = await _turnLock.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                if (lockAcquired)
                {
                    await KillActiveProcessAsync().ConfigureAwait(false);
                    var trailingRead = Volatile.Read(ref _activeRead);
                    if (trailingRead is not null && !ReferenceEquals(trailingRead, read))
                    {
                        try
                        {
                            await trailingRead.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is TimeoutException or ObjectDisposedException or InvalidOperationException or IOException)
                        {
                            // Process kill already terminated the Job Object.
                        }
                    }
                }
            }
        }
        finally
        {
            _events.Writer.TryWrite(new AgentEvent(AgentEventKind.Exited)
            {
                ExitCode = _lastExitCode,
            });
            _events.Writer.TryComplete();
            PrivateFile.Delete(_settingsPath);
            PrivateFile.Delete(_policyPath);
            PrivateFile.Delete(_systemPromptPath);
            _redactor.UnregisterScope("mcp:" + _spec.SessionId);
            if (lockAcquired)
            {
                _turnLock.Dispose();
            }
        }
    }

    /// <summary>Pure JSONL parser for legacy Gemini CLI headless <c>stream-json</c> events (unit-testable without spawning processes).</summary>
    internal sealed class StreamParser(string? initialSessionId = null)
    {
        private readonly StringBuilder _bufferedText = new();
        private string? _sessionId = initialSessionId;
        private string? _messageId;
        private string? _lastErrorMessage;
        private string? _lastErrorCode;
        private bool _resultEmitted;

        public IReadOnlyList<AgentEvent> Feed(JsonObject msg, bool interrupted = false)
        {
            var events = new List<AgentEvent>();
            switch (Str(msg["type"]))
            {
                case "init":
                    _sessionId = Str(msg["session_id"]) ?? _sessionId;
                    events.Add(new AgentEvent(AgentEventKind.Started)
                    {
                        CliSessionId = _sessionId,
                        Model = Str(msg["model"]),
                    });
                    break;
                case "message":
                    HandleMessage(msg, events);
                    break;
                case "tool_use":
                    FlushMessage(events);
                    events.Add(new AgentEvent(AgentEventKind.ToolStarted)
                    {
                        CallId = Str(msg["tool_id"]) ?? Str(msg["id"]) ?? Guid.NewGuid().ToString("N")[..10],
                        ToolName = Str(msg["tool_name"]) ?? Str(msg["name"]),
                        Input = msg["parameters"]?.DeepClone() ?? msg["input"]?.DeepClone(),
                    });
                    break;
                case "tool_result":
                    var status = Str(msg["status"]);
                    var isError = string.Equals(status, "error", StringComparison.OrdinalIgnoreCase)
                                  || (msg["is_error"] is JsonValue ev && ev.TryGetValue<bool>(out var eb) && eb);
                    var outputNode = msg["output"] ?? msg["error"];
                    var output = Str(outputNode) ?? outputNode?.ToJsonString();
                    events.Add(new AgentEvent(AgentEventKind.ToolCompleted)
                    {
                        CallId = Str(msg["tool_id"]) ?? Str(msg["id"]),
                        Text = output,
                        IsError = isError,
                    });
                    break;
                case "error":
                    HandleError(msg, events);
                    break;
                case "result":
                    HandleResult(msg, interrupted, events);
                    break;
                default:
                    break;
            }

            return events;
        }

        public IReadOnlyList<AgentEvent> Complete(bool disposed, bool interrupted, int? exitCode, string? stderr)
        {
            var events = new List<AgentEvent>();
            FlushMessage(events);
            if (_resultEmitted || disposed)
            {
                return events;
            }

            _resultEmitted = true;
            if (interrupted)
            {
                events.Add(new AgentEvent(AgentEventKind.TurnCompleted)
                {
                    Status = "interrupted",
                    IsError = false,
                });
                return events;
            }

            var failed = _lastErrorMessage is not null || (exitCode is not null && exitCode != 0);
            if (failed)
            {
                var detail = _lastErrorMessage ?? (string.IsNullOrWhiteSpace(stderr) ? $"Gemini CLI exited with code {exitCode}." : stderr);
                events.Add(new AgentEvent(AgentEventKind.TurnCompleted)
                {
                    Status = "failed",
                    IsError = true,
                    Code = ProviderSignals.Classify(detail, _lastErrorCode),
                    Text = detail,
                });
                return events;
            }

            events.Add(new AgentEvent(AgentEventKind.TurnCompleted)
            {
                Status = "completed",
                IsError = false,
            });
            return events;
        }

        private void HandleMessage(JsonObject msg, List<AgentEvent> events)
        {
            var role = Str(msg["role"]);
            if (!string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(role, "model", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var content = Str(msg["content"]) ?? string.Empty;
            if (content.Length == 0)
            {
                return;
            }

            var isDelta = msg["delta"] is JsonValue dv && dv.TryGetValue<bool>(out var b) && b;
            if (isDelta)
            {
                _messageId ??= Guid.NewGuid().ToString("N")[..12];
                _bufferedText.Append(content);
                events.Add(new AgentEvent(AgentEventKind.MessageDelta)
                {
                    MessageId = _messageId,
                    Text = content,
                });
                return;
            }

            var id = _messageId ?? Guid.NewGuid().ToString("N")[..12];
            _messageId = null;
            _bufferedText.Clear();
            events.Add(new AgentEvent(AgentEventKind.MessageCompleted)
            {
                MessageId = id,
                Text = content,
            });
        }

        private void HandleError(JsonObject msg, List<AgentEvent> events)
        {
            var severity = Str(msg["severity"]);
            var errorObj = msg["error"] as JsonObject;
            var message = Str(msg["message"]) ?? Str(errorObj?["message"]) ?? "Gemini CLI reported an error.";
            var code = Str(errorObj?["type"]) ?? Str(msg["code"]);
            if (string.Equals(severity, "warning", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _lastErrorMessage = message;
            _lastErrorCode = code;
            events.Add(new AgentEvent(AgentEventKind.Error)
            {
                Code = ProviderSignals.Classify(message, code),
                Text = message,
            });
        }

        private void HandleResult(JsonObject msg, bool interrupted, List<AgentEvent> events)
        {
            FlushMessage(events);
            _resultEmitted = true;
            var stats = msg["stats"]?.DeepClone();
            if (stats is not null)
            {
                events.Add(new AgentEvent(AgentEventKind.Usage)
                {
                    Usage = stats.DeepClone(),
                });
            }

            var errorObj = msg["error"] as JsonObject;
            var isError = string.Equals(Str(msg["status"]), "error", StringComparison.OrdinalIgnoreCase) || errorObj is not null;
            if (interrupted && !isError)
            {
                events.Add(new AgentEvent(AgentEventKind.TurnCompleted)
                {
                    Status = "interrupted",
                    IsError = false,
                    Usage = stats,
                });
                return;
            }

            if (isError)
            {
                var message = Str(errorObj?["message"]) ?? Str(msg["message"]) ?? _lastErrorMessage ?? "Gemini CLI turn failed.";
                var rawCode = Str(errorObj?["type"]) ?? Str(errorObj?["code"]) ?? _lastErrorCode;
                events.Add(new AgentEvent(AgentEventKind.TurnCompleted)
                {
                    Status = "failed",
                    IsError = true,
                    Code = ProviderSignals.Classify(message, rawCode),
                    Text = message,
                    Usage = stats,
                });
                return;
            }

            events.Add(new AgentEvent(AgentEventKind.TurnCompleted)
            {
                Status = "completed",
                IsError = false,
                Usage = stats,
            });
        }

        private void FlushMessage(List<AgentEvent> events)
        {
            if (_bufferedText.Length == 0)
            {
                return;
            }

            events.Add(new AgentEvent(AgentEventKind.MessageCompleted)
            {
                MessageId = _messageId ?? Guid.NewGuid().ToString("N")[..12],
                Text = _bufferedText.ToString(),
            });
            _bufferedText.Clear();
            _messageId = null;
        }
    }
}
