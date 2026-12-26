using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Modules.Providers.Codex;
using KanbanShift.Modules.Providers.Contracts;
using Microsoft.Extensions.Logging;
using static KanbanShift.Modules.Providers.Agents.AgentJson;

namespace KanbanShift.Modules.Providers.Agents;

/// <summary>
/// Codex over <c>codex app-server</c> JSON-RPC (PoC-Codex): isolated CODEX_HOME, sandbox readiness checked before every
/// session (F7: an unconfigured sandbox fails open), real steering with <c>turn/steer</c>.
/// </summary>
internal sealed class CodexAgent : IAgentSession
{
    public static readonly AgentCapabilities Caps = new(SteeringMode.Inject, Resume: true, Interrupt: true, NativeStructuredOutput: true,
        ApprovalRequests: true)
    {
        Fork = true,
    };

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

    private readonly CodexRpc _rpc;
    private readonly AgentSessionSpec _spec;
    private readonly ILogger _log;
    private readonly Channel<AgentEvent> _events = Channel.CreateUnbounded<AgentEvent>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Dictionary<string, JsonNode> _approvalIds = [];
    private readonly Dictionary<string, JsonNode?> _fileChanges = [];
    private readonly Lock _settingsLock = new();
    private int _approvalMode;
    private string? _model;
    private string? _effort;
    private bool _hasModelOverride;
    private bool _hasEffortOverride;
    private string? _turnId;
    private JsonNode? _turnUsage;
    private string? _lastMessage;
    private JsonObject? _lastTurnError;
    private bool _turnRateLimitReached;
    private readonly ConcurrentDictionary<string, bool> _running = new(StringComparer.Ordinal);
    private volatile bool _sending;
    private volatile bool _ignoring;
    private bool _typedTurn;
    private int _reportedItems;

    private CodexAgent(CodexRpc rpc, AgentSessionSpec spec, string threadId, ILogger log)
    {
        _rpc = rpc;
        _spec = spec;
        _log = log;
        _approvalMode = (int)(spec.Mode == AgentMode.Write ? spec.ApprovalMode : ApprovalMode.ReadOnly);
        _model = spec.Model;
        _effort = spec.Effort;
        CliSessionId = threadId;
    }

    public AgentCapabilities Capabilities => Caps;

    public string? CliSessionId { get; }

    public ChannelReader<AgentEvent> Events => _events.Reader;

    /// <summary>A command goes on in the background after the turn. Its end is reported whenever it comes.</summary>
    public bool HasBackgroundWork => !_running.IsEmpty;

    public bool IsWorkingBeside(IReadOnlyCollection<string> waitingCalls) => _running.Keys.Any(call => !waitingCalls.Contains(call));

    internal string? TurnId => _turnId;

    /// <summary>How many finished messages and tools of the current turn were reported. Their ids change when Codex reads them again.</summary>
    internal int ReportedItems => Volatile.Read(ref _reportedItems);

    public static async Task<CodexAgent> StartAsync(ProcessLauncher launcher, AgentSessionSpec spec, string codexHome, ILogger log, CancellationToken ct,
        TimeSpan? startupTimeout = null)
    {
        // D15 Layer 1: ensure Starlark forbidden rules exist in $CODEX_HOME\rules\kanbanshift.rules before app-server starts.
        CodexRules.EnsureRulesFile(codexHome, spec.DisabledBuiltInRules);
        var initTimeout = startupTimeout ?? TimeSpan.FromSeconds(20);
        var rpcTimeout = startupTimeout ?? RequestTimeout;
        var rpc = await CodexRpc.StartAsync(launcher, spec.Profile.ExecutablePath, codexHome, spec.WorkspacePath, spec.SessionId, null, ct)
            .ConfigureAwait(false);
        return await OpenAsync(rpc, spec, log, initTimeout, rpcTimeout, ct).ConfigureAwait(false);
    }

