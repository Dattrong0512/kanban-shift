using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Providers.Contracts;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Providers.Agents;

/// <summary>
/// Gemini CLI (0.73.0) headless read-only adapter over <c>--output-format stream-json</c>.
/// Each turn spawns one process inside its own session Job Object with <c>--approval-mode plan</c>, an isolated
/// <c>GEMINI_CLI_HOME</c>, and a user-only <c>GEMINI_CLI_SYSTEM_SETTINGS_PATH</c> restricting MCP to KanbanShift's proxy
/// and excluding write/shell tools. Write mode stays blocked because headless stream-json has no host approval protocol.
/// </summary>
internal sealed class GeminiCliAgent : IAgentSession
{
    public const string VerifiedVersion = "0.73.0";

    private readonly ProcessLauncher _launcher;
    private readonly AgentSessionSpec _spec;
    private readonly AgentCapabilities _capabilities;
    private readonly string _geminiHome;
    private readonly string _settingsPath;
    private readonly string? _systemPromptPath;
    private readonly SecretRedactor _redactor;
    private readonly ILogger _log;
    private readonly Channel<AgentEvent> _events = Channel.CreateUnbounded<AgentEvent>(new UnboundedChannelOptions
    {
        SingleReader = true,
    });
    private readonly SemaphoreSlim _turnLock = new(1, 1);
    private TurnProcess? _activeProcess;
    private Task? _activeRead;
    private volatile bool _turnInterrupted;
    private int _disposedState;
    private int? _lastExitCode;

    private bool IsDisposed => Volatile.Read(ref _disposedState) != 0;

    private GeminiCliAgent(
        ProcessLauncher launcher,
        AgentSessionSpec spec,
        AgentCapabilities capabilities,
        string geminiHome,
        string settingsPath,
        string? systemPromptPath,
        SecretRedactor redactor,
        ILogger log)
    {
        _launcher = launcher;
        _spec = spec;
        _capabilities = capabilities;
        _geminiHome = geminiHome;
        _settingsPath = settingsPath;
        _systemPromptPath = systemPromptPath;
        _redactor = redactor;
        _log = log;
        CliSessionId = spec.ResumeCliSessionId;
    }

    public AgentCapabilities Capabilities => _capabilities;

    public string? CliSessionId { get; private set; }

    public ChannelReader<AgentEvent> Events => _events.Reader;

    public static AgentCapabilities CreateCapabilities(bool ready, bool resume, bool strictMcp, string? blockedReason) =>
        new(
            SteeringMode.None,
            Resume: ready && resume,
            Interrupt: ready,
            NativeStructuredOutput: false,
            ApprovalRequests: false,
            Streaming: ready,
            ReadOnly: ready,
            StrictMcp: ready && strictMcp,
            BlockedReason: ready ? null : blockedReason);

    public static Task<GeminiCliAgent> StartAsync(
        ProcessLauncher launcher,
        AgentSessionSpec spec,
        AgentCapabilities capabilities,
        string geminiHome,
        string privateDirectory,
        SecretRedactor redactor,
        ILogger log,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (capabilities.BlockedReason is { } reason)
        {
            throw new AgentStartException("provider_blocked", reason);
        }

        if (spec.Mode == AgentMode.Write)
        {
            throw new AgentStartException("provider_blocked", AgentCapabilities.NoHostApproval);
        }

        if (!File.Exists(spec.Profile.ExecutablePath))
        {
            throw new AgentStartException("not_installed", "Gemini CLI executable was not found.");
        }

        Directory.CreateDirectory(geminiHome);
        if (spec.McpToken is not null)
        {
            redactor.Register(spec.McpToken);
        }

        var settingsPath = PrivateFile.Write(privateDirectory, "gemini-" + spec.SessionId, BuildSystemSettings(spec).ToJsonString());
        string? systemPromptPath = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(spec.SystemPrompt))
            {
                systemPromptPath = PrivateFile.Write(privateDirectory, "gemini-sys-" + spec.SessionId, spec.SystemPrompt, ".md");
            }
        }
        catch
        {
            PrivateFile.Delete(settingsPath);
            throw;
        }

        return Task.FromResult(new GeminiCliAgent(launcher, spec, capabilities, geminiHome, settingsPath, systemPromptPath, redactor, log));
    }

    /// <summary>
    /// D14 &amp; read-only defense in depth: system settings override exposes only KanbanShift's MCP proxy,
    /// disables repository/git extensions, and excludes write/shell tools on top of <c>--approval-mode plan</c>.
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

        return new JsonObject
        {
            ["mcpServers"] = servers,
            ["mcp"] = new JsonObject
            {
                ["allowed"] = allowedMcp,
            },
            ["tools"] = new JsonObject
            {
                ["exclude"] = new JsonArray("write_file", "replace", "run_shell_command"),
            },
            ["security"] = new JsonObject
            {
                ["blockGitExtensions"] = true,
                ["allowedExtensions"] = new JsonArray(),
            },
        };
    }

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

    public async Task SendAsync(string text, CancellationToken ct = default)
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
            var args = BuildArguments(_spec, text, CliSessionId, _capabilities.Resume, _capabilities.StrictMcp);
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["GEMINI_CLI_HOME"] = _geminiHome,
                ["GEMINI_CLI_SYSTEM_SETTINGS_PATH"] = _settingsPath,
            };
            if (_systemPromptPath is not null)
            {
                env["GEMINI_SYSTEM_MD"] = _systemPromptPath;
            }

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

    public Task SteerAsync(string text, CancellationToken ct = default) =>
        throw new NotSupportedException("Gemini CLI headless mode does not support mid-turn steering.");

    public async Task InterruptAsync(CancellationToken ct = default)
    {
        _turnInterrupted = true;
        await KillActiveProcessAsync().ConfigureAwait(false);
    }

    public Task ResolveApprovalAsync(string requestId, ApprovalDecision decision, string? reason, CancellationToken ct = default) =>
        throw new NotSupportedException(AgentCapabilities.NoHostApproval);

    public Task SetApprovalModeAsync(ApprovalMode mode, CancellationToken ct = default)
    {
        if (mode != ApprovalMode.ReadOnly)
        {
            throw new AgentStartException("unsupported_approval_mode", "Gemini CLI only supports Read only mode.");
        }

        return Task.CompletedTask;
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
        finally
        {
            _events.Writer.TryWrite(new AgentEvent(AgentEventKind.Exited)
            {
                ExitCode = _lastExitCode,
            });
            _events.Writer.TryComplete();
            PrivateFile.Delete(_settingsPath);
            PrivateFile.Delete(_systemPromptPath);
            if (lockAcquired)
            {
                _turnLock.Dispose();
            }
        }
    }

    /// <summary>Pure JSONL parser for Gemini CLI <c>stream-json</c> events (unit-testable without spawning processes).</summary>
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

        private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    }
}
