using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.Providers.Agents.Transcripts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Terminals.Contracts;
using Microsoft.Extensions.Logging;
using static KanbanShift.Modules.Providers.Agents.AgentJson;

namespace KanbanShift.Modules.Providers.Agents.Terminal;

/// <summary>
/// D42: the chat of a Claude Code that runs in a terminal. The app types messages into it, hooks report what happens now, and the transcript that
/// Claude writes holds the final text. The user can use the terminal at the same time.
/// </summary>
internal sealed class ClaudeTerminalAgent : IAgentSession
{
    public static readonly AgentCapabilities Caps = new(SteeringMode.Queued, Resume: true, Interrupt: true, NativeStructuredOutput: false,
        ApprovalRequests: true);

    /// <summary>The first version whose MessageDisplay hook was tested. Older ones keep the chat without a terminal.</summary>
    public static readonly Version MinimumVersion = new(2, 1, 346);

    internal const string AnswerInTerminal = "answer_in_terminal";

    private static readonly string[] HookEvents =
        ["UserPromptSubmit", "MessageDisplay", "PreToolUse", "PostToolUse", "PostToolUseFailure", "PermissionRequest", "Stop", "StopFailure"];

    /// <summary>An approval waits for the user. After this time the question stays only in the terminal.</summary>
    private const int ApprovalSeconds = 24 * 60 * 60;
    private const int HookSeconds = 10;
    private static readonly TimeSpan PromptPatience = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RetryTime = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan CommandTime = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan EndTime = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan InterruptTime = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PollTime = TimeSpan.FromMilliseconds(500);

    private readonly Channel<AgentEvent> _events = Channel.CreateUnbounded<AgentEvent>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _approvals = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _tools = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _reading = new(1, 1);
    private readonly CancellationTokenSource _life = new();
    private readonly ClaudeTranscriptDecoder _decoder = new();
    private readonly AgentSessionSpec _spec;
    private readonly AgentHooks _hooks;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly TerminalPrompt _prompt;
    private readonly string[] _files;
    private ITerminalProgram _program = null!;
    private string? _token;
    private TranscriptTail? _tail;
    private string? _transcript;
    private string? _expected;
    private string? _lastText;
    private TaskCompletionSource _submitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource<string?>? _turnAnswer;
    private CancellationTokenSource? _typing;
    private JsonObject _usage = [];
    private JsonNode? _contextUsage;
    private JsonNode? _contextWindow;
    private volatile bool _turnActive;
    private volatile bool _background;
    private volatile bool _left;
    private int _ended;

    private ClaudeTerminalAgent(AgentSessionSpec spec, string cliSessionId, string[] files, AgentHooks hooks, TimeProvider time, ILogger log)
    {
        _spec = spec;
        CliSessionId = cliSessionId;
        _token = spec.McpToken;
        _files = files;
        _hooks = hooks;
        _time = time;
        _log = log;
        _prompt = new TerminalPrompt(time);
    }

    private sealed record State(string CliSessionId, string? McpToken, string? Transcript, long Offset, bool TurnActive, bool Asking = false);

    public AgentCapabilities Capabilities => Caps;

    public string? CliSessionId { get; private set; }

    public ChannelReader<AgentEvent> Events => _events.Reader;

    public bool OutlivesApp => true;

    public bool TurnActive => _turnActive;

    /// <summary>Claude lists its background commands at the end of each turn. A tool without an end also counts.</summary>
    public bool HasBackgroundWork => _background || !_tools.IsEmpty || !_approvals.IsEmpty;

