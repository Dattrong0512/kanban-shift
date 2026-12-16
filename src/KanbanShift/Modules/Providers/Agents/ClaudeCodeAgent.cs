using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Providers.Contracts;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Providers.Agents;

/// <summary>
/// Claude Code over stream-json (PoC-Claude F8): one long-lived <c>claude -p</c> process per session, user turns on stdin,
/// permission prompts as <c>can_use_tool</c> control requests, interrupt as a control request.
/// </summary>
internal sealed class ClaudeCodeAgent : IAgentSession
{
    public static readonly AgentCapabilities Caps = new(SteeringMode.Queued, Resume: true, Interrupt: true, NativeStructuredOutput: true,
        ApprovalRequests: true);

    /// <summary>D15 always-denied Git operations, as Claude Code permission rules (`Bash(cmd *)` = cmd with any arguments).</summary>
    internal static readonly string[] AlwaysDeniedTools =
        new[] { "git push", "git commit", "git reset --hard", "git clean", "git switch", "git branch -d", "git branch -D", "git worktree remove" }
            .SelectMany(c => new[] { $"Bash({c})", $"Bash({c} *)" })
            .ToArray();

    /// <summary>Read-only steps (D8, D11): only reading tools, never a permission prompt.</summary>
    private static readonly string[] ReadOnlyTools = ["Read", "Grep", "Glob"];

    private readonly ManagedProcess _process;
    private readonly AgentSessionSpec _spec;
    private readonly SecretRedactor _redactor;
    private readonly ILogger _log;
    private readonly Channel<AgentEvent> _events = Channel.CreateUnbounded<AgentEvent>(new UnboundedChannelOptions { SingleReader = true });
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Dictionary<string, JsonNode?> _approvalInputs = [];
    private string? _messageId;
    private string? _turnAssistantError;
    private string? _turnApiErrorType;
    private int? _turnApiErrorStatus;
    private bool _turnRateLimitRejected;
    private bool _interruptRequested;
    private int _controlId;
    private readonly string? _mcpConfigPath;

    private ClaudeCodeAgent(ManagedProcess process, AgentSessionSpec spec, string cliSessionId, string? mcpConfigPath, SecretRedactor redactor, ILogger log)
    {
        _process = process;
        _mcpConfigPath = mcpConfigPath;
        _spec = spec;
        _redactor = redactor;
        _log = log;
        CliSessionId = cliSessionId;
        _ = Task.Run(ReadLoopAsync);
        _ = Task.Run(DrainStderrAsync);
    }

    public AgentCapabilities Capabilities => Caps;

    public string? CliSessionId { get; private set; }

    public ChannelReader<AgentEvent> Events => _events.Reader;

    public static async Task<ClaudeCodeAgent> StartAsync(ProcessLauncher launcher, AgentSessionSpec spec, SecretRedactor redactor, string mcpConfigDirectory,
        ILogger log, CancellationToken ct)
    {
        var cliSessionId = spec.ResumeCliSessionId ?? Guid.NewGuid().ToString();

        // The bearer token goes in a user-only file, never on the command line (visible to every process of the user).
        var mcpConfigPath = PrivateFile.Write(mcpConfigDirectory, "claude-" + spec.SessionId, McpConfig(spec).ToJsonString());
        var args = BuildArguments(spec, cliSessionId, mcpConfigPath);
        Dictionary<string, string>? env = null;
        if (spec.Profile.AuthMode == ProfileAuthMode.ApiKey && spec.Profile.ApiKey is { } key)
        {
            // D4: exactly one key, injected explicitly; everything else comes from the allowlist.
            env = new Dictionary<string, string>
            {
                ["ANTHROPIC_API_KEY"] = key,
            };
        }

        if (spec.McpToken is not null)
        {
            redactor.Register(spec.McpToken);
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
            throw;
        }

        return new ClaudeCodeAgent(process, spec, cliSessionId, mcpConfigPath, redactor, log);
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

    internal static List<string> BuildArguments(AgentSessionSpec spec, string cliSessionId, string mcpConfigPath)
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
        if (spec.ResumeCliSessionId is not null)
        {
            args.AddRange(["--resume", cliSessionId]);
        }
        else
        {
            args.AddRange(["--session-id", cliSessionId]);
        }

        if (!string.IsNullOrWhiteSpace(spec.Model))
        {
            args.AddRange(["--model", spec.Model]);
        }

        args.AddRange(["--strict-mcp-config", "--mcp-config", mcpConfigPath]);
        if (!string.IsNullOrWhiteSpace(spec.SystemPrompt))
        {
            args.AddRange(["--append-system-prompt", spec.SystemPrompt]);
        }

        if (spec.Mode == AgentMode.Write)
        {
            args.AddRange(["--permission-mode", "manual", "--permission-prompts", "host", "--permission-prompt-tool", "stdio"]);

            // D15 defence in depth: Claude refuses these itself even before asking KanbanShift, whose policy denies them too.
            args.AddRange(["--disallowedTools", string.Join(',', AlwaysDeniedTools)]);
        }
        else
        {
            args.AddRange(["--tools", string.Join(',', ReadOnlyTools), "--permission-mode", "dontAsk", "--permission-prompts", "none"]);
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
                CliSessionId = Str(msg["session_id"]) ?? CliSessionId;
                Emit(new AgentEvent(AgentEventKind.Started)
                {
                    CliSessionId = CliSessionId,
                    Model = Str(msg["model"]),
                });
                await CheckApiKeySourceAsync(Str(msg["apiKeySource"])).ConfigureAwait(false);
                break;
            case "stream_event":
                HandleStream(msg["event"] as JsonObject);
                break;
            case "assistant":
                CaptureAssistantError(msg);
                HandleAssistant(msg["message"] as JsonObject);
                break;
            case "user":
                HandleToolResults(msg["message"] as JsonObject);
                break;
            case "control_request" when Str(msg["request"]?["subtype"]) == "can_use_tool":
                HandlePermission(Str(msg["request_id"]) ?? "", (JsonObject)msg["request"]!);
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
            case "result":
                HandleResult(msg);
                break;
            default:
                break;
        }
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
            default:
                break;
        }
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
            code = ProviderSignals.ClassifyClaude(msg, _turnAssistantError, _turnApiErrorType, _turnApiErrorStatus, _turnRateLimitRejected);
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
        Emit(new AgentEvent(AgentEventKind.TurnCompleted)
        {
            Status = status,
            Code = code,
            Text = text,
            IsError = isError,
            Structured = msg["structured_output"]?.DeepClone(),
            Usage = new JsonObject
            {
                ["usage"] = msg["usage"]?.DeepClone(),
                ["costUsd"] = msg["total_cost_usd"]?.DeepClone(),
                ["durationMs"] = msg["duration_ms"]?.DeepClone(),
            },
        });
    }

    internal static bool LooksLikeAuthFailure(string? text) => ProviderSignals.LooksLikeAuthFailure(text);

    private void Emit(AgentEvent e) => _events.Writer.TryWrite(e);

    private async Task DrainStderrAsync()
    {
        try
        {
            while (await _process.Process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.Length > 0)
                {
                    _log.LogDebug("claude stderr: {Line}", _redactor.Redact(line));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Process ended.
        }
    }

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public async ValueTask DisposeAsync()
    {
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
        _writeLock.Dispose();
    }
}