    /// <summary>Starts or reopens the conversation on a running server. Closes <paramref name="rpc"/> when that fails.</summary>
    internal static async Task<CodexAgent> OpenAsync(CodexRpc rpc, AgentSessionSpec spec, ILogger log, TimeSpan initTimeout, TimeSpan rpcTimeout,
        CancellationToken ct)
    {
        var parameters = BuildThreadParams(spec);
        try
        {
            await rpc.InitializeAsync(initTimeout, ct).ConfigureAwait(false);
            var sandbox = await CodexSandbox.StatusAsync(rpc, rpcTimeout, ct).ConfigureAwait(false);
            if (sandbox != CodexSandbox.Ready)
            {
                throw new AgentStartException("sandbox_not_ready",
                    $"The Codex Windows sandbox is not ready ({sandbox ?? "unknown"}). Open Settings → Providers → Codex and refresh after setting it up.");
            }

            JsonNode? started;
            if (spec.ResumeCliSessionId is not null)
            {
                parameters["threadId"] = spec.ResumeCliSessionId;
                try
                {
                    started = await rpc.RequestAsync(spec.Fork ? "thread/fork" : "thread/resume", parameters, rpcTimeout, ct).ConfigureAwait(false);
                }
                catch (CodexRpcException ex) when (ex.Code != -1)
                {
                    throw new AgentStartException(ProviderSignals.ResumeNotFound, "Codex could not reopen the conversation: " + ex.Message);
                }
            }
            else
            {
                started = await rpc.RequestAsync("thread/start", parameters, rpcTimeout, ct).ConfigureAwait(false);
            }

            var threadId = started?["thread"]?["id"]?.GetValue<string>() ?? throw new AgentStartException("agent_error", "Codex did not return a thread id.");
            var agent = new CodexAgent(rpc, spec, threadId, log);
            _ = Task.Run(agent.ReadLoopAsync, CancellationToken.None);
            agent.Emit(new AgentEvent(AgentEventKind.Started)
            {
                CliSessionId = threadId,
                Model = started?["model"]?.GetValue<string>() ?? spec.Model,
            });
            return agent;
        }
        catch (CodexRpcException ex)
        {
            await rpc.DisposeAsync().ConfigureAwait(false);
            throw new AgentStartException("agent_error", "Codex could not start the session: " + ex.Message);
        }
        catch (TimeoutException)
        {
            await rpc.DisposeAsync().ConfigureAwait(false);
            throw new AgentStartException("start_timeout", "Codex did not respond in time while starting the session.");
        }
        catch
        {
            await rpc.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// D42: goes on with a conversation that the server kept open. What happened in the last turn since then is reported first.
    /// </summary>
    internal static async Task<CodexAgent> RejoinAsync(CodexRpc rpc, AgentSessionSpec spec, string threadId, string? turnId, int reportedItems, ILogger log,
        CancellationToken ct)
    {
        try
        {
            await rpc.InitializeAsync(ct).ConfigureAwait(false);
            var answer = await rpc.RequestAsync("thread/resume", new JsonObject
            {
                ["threadId"] = threadId,
            }, RequestTimeout, ct).ConfigureAwait(false);
            var agent = new CodexAgent(rpc, spec, threadId, log)
            {
                _turnId = turnId,
            };
            if (turnId is not null && answer?["thread"]?["turns"] is JsonArray turns
                && turns.OfType<JsonObject>().LastOrDefault(t => Str(t["id"]) == turnId) is { } turn)
            {
                agent.CatchUp(turn, reportedItems);
            }

            _ = Task.Run(agent.ReadLoopAsync, CancellationToken.None);
            return agent;
        }
        catch
        {
            await rpc.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void CatchUp(JsonObject turn, int reportedItems)
    {
        var finished = turn["items"] is JsonArray items
            ? items.OfType<JsonObject>().Where(i => IsReported(Str(i["type"])) && Str(i["status"]) != "inProgress").ToList()
            : [];
        _reportedItems = Math.Min(reportedItems, finished.Count);
        foreach (var item in finished.Skip(reportedItems))
        {
            if (Str(item["type"]) != "agentMessage")
            {
                Emit(new AgentEvent(AgentEventKind.ToolStarted)
                {
                    CallId = Str(item["id"]),
                    ToolName = Str(item["type"]),
                    Input = ItemInput(item),
                });
            }

            HandleItemCompleted(item);
        }

        if (Str(turn["status"]) != "inProgress")
        {
            HandleTurnCompleted(turn);
        }
    }

    private static bool IsReported(string? itemType) => itemType is "agentMessage" or "commandExecution" or "fileChange" or "mcpToolCall";

    internal static string CliApprovalPolicy(AgentMode mode, ApprovalMode approvalMode)
    {
        if (mode != AgentMode.Write)
        {
            return "never";
        }

        return approvalMode switch
        {
            ApprovalMode.Ask => "untrusted",
            ApprovalMode.AutoEdits => "untrusted",
            // Not "never": when the sandbox cannot run a command, Codex may only ask the host to run it outside, and the host answers (D15).
            ApprovalMode.FullAccess => "on-request",
            _ => throw new AgentStartException("unsupported_approval_mode", $"Approval mode '{approvalMode}' is not valid for a Codex write session."),
        };
    }

    /// <summary>
    /// Builds thread/start and thread/resume parameters. Always passes <c>approvalsReviewer: "user"</c> so Codex never
    /// routes approvals to a subagent, and never uses <c>danger-full-access</c>.
    /// </summary>
    internal static JsonObject BuildThreadParams(AgentSessionSpec spec)
    {
        var write = spec.Mode == AgentMode.Write;
        var approvalPolicy = CliApprovalPolicy(spec.Mode, spec.ApprovalMode);
        return new JsonObject
        {
            ["cwd"] = spec.WorkspacePath,
            ["model"] = spec.Model,
            ["sandbox"] = write ? "workspace-write" : "read-only",
            ["approvalPolicy"] = approvalPolicy,
            ["approvalsReviewer"] = "user",
            ["developerInstructions"] = spec.SystemPrompt,
            ["config"] = ThreadConfig(spec),
        };
    }

    internal static JsonObject BuildTurnStartParams(
        AgentSessionSpec spec,
        string? threadId,
        string text,
        ApprovalMode approvalMode,
        string? modelOverride = null,
        string? effortOverride = null,
        bool hasModelOverride = false,
        bool hasEffortOverride = false)
    {
        var write = spec.Mode == AgentMode.Write;
        var parameters = new JsonObject
        {
            ["threadId"] = threadId,
            ["input"] = Input(text),
            ["approvalPolicy"] = CliApprovalPolicy(spec.Mode, approvalMode),
            ["approvalsReviewer"] = "user",
            ["sandboxPolicy"] = new JsonObject
            {
                ["type"] = write ? "workspaceWrite" : "readOnly",
            },
        };
        if (!string.IsNullOrWhiteSpace(spec.OutputJsonSchema))
        {
            parameters["outputSchema"] = JsonNode.Parse(spec.OutputJsonSchema);
        }

        var effectiveModel = hasModelOverride ? modelOverride : spec.Model;
        if (!string.IsNullOrWhiteSpace(effectiveModel))
        {
            parameters["model"] = effectiveModel;
        }

        var effectiveEffort = hasEffortOverride ? effortOverride : spec.Effort;
        if (EffortLevels.IsValid(effectiveEffort))
        {
            parameters["effort"] = effectiveEffort;
        }

        // Without this Codex sends no thinking at all, so the user would see nothing until the first command or answer.
        parameters["summary"] = "auto";

        return parameters;
    }

    /// <summary>
    /// Config overrides of one thread. D14: the only MCP server is the KanbanShift proxy, authenticated with the session's bearer token.
    /// </summary>
    private static JsonObject ThreadConfig(AgentSessionSpec spec)
    {
        var servers = new JsonObject();
        if (spec.McpEndpoint is not null && spec.McpToken is not null)
        {
            servers["kanbanshift"] = new JsonObject
            {
                ["url"] = spec.McpEndpoint.ToString(),
                ["http_headers"] = new JsonObject
                {
                    ["Authorization"] = "Bearer " + spec.McpToken,
                },

                // The host's own server offers only what the session may use. Without this a read-only thread refuses every tool that
                // is not marked as read-only, because it may not ask anyone.
                ["default_tools_approval_mode"] = "approve",
            };
        }

        var config = new JsonObject
        {
            ["mcp_servers"] = servers,
        };
        if (spec.AutoCompactAtTokens is { } limit)
        {
            // https://developers.openai.com/codex/config-reference: "Token threshold that triggers automatic history compaction".
            config["model_auto_compact_token_limit"] = limit;
        }

        return config;
    }

    public async Task SendAsync(string text, CancellationToken ct = default)
    {
        var currentMode = (ApprovalMode)Volatile.Read(ref _approvalMode);
        string? modelOverride;
        string? effortOverride;
        bool hasModelOverride;
        bool hasEffortOverride;
        lock (_settingsLock)
        {
            modelOverride = _model;
            effortOverride = _effort;
            hasModelOverride = _hasModelOverride;
            hasEffortOverride = _hasEffortOverride;
        }

        var parameters = BuildTurnStartParams(_spec, CliSessionId, text, currentMode, modelOverride, effortOverride, hasModelOverride, hasEffortOverride);
        _sending = true;
        try
        {
            var result = await Call("turn/start", parameters, ct).ConfigureAwait(false);
            _turnId = result?["turn"]?["id"]?.GetValue<string>() ?? _turnId;
        }
        finally
        {
            _sending = false;
        }
    }

    /// <summary>D42: the turn runs already when it is reported, but the model has not answered yet.</summary>
    public async Task AnswerTurnAsync(string? refusal, CancellationToken ct = default)
    {
        if (refusal is null)
        {
            return;
        }

        _ignoring = true;
        await InterruptAsync(ct).ConfigureAwait(false);
    }

    public Task<bool> UpdateSettingsAsync(string? model, bool updateModel, string? effort, bool updateEffort, CancellationToken ct = default)
    {
        lock (_settingsLock)
        {
            if (updateModel)
            {
                _model = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
                _hasModelOverride = true;
            }

            if (updateEffort)
            {
                _effort = string.IsNullOrWhiteSpace(effort) ? null : effort.Trim();
                _hasEffortOverride = true;
            }
        }

        return Task.FromResult(true);
    }

    public Task SetApprovalModeAsync(ApprovalMode mode, CancellationToken ct = default)
    {
        if (_spec.Mode != AgentMode.Write)
        {
            throw new AgentStartException("read_only", "Read-only sessions cannot change approval mode.");
        }

        _ = CliApprovalPolicy(AgentMode.Write, mode);
        Volatile.Write(ref _approvalMode, (int)mode);
        return Task.CompletedTask;
    }

    public Task SteerAsync(string text, CancellationToken ct = default) =>
        Call("turn/steer", new JsonObject
        {
            ["threadId"] = CliSessionId,
            ["expectedTurnId"] = _turnId,
            ["input"] = Input(text),
        }, ct);

    public Task InterruptAsync(CancellationToken ct = default) =>
        Call("turn/interrupt", new JsonObject
        {
            ["threadId"] = CliSessionId,
            ["turnId"] = _turnId,
        }, ct);

    public async Task ResolveApprovalAsync(string requestId, ApprovalDecision decision, string? reason, CancellationToken ct = default)
    {
        JsonNode? id;
        lock (_approvalIds)
        {
            _approvalIds.Remove(requestId, out id);
        }

        if (id is null)
        {
            throw new AgentStartException("unknown_approval", "That approval request is no longer pending.");
        }

        try
        {
            await _rpc.RespondAsync(id, new JsonObject
            {
                ["decision"] = decision switch
                {
                    ApprovalDecision.Allow => "accept",
                    ApprovalDecision.AllowForSession => "acceptForSession",
                    _ => "decline",
                },
            }).ConfigureAwait(false);
        }
        catch (CodexRpcException ex)
        {
            throw new AgentStartException("process_exited", ex.Message);
        }
    }

    private async Task<JsonNode?> Call(string method, JsonObject parameters, CancellationToken ct)
    {
        try
        {
            return await _rpc.RequestAsync(method, parameters, RequestTimeout, ct).ConfigureAwait(false);
        }
        catch (CodexRpcException ex)
        {
            throw new AgentStartException(ex.Code == -1 ? "process_exited" : "agent_error", ex.Message);
        }
        catch (TimeoutException)
        {
            throw new AgentStartException("agent_error", $"Codex did not answer {method}.");
        }
    }

    private static JsonArray Input(string text) =>
        new(new JsonObject
        {
            ["type"] = "text",
            ["text"] = text,
        });

    private async Task ReadLoopAsync()
    {
        try
        {
            await foreach (var msg in _rpc.Incoming.ReadAllAsync().ConfigureAwait(false))
            {
                Handle(msg);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException)
        {
            _log.LogDebug("Codex event loop ended: {Type}", ex.GetType().Name);
        }

        Emit(new AgentEvent(AgentEventKind.Exited)
        {
            ExitCode = _rpc.ExitCode,
        });
        _events.Writer.TryComplete();
    }

    private void Handle(JsonObject msg)
    {
        var method = Str(msg["method"]);
        var p = msg["params"] as JsonObject;
        switch (method)
        {
            case "turn/started":
                _turnUsage = null;
                _lastTurnError = null;
                _turnRateLimitReached = false;
                _fileChanges.Clear();
                _reportedItems = 0;
                var started = Str(p?["turn"]?["id"]);
                _typedTurn = !_sending && started != _turnId;
                _turnId = started ?? _turnId;
                break;
            case "item/started" or "item/completed" when Str(p?["item"]?["type"]) == "userMessage":
                if (_typedTurn)
                {
                    _typedTurn = false;
                    Emit(new AgentEvent(AgentEventKind.TurnRequested)
                    {
                        Text = string.Join('\n', (p?["item"]?["content"] as JsonArray ?? []).Select(c => Str(c?["text"])).Where(t => t is not null)),
                    });
                }

                break;
            case "serverRequest/resolved":
                HandleResolved(p?["requestId"]);
                break;
            case "item/agentMessage/delta":
                Emit(new AgentEvent(AgentEventKind.MessageDelta)
                {
                    MessageId = Str(p?["itemId"]),
                    Text = Str(p?["delta"]) ?? "",
                });
                break;
            case string m when m.StartsWith("item/reasoning/", StringComparison.Ordinal):
                {
                    var reasoningDelta = Str(p?["delta"]) ?? Str(p?["text"]);
                    if (!string.IsNullOrEmpty(reasoningDelta))
                    {
                        Emit(new AgentEvent(AgentEventKind.ReasoningDelta)
                        {
                            MessageId = Str(p?["itemId"]),
                            Text = reasoningDelta,
                        });
                    }

                    break;
                }
            case "item/started" when Str(p?["item"]?["type"]) is "commandExecution" or "fileChange" or "mcpToolCall":
                if (Str(p?["item"]?["type"]) == "fileChange" && Str(p?["item"]?["id"]) is { Length: > 0 } fileItemId)
                {
                    _fileChanges[fileItemId] = p?["item"]?["changes"]?.DeepClone();
                }

                if (Str(p?["item"]?["id"]) is { Length: > 0 } startedItem)
                {
                    _running[startedItem] = true;
                }

                Emit(new AgentEvent(AgentEventKind.ToolStarted)
                {
                    CallId = Str(p?["item"]?["id"]),
                    ToolName = Str(p?["item"]?["type"]),
                    Input = ItemInput(p?["item"] as JsonObject),
                });
                break;
            case "item/completed":
                HandleItemCompleted(p?["item"] as JsonObject);
                break;
            case "thread/tokenUsage/updated":
                _turnUsage = p?["tokenUsage"]?.DeepClone();
                Emit(new AgentEvent(AgentEventKind.Usage)
                {
                    Usage = _turnUsage,
                });
                break;
            case "account/rateLimits/updated":
                if (ProviderSignals.FromCodex(p?["rateLimits"], DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) is { } quota)
                {
                    _turnRateLimitReached = quota.Limited;
                    Emit(new AgentEvent(AgentEventKind.Quota)
                    {
                        Quota = quota,
                    });
                }

                break;
            case "error":
                if (p?["error"] is JsonObject err && !(p["willRetry"] is JsonValue wr && wr.TryGetValue<bool>(out var retry) && retry))
                {
                    _lastTurnError = err.DeepClone().AsObject();
                }

                break;
            case "turn/completed":
                HandleTurnCompleted(p?["turn"] as JsonObject);
                break;
            case "item/commandExecution/requestApproval" or "item/fileChange/requestApproval" or "execCommandApproval" or "applyPatchApproval":
                HandleApproval(msg, method, p);
                break;
            default:
                if (msg["id"] is { } unknownId)
                {
                    // An unexpected server request must still be answered so the turn does not hang.
                    _ = _rpc.RespondAsync(unknownId, new JsonObject
                    {
                        ["decision"] = "decline",
                    });
                }

                break;
        }
    }

    private static JsonNode? ItemInput(JsonObject? item) =>
        Str(item?["type"]) switch
        {
            "commandExecution" => new JsonObject
            {
                ["command"] = item?["command"]?.DeepClone(),
            },
            "fileChange" => new JsonObject
            {
                ["changes"] = item?["changes"]?.DeepClone(),
            },
            _ => item?.DeepClone(),
        };

    private void HandleItemCompleted(JsonObject? item)
    {
        if (Str(item?["id"]) is { } finished)
        {
            _running.TryRemove(finished, out _);
        }

        if (IsReported(Str(item?["type"])))
        {
            Interlocked.Increment(ref _reportedItems);
        }

        switch (Str(item?["type"]))
        {
            case "agentMessage":
                _lastMessage = Str(item?["text"]);
                Emit(new AgentEvent(AgentEventKind.MessageCompleted)
                {
                    MessageId = Str(item?["id"]),
                    Text = Str(item?["text"]) ?? "",
                });
                break;
            case "commandExecution" or "fileChange" or "mcpToolCall":
                var exit = item?["exitCode"] is JsonValue v && v.TryGetValue<int>(out var code) ? code : 0;
                Emit(new AgentEvent(AgentEventKind.ToolCompleted)
                {
                    CallId = Str(item?["id"]),
                    Text = Str(item?["aggregatedOutput"]),
                    IsError = exit != 0 || Str(item?["status"]) is "failed" or "declined",
                });
                break;
            default:
                break;
        }
    }

    private void HandleTurnCompleted(JsonObject? turn)
    {
        var status = Str(turn?["status"]) switch
        {
            "completed" => "completed",
            "interrupted" => "interrupted",
            _ => "failed",
        };
        var error = MergeTurnError(turn?["error"] as JsonObject, _lastTurnError);
        var message = Str(error?["message"]);

        // With outputSchema, Codex's final agent message IS the JSON (PoC-Codex); it is validated by the caller.
        JsonNode? structured = null;
        if (status == "completed" && !string.IsNullOrWhiteSpace(_spec.OutputJsonSchema) && _lastMessage is { } last)
        {
            try
            {
                structured = JsonNode.Parse(last);
            }
            catch (JsonException)
            {
                structured = null;
            }
        }

        _lastMessage = null;
        var code = status != "failed" ? null : ProviderSignals.ClassifyCodex(error, _turnRateLimitReached);
        _lastTurnError = null;
        _turnRateLimitReached = false;
        if (_ignoring)
        {
            _ignoring = false;
            return;
        }

        Emit(new AgentEvent(AgentEventKind.TurnCompleted)
        {
            Status = status,
            Usage = _turnUsage,
            Structured = structured,
            IsError = status == "failed",
            Text = message,
            Code = code,
        });
    }

    private static JsonObject? MergeTurnError(JsonObject? completedError, JsonObject? notificationError)
    {
        if (completedError is null)
        {
            return notificationError;
        }

        if (notificationError is null)
        {
            return completedError;
        }

        if (completedError["codexErrorInfo"] is not null || completedError["misalignment"] is not null)
        {
            return completedError;
        }

        var merged = completedError.DeepClone().AsObject();
        if (notificationError["codexErrorInfo"] is { } info)
        {
            merged["codexErrorInfo"] = info.DeepClone();
        }

        if (notificationError["misalignment"] is { } misalignment)
        {
            merged["misalignment"] = misalignment.DeepClone();
        }

        return merged;
    }

    private void HandleApproval(JsonObject msg, string? method, JsonObject? p)
    {
        if (msg["id"] is not { } id)
        {
            return;
        }

        var requestId = "codex-" + Ulid.NewUlid(DateTimeOffset.UtcNow);
        lock (_approvalIds)
        {
            _approvalIds[requestId] = id.DeepClone();
        }

        var isFile = method is "item/fileChange/requestApproval" or "applyPatchApproval";
        var callId = Str(p?["itemId"]);
        JsonNode? fileChanges = null;
        if (isFile)
        {
            fileChanges = p?["changes"]?.DeepClone();
            if (fileChanges is null && callId is not null && _fileChanges.TryGetValue(callId, out var cached))
            {
                fileChanges = cached?.DeepClone();
            }
        }

        Emit(new AgentEvent(AgentEventKind.ApprovalRequested)
        {
            RequestId = requestId,
            ToolName = isFile ? "fileChange" : "commandExecution",
            CallId = callId,
            Input = isFile
                ? new JsonObject
                {
                    ["changes"] = fileChanges,
                }
                : new JsonObject
                {
                    ["command"] = p?["command"]?.DeepClone(),
                    ["cwd"] = p?["cwd"]?.DeepClone(),
                },
            Description = Str(p?["reason"]),
        });
    }

    /// <summary>Also comes for our own answers, whose request is no longer open.</summary>
    private void HandleResolved(JsonNode? id)
    {
        string? requestId;
        lock (_approvalIds)
        {
            requestId = _approvalIds.FirstOrDefault(a => JsonNode.DeepEquals(a.Value, id)).Key;
            if (requestId is null)
            {
                return;
            }

            _approvalIds.Remove(requestId);
        }

        Emit(new AgentEvent(AgentEventKind.ApprovalAnswered)
        {
            RequestId = requestId,
        });
    }

    private void Emit(AgentEvent e)
    {
        if (!_ignoring || e.Kind is AgentEventKind.Exited or AgentEventKind.Quota)
        {
            _events.Writer.TryWrite(e);
        }
    }

    public ValueTask DisposeAsync() => _rpc.DisposeAsync();
}