    public static async Task<ClaudeTerminalAgent> StartAsync(ITerminalPrograms programs, AgentHooks hooks, AgentSessionSpec spec, SecretRedactor redactor,
        string privateFolder, TimeProvider time, ILogger log, CancellationToken ct)
    {
        var chat = spec.Chat ?? throw new InvalidOperationException("Only a chat runs in a terminal.");
        var cliSessionId = spec.ResumeCliSessionId ?? Guid.NewGuid().ToString();
        if (spec.McpToken is not null)
        {
            redactor.RegisterScope("mcp:" + spec.SessionId, spec.McpToken);
        }

        var files = new List<string>();
        try
        {
            // Both files hold the token of this session, so only the user can read them.
            files.Add(PrivateFile.WriteNamed(privateFolder, FileNames(spec.SessionId)[0], ClaudeCodeAgent.McpConfig(spec).ToJsonString()));
            files.Add(PrivateFile.WriteNamed(privateFolder, FileNames(spec.SessionId)[1], Settings(spec).ToJsonString()));
            var agent = new ClaudeTerminalAgent(spec, cliSessionId, [.. files], hooks, time, log);
            hooks.Listen(spec.SessionId, agent.OnHookAsync);
            var program = await programs.StartAsync(
                new TerminalProgramRequest(
                    spec.SessionId,
                    chat.ProjectId,
                    chat.TicketId,
                    ProviderKind.ClaudeCode,
                    spec.Profile.ProfileId,
                    spec.Model,
                    spec.Effort,
                    spec.Mode != AgentMode.Write,
                    cliSessionId,
                    spec.WorkspacePath,
                    CodexHome: null,
                    spec.Profile.ExecutablePath,
                    Arguments(spec, cliSessionId, files[0], files[1]),
                    ClaudeCodeAgent.BuildEnvironment(spec),
                    JsonSerializer.Serialize(new State(cliSessionId, spec.McpToken, null, 0, TurnActive: false))),
                agent._prompt.Receive,
                ct).ConfigureAwait(false);
            agent.Run(program);
            agent.Emit(new AgentEvent(AgentEventKind.Started)
            {
                CliSessionId = cliSessionId,
                Model = spec.Model,
            });
            return agent;
        }
        catch
        {
            hooks.Forget(spec.SessionId);
            files.ForEach(PrivateFile.Delete);
            throw;
        }
    }

    private static string[] FileNames(string sessionId) => [sessionId + ".mcp.json", sessionId + ".settings.json"];

    public static async Task<ClaudeTerminalAgent?> ReattachAsync(ITerminalPrograms programs, AgentHooks hooks, AgentSessionSpec spec, string privateFolder,
        Action<string> restore, TimeProvider time, ILogger log, CancellationToken ct)
    {
        string[] files = [.. FileNames(spec.SessionId).Select(name => Path.Combine(privateFolder, name))];
        var agent = new ClaudeTerminalAgent(spec, spec.ResumeCliSessionId ?? "", files, hooks, time, log);
        if (await programs.AdoptAsync(spec.SessionId, agent._prompt.Receive, ct).ConfigureAwait(false) is not { } program)
        {
            return null;
        }

        if (Read(program.State) is not { } state)
        {
            await program.StopAsync().ConfigureAwait(false);
            return null;
        }

        agent.CliSessionId = state.CliSessionId;
        agent._turnActive = state.TurnActive;
        if (state.Transcript is { } path)
        {
            agent.Follow(path, state.Offset);
        }

        if (state.McpToken is { } token)
        {
            agent._token = token;
            restore(token);
        }

        hooks.Listen(spec.SessionId, agent.OnHookAsync);
        agent.Run(program);
        if (state.Asking)
        {
            agent.Emit(new AgentEvent(AgentEventKind.Notice)
            {
                Code = AnswerInTerminal,
                Text = "Claude Code asks for permission in the terminal. Answer it there.",
            });
        }

        return agent;
    }

