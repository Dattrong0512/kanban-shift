using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Providers.Codex;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Terminals.Contracts;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Providers.Agents.Terminal;

/// <summary>
/// D42: the chat of a Codex conversation whose server runs in the terminal service. The chat and the Codex terminal are two clients of that server, so
/// both show the same turns and nothing is typed by the app.
/// </summary>
internal sealed class CodexTerminalAgent : IAgentSession
{
    /// <summary>The first version whose shared server was tested. Older ones keep the chat without a terminal.</summary>
    public static readonly Version MinimumVersion = new(0, 180, 0);

    private const string TokenVariable = "KANBANSHIFT_CODEX_TOKEN";
    private static readonly TimeSpan ConnectTime = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RequestTime = TimeSpan.FromSeconds(60);

    private readonly Channel<AgentEvent> _events = Channel.CreateUnbounded<AgentEvent>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ITerminalPrograms _programs;
    private AgentSessionSpec _spec;
    private readonly ILogger _log;
    private readonly ITerminalProgram _server;
    private readonly CodexAgent _agent;
    private readonly string _codexHome;
    private readonly State _start;
    private readonly SemaphoreSlim _opening = new(1, 1);
    private ITerminalProgram? _terminal;
    private volatile bool _turnActive;
    private volatile bool _left;

    private CodexTerminalAgent(ITerminalPrograms programs, AgentSessionSpec spec, ITerminalProgram server, CodexAgent agent, string codexHome, State start,
        ILogger log)
    {
        _programs = programs;
        _spec = spec;
        _server = server;
        _agent = agent;
        _codexHome = codexHome;
        _start = start;
        _turnActive = start.TurnActive;
        _log = log;
    }

    private sealed record State(string Address, string Token, string? McpToken, string? ThreadId = null, string? TurnId = null, int ReportedItems = 0,
        bool TurnActive = false);

    public AgentCapabilities Capabilities => CodexAgent.Caps;

    public string? CliSessionId => _agent.CliSessionId;

    public ChannelReader<AgentEvent> Events => _events.Reader;

    public bool OutlivesApp => true;

    public bool TurnActive => _turnActive;

    public bool HasBackgroundWork => _agent.HasBackgroundWork;

    public static string ServerId(string sessionId) => sessionId + ".server";

    public static async Task<CodexTerminalAgent> StartAsync(ITerminalPrograms programs, AgentSessionSpec spec, string codexHome, SecretRedactor redactor,
        ILogger log, CancellationToken ct)
    {
        CodexRules.EnsureRulesFile(codexHome, spec.DisabledBuiltInRules);
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        redactor.RegisterScope("codex:" + spec.SessionId, token);
        var start = new State(string.Create(CultureInfo.InvariantCulture, $"ws://127.0.0.1:{FreePort()}"), token, spec.McpToken);
        var server = await StartProgramAsync(programs, spec, codexHome, start, ct).ConfigureAwait(false);
        try
        {
            var rpc = await ConnectAsync(start, server, ct).ConfigureAwait(false);
            var agent = await CodexAgent.OpenAsync(rpc, spec, log, ConnectTime, RequestTime, ct).ConfigureAwait(false);
            var result = new CodexTerminalAgent(programs, spec, server, agent, codexHome, start, log);
            await result.SaveAsync().ConfigureAwait(false);
            result.Run();
            if (spec.ResumeCliSessionId is not null)
            {
                result.OpenTerminal();
            }

            return result;
        }
        catch (Exception ex)
        {
            await server.StopAsync().ConfigureAwait(false);
            if (ex is IOException)
            {
                throw new AgentStartException("agent_error", "Codex could not start the session: " + ex.Message);
            }

            throw;
        }
    }

