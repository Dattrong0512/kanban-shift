using System.Globalization;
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
/// OpenCode (1.19.6) headless read-only adapter over <c>opencode run --format json --pure</c>.
/// Runs with isolated XDG directories, <c>OPENCODE_DISABLE_PROJECT_CONFIG=true</c>, and a user-only <c>OPENCODE_CONFIG</c>
/// declaring deny-by-default permissions, the <c>kanbanshift-readonly</c> agent, and only KanbanShift's remote MCP proxy.
/// Write mode stays blocked because non-interactive <c>opencode run</c> has no host approval protocol.
/// </summary>
internal sealed class OpenCodeAgent : IAgentSession
{
    public const string VerifiedVersion = "1.19.6";
    public const string ReadOnlyAgentName = "kanbanshift-readonly";

    private readonly ProcessLauncher _launcher;
    private readonly AgentSessionSpec _spec;
    private readonly AgentCapabilities _capabilities;
    private readonly string _openCodeHome;
    private readonly string _configPath;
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

    private OpenCodeAgent(
        ProcessLauncher launcher,
        AgentSessionSpec spec,
        AgentCapabilities capabilities,
        string openCodeHome,
        string configPath,
        SecretRedactor redactor,
        ILogger log)
    {
        _launcher = launcher;
        _spec = spec;
        _capabilities = capabilities;
        _openCodeHome = openCodeHome;
        _configPath = configPath;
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

    public static Task<OpenCodeAgent> StartAsync(
        ProcessLauncher launcher,
        AgentSessionSpec spec,
        AgentCapabilities capabilities,
        string openCodeHome,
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
            throw new AgentStartException("not_installed", "OpenCode executable was not found.");
        }

        Directory.CreateDirectory(Path.Combine(openCodeHome, "config"));
        Directory.CreateDirectory(Path.Combine(openCodeHome, "data"));
        Directory.CreateDirectory(Path.Combine(openCodeHome, "cache"));
        if (spec.McpToken is not null)
        {
            redactor.Register(spec.McpToken);
        }

        var configPath = PrivateFile.Write(privateDirectory, "opencode-" + spec.SessionId, BuildConfig(spec).ToJsonString());
        return Task.FromResult(new OpenCodeAgent(launcher, spec, capabilities, openCodeHome, configPath, redactor, log));
    }

    /// <summary>
    /// Deny-by-default read-only OpenCode configuration (v1 schema used by 1.19.6) exposing only KanbanShift's MCP proxy.
    /// </summary>
    internal static JsonObject BuildConfig(AgentSessionSpec spec)
    {
        var hasMcp = spec.McpEndpoint is not null && spec.McpToken is not null;
        JsonObject BuildPermissions()
        {
            var permissions = new JsonObject
            {
                ["*"] = "deny",
                ["read"] = "allow",
                ["glob"] = "allow",
                ["grep"] = "allow",
                ["list"] = "allow",
                ["edit"] = "deny",
                ["bash"] = "deny",
                ["webfetch"] = "deny",
                ["external_directory"] = "deny",
            };
            if (hasMcp)
            {
                permissions["kanbanshift_*"] = "allow";
            }

            return permissions;
        }

        var agentConfig = new JsonObject
        {
            ["description"] = "KanbanShift read-only Ask agent",
            ["mode"] = "primary",
            ["permission"] = BuildPermissions(),
        };
        if (!string.IsNullOrWhiteSpace(spec.SystemPrompt))
        {
            agentConfig["prompt"] = spec.SystemPrompt;
        }

        var mcp = new JsonObject();
        if (hasMcp)
        {
            mcp["kanbanshift"] = new JsonObject
            {
                ["type"] = "remote",
                ["url"] = spec.McpEndpoint!.ToString(),
                ["enabled"] = true,
                ["headers"] = new JsonObject
                {
                    ["Authorization"] = "Bearer " + spec.McpToken,
                },
            };
        }

        return new JsonObject
        {
            ["$schema"] = "https://opencode.ai/config.json",
            ["default_agent"] = ReadOnlyAgentName,
            ["permission"] = BuildPermissions(),
            ["agent"] = new JsonObject
            {
                [ReadOnlyAgentName] = agentConfig,
            },
            ["mcp"] = mcp,
        };
    }