    private static State? Read(string? state)
    {
        try
        {
            return state is null ? null : JsonSerializer.Deserialize<State>(state);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static JsonObject Settings(AgentSessionSpec spec)
    {
        var settings = ClaudeCodeAgent.BuildSettings(spec.DisabledBuiltInRules);
        if (spec.McpEndpoint is null || spec.McpToken is null)
        {
            return settings;
        }

        var hooks = new JsonObject();
        foreach (var name in HookEvents)
        {
            hooks[name] = new JsonArray(new JsonObject
            {
                ["hooks"] = new JsonArray(new JsonObject
                {
                    ["type"] = "http",
                    ["url"] = new Uri(spec.McpEndpoint, AgentHooks.Path).ToString(),
                    ["headers"] = new JsonObject
                    {
                        ["Authorization"] = "Bearer " + spec.McpToken,
                    },
                    ["timeout"] = name == "PermissionRequest" ? ApprovalSeconds : HookSeconds,
                }),
            });
        }

        settings["hooks"] = hooks;
        return settings;
    }

    internal static List<string> Arguments(AgentSessionSpec spec, string cliSessionId, string mcpConfigPath, string settingsPath)
    {
        var args = new List<string>
        {
            spec.ResumeCliSessionId is null ? "--session-id" : "--resume",
            cliSessionId,
            "--setting-sources",
            "",
            "--strict-mcp-config",
            "--mcp-config",
            mcpConfigPath,
            "--settings",
            settingsPath,
        };
        if (!string.IsNullOrWhiteSpace(spec.Model))
        {
            args.AddRange(["--model", spec.Model]);
        }

        if (EffortLevels.IsValid(spec.Effort))
        {
            args.AddRange(["--effort", spec.Effort!]);
        }

        if (!string.IsNullOrWhiteSpace(spec.SystemPrompt))
        {
            args.AddRange(["--append-system-prompt", spec.SystemPrompt]);
        }

        if (spec.Mode == AgentMode.Write)
        {
            // Claude always asks, and the app answers with the level of the chat. Without the app the question waits in the terminal.
            args.AddRange(["--permission-mode", "manual"]);
            var denied = ClaudeCodeAgent.BuildAlwaysDeniedTools(spec.DisabledBuiltInRules);
            if (denied.Length > 0)
            {
                args.AddRange(["--disallowedTools", string.Join(',', denied)]);
            }
        }
        else
        {
            args.AddRange(["--tools", string.Join(',', ClaudeCodeAgent.ReadOnlyTools), "--permission-mode", "dontAsk"]);
            if (spec.AllowedMcpTools.Count > 0)
            {
                args.AddRange(["--allowedTools", string.Join(',', spec.AllowedMcpTools.Select(t => "mcp__kanbanshift__" + t))]);
            }
        }

        return args;
    }

    private void Run(ITerminalProgram program)
    {
        _program = program;
        _ = Task.Run(WatchExitAsync);
        _ = Task.Run(PollAsync);
    }

    // ================================================================ from the app to Claude

    public Task SendAsync(string text, CancellationToken ct = default)
    {
        BeginTurn();
        var typing = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        _typing = typing;
        _lastText = text;
        _submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _expected, text);

        // The terminal can take a while, for example when it first asks the user something.
        _ = Task.Run(() => TypeAsync(text, typing.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task TypeAsync(string text, CancellationToken ct)
    {
        // A dialog reads single keys. With the spaces a very short message is never one of them.
        var typed = text.Length < 3 ? text + "  " : text;
        try
        {
            var told = false;
            while (!await _prompt.SubmitAsync(_program, typed, told ? RetryTime : PromptPatience, ct).ConfigureAwait(false))
            {
                if (_program.Exited.IsCompleted)
                {
                    return;
                }

                if (!told)
                {
                    told = true;
                    Emit(new AgentEvent(AgentEventKind.Notice)
                    {
                        Code = AnswerInTerminal,
                        Text = "Claude Code asks something in the terminal. Answer it there; your message follows.",
                    });
                }
            }

            if (!text.StartsWith('/'))
            {
                return;
            }

            // Commands such as /compact are handled by the terminal itself and never become a turn.
            if (await Task.WhenAny(_submitted.Task, Task.Delay(CommandTime, _time, ct)).ConfigureAwait(false) != _submitted.Task)
            {
                Volatile.Write(ref _expected, null);
                Emit(new AgentEvent(AgentEventKind.MessageCompleted)
                {
                    Text = $"`{text.Split('\n')[0]}` runs in the terminal. Open it to see the result.",
                });
                EndTurn("completed");
            }
        }
        catch (OperationCanceledException)
        {
            // Interrupted before the message was sent, or the chat ended.
        }
        catch (Exception ex) when (ex is IOException or TerminalException)
        {
            _log.LogDebug("Typing into the terminal of {Session}: {Reason}", _spec.SessionId, ex.Message);
        }
    }

    public Task SteerAsync(string text, CancellationToken ct = default) =>
        throw new NotSupportedException("Claude Code queues messages sent during a turn; it cannot inject them.");

    public async Task InterruptAsync(CancellationToken ct = default)
    {
        if (!_turnActive)
        {
            return;
        }

        var started = _submitted.Task.IsCompleted || _expected is null;
        if (_typing is { } typing)
        {
            await typing.CancelAsync().ConfigureAwait(false);
        }

        if (!started)
        {
            Volatile.Write(ref _expected, null);
            EndTurn("interrupted");
            return;
        }

        await _program.WriteAsync("\e", ct).ConfigureAwait(false);
        _ = Task.Run(async () =>
        {
            await Task.Delay(InterruptTime, _time, CancellationToken.None).ConfigureAwait(false);
            if (!_turnActive || !_tools.IsEmpty)
            {
                return;
            }

            // Stopped before the first answer: Claude writes nothing and puts the message back into its input box. Empty it line by line.
            var lines = 1 + (_lastText?.Count(c => c == '\n') ?? 0);
            await _program.WriteAsync(string.Concat(Enumerable.Repeat("\x15", Math.Min(lines * 2, 200)))).ConfigureAwait(false);
            EndTurn("interrupted");
        }, CancellationToken.None);
    }

    public Task ResolveApprovalAsync(string requestId, ApprovalDecision decision, string? reason, CancellationToken ct = default)
    {
        if (!_approvals.TryRemove(requestId, out var waiting))
        {
            throw new AgentStartException("unknown_approval", "That approval request is no longer pending.");
        }

        var answer = decision == ApprovalDecision.Deny
            ? new JsonObject
            {
                ["behavior"] = "deny",
                ["message"] = reason ?? "Denied by the user in KanbanShift.",
            }
            : new JsonObject
            {
                ["behavior"] = "allow",
            };
        waiting.TrySetResult(new JsonObject
        {
            ["hookSpecificOutput"] = new JsonObject
            {
                ["hookEventName"] = "PermissionRequest",
                ["decision"] = answer,
            },
        });
        return Task.CompletedTask;
    }

    public Task AnswerTurnAsync(string? refusal, CancellationToken ct = default)
    {
        _turnAnswer?.TrySetResult(refusal);
        return Task.CompletedTask;
    }

    // ================================================================ from Claude to the app

    internal async Task<JsonObject> OnHookAsync(JsonObject hook, CancellationToken ct)
    {
        var name = Str(hook["hook_event_name"]);
        var subagent = Str(hook["agent_id"]) is not null;
        if (!subagent)
        {
            FollowHook(hook);
        }

        switch (name)
        {
            case "UserPromptSubmit" when !subagent:
                return await OnPromptAsync(Str(hook["prompt"]) ?? "", ct).ConfigureAwait(false);

            case "MessageDisplay" when !subagent:
                if (Str(hook["delta"]) is { Length: > 0 } delta)
                {
                    Emit(new AgentEvent(AgentEventKind.MessageDelta)
                    {
                        MessageId = Str(hook["message_id"]),
                        Text = delta,
                    });
                }

                break;

            case "PreToolUse" when Str(hook["tool_use_id"]) is { } started:
                _tools[started] = true;
                Wake();
                break;

            case "PostToolUse" or "PostToolUseFailure" when Str(hook["tool_use_id"]) is { } ended:
                _tools.TryRemove(ended, out _);
                Wake();
                break;

            case "PermissionRequest":
                return await OnPermissionAsync(hook, ct).ConfigureAwait(false);

            case "Stop" when !subagent:
                _background = hook["background_tasks"] is not JsonArray { Count: 0 };
                _contextWindow = hook["context_window"]?["context_window_size"]?.DeepClone();
                _ = Task.Run(() => FinishTurnAsync("completed", null, null), CancellationToken.None);
                break;

            case "StopFailure" when !subagent:
                var error = Str(hook["error"]);
                _ = Task.Run(() => FinishTurnAsync("failed", ProviderSignals.ClassifyClaude(null, error), Str(hook["error_details"])
                    ?? Str(hook["last_assistant_message"]) ?? "Claude Code could not finish the turn."), CancellationToken.None);
                break;

            default:
                break;
        }

        return [];
    }

    /// <summary>A message of the app, or one that the user typed in the terminal. The second needs the workspace like any other turn.</summary>
    private async Task<JsonObject> OnPromptAsync(string prompt, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _expected, null) is not null)
        {
            _submitted.TrySetResult();
            return [];
        }

        if (_turnActive)
        {
            return [];
        }

        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _turnAnswer = answer;
        Emit(new AgentEvent(AgentEventKind.TurnRequested)
        {
            Text = prompt,
        });
        string? refusal;
        try
        {
            refusal = await answer.Task.WaitAsync(TimeSpan.FromSeconds(HookSeconds - 2), _time, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            refusal = "KanbanShift did not answer. Send the message again.";
        }

        if (refusal is not null)
        {
            return new JsonObject
            {
                ["decision"] = "block",
                ["reason"] = refusal,
            };
        }

        BeginTurn();
        return [];
    }

    private async Task<JsonObject> OnPermissionAsync(JsonObject hook, CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("N");
        var waiting = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _approvals[id] = waiting;
        await ReadTranscriptAsync(ct).ConfigureAwait(false);
        Emit(new AgentEvent(AgentEventKind.ApprovalRequested)
        {
            RequestId = id,
            ToolName = Str(hook["tool_name"]),
            CallId = Str(hook["tool_use_id"]),
            Input = hook["tool_input"]?.DeepClone(),
            Description = Str(hook["tool_input"]?["description"]),
        });
        try
        {
            return await waiting.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Claude closed the request: the user answered in the terminal.
            _approvals.TryRemove(id, out _);
            Emit(new AgentEvent(AgentEventKind.ApprovalAnswered)
            {
                RequestId = id,
            });
            return [];
        }
    }

    private void FollowHook(JsonObject hook)
    {
        if (Str(hook["transcript_path"]) is { } path && path != _transcript)
        {
            // The first hook, or a new conversation after /clear.
            Follow(path, _transcript is null && _spec.ResumeCliSessionId is not null && File.Exists(path) ? new FileInfo(path).Length : 0);
        }

        if (Str(hook["session_id"]) is { } id && id != CliSessionId)
        {
            CliSessionId = id;
            Emit(new AgentEvent(AgentEventKind.Started)
            {
                CliSessionId = id,
                Model = _spec.Model,
            });
        }
    }

    private void Follow(string path, long offset)
    {
        _transcript = path;
        _tail = new TranscriptTail(path, offset);
    }

    private void Wake() => _ = Task.Run(() => ReadTranscriptAsync(_life.Token), CancellationToken.None);

    private async Task PollAsync()
    {
        using var timer = new PeriodicTimer(PollTime, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(_life.Token).ConfigureAwait(false))
            {
                if (_turnActive)
                {
                    await ReadTranscriptAsync(_life.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The chat ended.
        }
    }

    /// <summary>Reports the new lines of the transcript. Returns true when they hold the end of the turn.</summary>
    private async Task<bool> ReadTranscriptAsync(CancellationToken ct)
    {
        if (_tail is not { } tail)
        {
            return false;
        }

        var ended = false;
        try
        {
            await _reading.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }

        try
        {
            var lines = await tail.ReadAsync(ct).ConfigureAwait(false);
            foreach (var e in lines.SelectMany(_decoder.Decode))
            {
                if (e.Kind == AgentEventKind.TurnCompleted)
                {
                    ended = true;
                    EndTurn(e.Status!);
                    continue;
                }

                if (e.Kind == AgentEventKind.Usage && e.Usage is JsonObject usage)
                {
                    AddUsage(usage);
                    continue;
                }

                if (e is { Kind: AgentEventKind.ToolCompleted, CallId: { } call })
                {
                    _tools.TryRemove(call, out _);
                }

                Emit(e);
            }

            if (lines.Count > 0)
            {
                await SaveAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            _log.LogDebug("Transcript of {Session}: {Reason}", _spec.SessionId, ex.Message);
        }
        finally
        {
            _reading.Release();
        }

        return ended;
    }

    private Task SaveAsync() =>
        _program.SaveStateAsync(JsonSerializer.Serialize(new State(CliSessionId!, _token, _transcript, _tail?.Offset ?? 0, _turnActive, !_approvals.IsEmpty)));

    /// <summary>The hook comes before Claude wrote the last lines, so wait for them.</summary>
    private async Task FinishTurnAsync(string status, string? code, string? text)
    {
        var started = _time.GetTimestamp();
        while (_turnActive && _time.GetElapsedTime(started) < EndTime && !_life.IsCancellationRequested)
        {
            if (code is null && await ReadTranscriptAsync(_life.Token).ConfigureAwait(false))
            {
                return;
            }

            if (code is not null)
            {
                await ReadTranscriptAsync(_life.Token).ConfigureAwait(false);
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), _time, CancellationToken.None).ConfigureAwait(false);
        }

        EndTurn(status, code, text);
    }

    private void BeginTurn()
    {
        _usage = [];
        _turnActive = true;
    }

    private void EndTurn(string status, string? code = null, string? text = null)
    {
        lock (_approvals)
        {
            if (!_turnActive)
            {
                return;
            }

            _turnActive = false;
        }

        if (status != "completed")
        {
            _tools.Clear();
        }

        Emit(new AgentEvent(AgentEventKind.TurnCompleted)
        {
            Status = status,
            Code = code,
            Text = text,
            IsError = status == "failed",
            Usage = new JsonObject
            {
                ["usage"] = _usage.DeepClone(),
                ["contextUsage"] = _contextUsage?.DeepClone(),
                ["contextWindow"] = _contextWindow?.DeepClone(),
            },
        });
        _ = Task.Run(SaveAsync, CancellationToken.None);
    }

    /// <summary>The turn counts every request; the last one tells how full the context is.</summary>
    private void AddUsage(JsonObject usage)
    {
        _contextUsage = usage;
        foreach (var (key, value) in usage)
        {
            if (value is JsonValue number && number.TryGetValue<long>(out var count))
            {
                _usage[key] = count + (_usage[key]?.GetValue<long>() ?? 0);
            }
        }
    }

    private async Task WatchExitAsync()
    {
        var exitCode = await _program.Exited.ConfigureAwait(false);
        await ReadTranscriptAsync(CancellationToken.None).ConfigureAwait(false);
        End(exitCode);
    }

    private void End(int? exitCode)
    {
        if (Interlocked.Exchange(ref _ended, 1) == 1)
        {
            return;
        }

        _life.Cancel();
        _hooks.Forget(_spec.SessionId);
        foreach (var (_, waiting) in _approvals)
        {
            waiting.TrySetResult([]);
        }

        if (!_left)
        {
            Array.ForEach(_files, PrivateFile.Delete);
        }

        _events.Writer.TryWrite(new AgentEvent(AgentEventKind.Exited)
        {
            ExitCode = exitCode,
        });
        _events.Writer.TryComplete();
    }

    private void Emit(AgentEvent e) => _events.Writer.TryWrite(e);

    public async Task LeaveAsync()
    {
        _left = true;
        await SaveAsync().ConfigureAwait(false);
        End(null);
    }

    public async ValueTask DisposeAsync()
    {
        if (_left)
        {
            return;
        }

        await _program.StopAsync().ConfigureAwait(false);
        End(null);
    }
}