    public static async Task<CodexTerminalAgent?> ReattachAsync(ITerminalPrograms programs, AgentSessionSpec spec, string codexHome, SecretRedactor redactor,
        Action<string> restore, ILogger log, CancellationToken ct)
    {
        if (await programs.AdoptAsync(ServerId(spec.SessionId), _ => { }, ct).ConfigureAwait(false) is not { } server)
        {
            return null;
        }

        if (Read(server.State) is not { ThreadId: { } threadId } start)
        {
            await server.StopAsync().ConfigureAwait(false);
            return null;
        }

        redactor.RegisterScope("codex:" + spec.SessionId, start.Token);
        if (start.McpToken is { } token)
        {
            restore(token);
        }

        CodexAgent agent;
        try
        {
            var rpc = await ConnectAsync(start, server, ct).ConfigureAwait(false);
            agent = await CodexAgent.RejoinAsync(rpc, spec, threadId, start.TurnActive ? start.TurnId : null, start.ReportedItems, log, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or CodexRpcException or TimeoutException)
        {
            log.LogWarning("The Codex server of {Session} runs, but does not answer: {Reason}", spec.SessionId, ex.Message);
            await server.StopAsync().ConfigureAwait(false);
            return null;
        }

        var result = new CodexTerminalAgent(programs, spec, server, agent, codexHome, start, log)
        {
            _terminal = await programs.AdoptAsync(spec.SessionId, _ => { }, ct).ConfigureAwait(false),
        };
        result.Run();
        result.OpenTerminal();
        return result;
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

    private static async Task<CodexRpc> ConnectAsync(State start, ITerminalProgram server, CancellationToken ct) =>
        new(await CodexSocketTransport.ConnectAsync(new Uri(start.Address), start.Token, ConnectTime, server.Exited, ct).ConfigureAwait(false));

    private static Task<ITerminalProgram> StartProgramAsync(ITerminalPrograms programs, AgentSessionSpec spec, string codexHome, State start, CancellationToken ct) =>
        programs.StartAsync(
            Request(spec, codexHome, ServerId(spec.SessionId), ServerArguments(start.Address, start.Token), start) with
            {
                Visible = false,
            },
            _ => { },
            ct);

    private static TerminalProgramRequest Request(AgentSessionSpec spec, string codexHome, string id, IReadOnlyList<string> arguments, State start) => new(
        id,
        spec.Chat!.ProjectId,
        spec.Chat.TicketId,
        ProviderKind.Codex,
        spec.Profile.ProfileId,
        spec.Model,
        spec.Effort,
        spec.Mode != AgentMode.Write,
        start.ThreadId,
        spec.WorkspacePath,
        codexHome,
        spec.Profile.ExecutablePath,
        arguments,
        new Dictionary<string, string>
        {
            ["CODEX_HOME"] = codexHome,
            [TokenVariable] = start.Token,
        },
        JsonSerializer.Serialize(start));

    /// <summary>Only programs with the token can use the server. The command line shows no more than its hash.</summary>
    internal static List<string> ServerArguments(string address, string token) =>
    [
        "app-server",
        "--listen",
        address,
        "--ws-auth",
        "capability-token",
        "--ws-token-sha256",
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token))),
    ];

    /// <summary>The terminal asks no more and allows no more than the chat. Codex would otherwise use the user's own settings for turns typed there.</summary>
    internal static List<string> TerminalArguments(AgentSessionSpec spec, string address, string threadId)
    {
        var write = spec.Mode == AgentMode.Write;
        var args = new List<string>
        {
            "resume",
            threadId,
            "--remote",
            address,
            "--remote-auth-token-env",
            TokenVariable,
            "--cd",
            spec.WorkspacePath,
            "--sandbox",
            write ? "workspace-write" : "read-only",
            "-c",
            $"approval_policy=\"{CodexAgent.CliApprovalPolicy(spec.Mode, spec.ApprovalMode)}\"",
            "-c",
            "check_for_update_on_startup=false",
        };
        if (!string.IsNullOrWhiteSpace(spec.Model))
        {
            args.AddRange(["--model", spec.Model]);
        }

        if (EffortLevels.IsValid(spec.Effort))
        {
            args.AddRange(["-c", $"model_reasoning_effort=\"{spec.Effort}\""]);
        }

        return args;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private void Run() => _ = Task.Run(PumpAsync);

    private async Task PumpAsync()
    {
        int? exitCode = null;
        await foreach (var e in _agent.Events.ReadAllAsync().ConfigureAwait(false))
        {
            if (e.Kind == AgentEventKind.Exited)
            {
                exitCode = _server.Exited.IsCompletedSuccessfully ? _server.Exited.Result : null;
                continue;
            }

            if (e.Kind == AgentEventKind.TurnCompleted)
            {
                _turnActive = false;

                // Codex can open a conversation in its terminal only after the first message of it is on disk.
                OpenTerminal();
            }

            if (!_left)
            {
                _events.Writer.TryWrite(e);
            }

            if (e.Kind is AgentEventKind.TurnCompleted or AgentEventKind.MessageCompleted or AgentEventKind.ToolCompleted)
            {
                await SaveAsync().ConfigureAwait(false);
            }
        }

        if (!_left)
        {
            // Without its connection the chat cannot go on, so nothing may work on unseen.
            await _server.StopAsync().ConfigureAwait(false);
        }

        _events.Writer.TryWrite(new AgentEvent(AgentEventKind.Exited)
        {
            ExitCode = exitCode,
        });
        _events.Writer.TryComplete();
    }

    /// <summary>Also opens it again when the user left Codex in the terminal.</summary>
    private void OpenTerminal() => _ = Task.Run(async () =>
    {
        await _opening.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_left || _server.Exited.IsCompleted || _terminal is { Exited.IsCompleted: false } || CliSessionId is not { } threadId)
            {
                return;
            }

            _terminal = await _programs.StartAsync(
                Request(_spec, _codexHome, _spec.SessionId, TerminalArguments(_spec, _start.Address, threadId), _start) with
                {
                    CliSessionId = threadId,
                    Owner = _server.Id,
                    State = null,
                },
                _ => { }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The chat works without its terminal.
            _log.LogWarning("Could not open the Codex terminal of {Session}: {Reason}", _spec.SessionId, ex.Message);
        }
        finally
        {
            _opening.Release();
        }
    });

    private Task SaveAsync() => _server.SaveStateAsync(JsonSerializer.Serialize(_start with
    {
        ThreadId = CliSessionId,
        TurnId = _agent.TurnId,
        ReportedItems = _agent.ReportedItems,
        TurnActive = _turnActive,
    }));

    public async Task SendAsync(string text, CancellationToken ct = default)
    {
        _turnActive = true;
        await _agent.SendAsync(text, ct).ConfigureAwait(false);
        await SaveAsync().ConfigureAwait(false);
    }

    public async Task AnswerTurnAsync(string? refusal, CancellationToken ct = default)
    {
        if (refusal is null)
        {
            _turnActive = true;
            await SaveAsync().ConfigureAwait(false);
        }

        await _agent.AnswerTurnAsync(refusal, ct).ConfigureAwait(false);
    }

    public Task SteerAsync(string text, CancellationToken ct = default) => _agent.SteerAsync(text, ct);

    public Task InterruptAsync(CancellationToken ct = default) => _agent.InterruptAsync(ct);

    public Task ResolveApprovalAsync(string requestId, ApprovalDecision decision, string? reason, CancellationToken ct = default) =>
        _agent.ResolveApprovalAsync(requestId, decision, reason, ct);

    public async Task SetApprovalModeAsync(ApprovalMode mode, CancellationToken ct = default)
    {
        await _agent.SetApprovalModeAsync(mode, ct).ConfigureAwait(false);
        var changed = _spec.ApprovalMode != mode;
        _spec = _spec with
        {
            ApprovalMode = mode,
        };
        if (changed && _terminal is { Exited.IsCompleted: false } terminal)
        {
            // A turn typed in the terminal uses the level that the terminal started with.
            await terminal.StopAsync().ConfigureAwait(false);
            OpenTerminal();
        }
    }

    public Task<bool> UpdateSettingsAsync(string? model, bool updateModel, string? effort, bool updateEffort, CancellationToken ct = default) =>
        _agent.UpdateSettingsAsync(model, updateModel, effort, updateEffort, ct);

    public async Task LeaveAsync()
    {
        _left = true;
        await SaveAsync().ConfigureAwait(false);
        await _agent.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_left)
        {
            return;
        }

        await _agent.DisposeAsync().ConfigureAwait(false);
        await _server.StopAsync().ConfigureAwait(false);
    }
}