    internal static List<string> BuildArguments(AgentSessionSpec spec, string prompt, string? resumeSessionId, bool canResume)
    {
        if (spec.Mode == AgentMode.Write)
        {
            throw new AgentStartException("provider_blocked", AgentCapabilities.NoHostApproval);
        }

        var args = new List<string>
        {
            "run",
            "--format",
            "json",
            "--agent",
            ReadOnlyAgentName,
            "--pure",
        };
        if (canResume && !string.IsNullOrWhiteSpace(resumeSessionId))
        {
            args.AddRange(["--session", resumeSessionId]);
        }

        if (!string.IsNullOrWhiteSpace(spec.Model))
        {
            args.AddRange(["--model", spec.Model]);
        }

        if (prompt.StartsWith('-'))
        {
            args.Add("--");
        }

        args.Add(prompt);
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
            throw new AgentStartException("process_exited", "OpenCode session is already closed.");
        }

        try
        {
            if (IsDisposed)
            {
                throw new AgentStartException("process_exited", "OpenCode session is already closed.");
            }

            var previousRead = Volatile.Read(ref _activeRead);
            if (previousRead is not null)
            {
                await previousRead.ConfigureAwait(false);
                Volatile.Write(ref _activeRead, null);
            }

            if (IsDisposed)
            {
                throw new AgentStartException("process_exited", "OpenCode session is already closed.");
            }

            _turnInterrupted = false;
            var args = BuildArguments(_spec, text, CliSessionId, _capabilities.Resume);
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["XDG_CONFIG_HOME"] = Path.Combine(_openCodeHome, "config"),
                ["XDG_DATA_HOME"] = Path.Combine(_openCodeHome, "data"),
                ["XDG_CACHE_HOME"] = Path.Combine(_openCodeHome, "cache"),
                ["OPENCODE_DISABLE_PROJECT_CONFIG"] = "true",
                ["OPENCODE_CONFIG"] = _configPath,
            };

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
                    Text = "OpenCode could not start: " + _redactor.Redact(ex.Message),
                });
                return;
            }

            if (IsDisposed)
            {
                await process.DisposeAsync().ConfigureAwait(false);
                throw new AgentStartException("process_exited", "OpenCode session is already closed.");
            }

            try
            {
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
        throw new NotSupportedException("OpenCode headless mode does not support mid-turn steering.");

    public async Task InterruptAsync(CancellationToken ct = default)
    {
        _turnInterrupted = true;
        await KillActiveProcessAsync().ConfigureAwait(false);
    }

    public Task ResolveApprovalAsync(string requestId, ApprovalDecision decision, string? reason, CancellationToken ct = default) =>
        throw new NotSupportedException(AgentCapabilities.NoHostApproval);

    private async Task ReadTurnAsync(TurnProcess turnProcess)
    {
        var process = turnProcess.Managed;
        var parser = new StreamParser(CliSessionId, _spec.Model);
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
                        _log.LogDebug("OpenCode wrote a non-JSON line.");
                        continue;
                    }

                    if (msg is null)
                    {
                        continue;
                    }

                    foreach (var evt in parser.Feed(msg))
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
                _log.LogDebug("OpenCode stdout closed: {Type}", ex.GetType().Name);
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
                _log.LogDebug("opencode stderr: {Line}", clean);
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
            PrivateFile.Delete(_configPath);
            if (lockAcquired)
            {
                _turnLock.Dispose();
            }
        }
    }

    /// <summary>Pure JSONL parser for <c>opencode run --format json</c> events (unit-testable without spawning processes).</summary>
    internal sealed class StreamParser(string? initialSessionId = null, string? defaultModel = null)
    {
        private readonly StringBuilder _bufferedText = new();
        private string? _sessionId = initialSessionId;
        private bool _startedEmitted;
        private string? _messageId;
        private JsonNode? _lastUsage;
        private string? _lastErrorMessage;
        private string? _lastErrorCode;

        public IReadOnlyList<AgentEvent> Feed(JsonObject msg)
        {
            var events = new List<AgentEvent>();
            var part = msg["part"] as JsonObject;
            var sessionId = Str(msg["sessionID"]) ?? Str(part?["sessionID"]);
            if (!string.IsNullOrEmpty(sessionId))
            {
                _sessionId = sessionId;
                if (!_startedEmitted)
                {
                    _startedEmitted = true;
                    events.Add(new AgentEvent(AgentEventKind.Started)
                    {
                        CliSessionId = _sessionId,
                        Model = defaultModel,
                    });
                }
            }

            switch (Str(msg["type"]))
            {
                case "step_start":
                    break;
                case "text":
                    var text = Str(part?["text"]) ?? Str(msg["text"]) ?? string.Empty;
                    if (text.Length > 0)
                    {
                        _messageId ??= Str(part?["messageID"]) ?? Str(part?["id"]) ?? Guid.NewGuid().ToString("N")[..12];
                        _bufferedText.Append(text);
                        events.Add(new AgentEvent(AgentEventKind.MessageDelta)
                        {
                            MessageId = _messageId,
                            Text = text,
                        });
                    }

                    break;
                case "tool_use":
                    FlushMessage(events);
                    HandleToolUse(part ?? msg, events);
                    break;
                case "step_finish":
                    HandleStepFinish(part, events);
                    break;
                case "error":
                    HandleError(msg);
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
            if (disposed)
            {
                return events;
            }

            if (interrupted)
            {
                events.Add(new AgentEvent(AgentEventKind.TurnCompleted)
                {
                    Status = "interrupted",
                    IsError = false,
                    Usage = _lastUsage?.DeepClone(),
                });
                return events;
            }

            var failed = _lastErrorMessage is not null || (exitCode is not null && exitCode != 0);
            if (failed)
            {
                var detail = _lastErrorMessage ?? (string.IsNullOrWhiteSpace(stderr) ? $"OpenCode exited with code {exitCode}." : stderr);
                events.Add(new AgentEvent(AgentEventKind.TurnCompleted)
                {
                    Status = "failed",
                    IsError = true,
                    Code = ProviderSignals.Classify(detail, _lastErrorCode),
                    Text = detail,
                    Usage = _lastUsage?.DeepClone(),
                });
                return events;
            }

            events.Add(new AgentEvent(AgentEventKind.TurnCompleted)
            {
                Status = "completed",
                IsError = false,
                Usage = _lastUsage?.DeepClone(),
            });
            return events;
        }

        private static void HandleToolUse(JsonObject part, List<AgentEvent> events)
        {
            var state = part["state"] as JsonObject;
            var callId = Str(part["callID"]) ?? Str(part["id"]) ?? Guid.NewGuid().ToString("N")[..10];
            var toolName = Str(part["tool"]) ?? Str(part["name"]);
            var input = state?["input"]?.DeepClone() ?? part["input"]?.DeepClone();
            events.Add(new AgentEvent(AgentEventKind.ToolStarted)
            {
                CallId = callId,
                ToolName = toolName,
                Input = input,
            });

            var status = Str(state?["status"]);
            var isError = string.Equals(status, "error", StringComparison.OrdinalIgnoreCase)
                          || string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase)
                          || string.Equals(status, "denied", StringComparison.OrdinalIgnoreCase);
            var outputNode = state?["output"] ?? state?["error"];
            var output = Str(outputNode) ?? outputNode?.ToJsonString();
            if (status is not null || output is not null)
            {
                events.Add(new AgentEvent(AgentEventKind.ToolCompleted)
                {
                    CallId = callId,
                    Text = output,
                    IsError = isError,
                });
            }
        }

        private void HandleStepFinish(JsonObject? part, List<AgentEvent> events)
        {
            if (part is null)
            {
                return;
            }

            var tokens = part["tokens"]?.DeepClone();
            var cost = part["cost"]?.DeepClone();
            if (tokens is null && cost is null)
            {
                return;
            }

            var usage = new JsonObject();
            if (tokens is not null)
            {
                usage["tokens"] = tokens;
            }

            if (cost is not null)
            {
                usage["cost"] = cost;
            }

            _lastUsage = usage;
            events.Add(new AgentEvent(AgentEventKind.Usage)
            {
                Usage = usage.DeepClone(),
            });
        }

        private void HandleError(JsonObject msg)
        {
            var err = msg["error"] as JsonObject;
            var data = err?["data"] as JsonObject;
            var errorName = Str(err?["name"]);
            var statusCode = data?["statusCode"] is JsonValue sc && sc.TryGetValue<int>(out var n)
                ? n.ToString(CultureInfo.InvariantCulture)
                : Str(data?["statusCode"]);
            var message = Str(data?["message"]) ?? Str(err?["message"]) ?? Str(msg["message"]) ?? "OpenCode reported an error.";
            var rawCode = statusCode ?? errorName;
            _lastErrorMessage = message;
            _lastErrorCode = rawCode;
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
