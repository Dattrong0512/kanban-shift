using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using KanbanShift.Infrastructure.Windows;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Infrastructure.Terminals;

/// <summary>
/// Starts and finds the terminal daemon (D41): a Node program that owns the terminals, so they go on when this app stops, crashes or updates.
/// It is there only in KanbanShift Desktop; without its files terminals run in this process.
/// </summary>
/// <param name="folder">Where the daemon is. Null: look at <see cref="FolderVariable"/>, then next to the folder of this program.</param>
public sealed class TerminalDaemon(AppPaths paths, ILogger<TerminalDaemon> log, string? folder = null) : IAsyncDisposable
{
    /// <summary>The folder with <c>daemon.cjs</c>. For development and tests; an installed app finds it next to its own folder.</summary>
    public const string FolderVariable = "KANBANSHIFT_TERMINAL_DAEMON";

    private static readonly TimeSpan StartTime = TimeSpan.FromSeconds(15);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, DaemonTerminal> _terminals = new(StringComparer.Ordinal);
    private readonly Files? _files = Locate(folder ?? Environment.GetEnvironmentVariable(FolderVariable));
    private DaemonConnection? _connection;
    private bool _disposed;

    private sealed record Files(string Node, string Script);

    /// <summary>False means: run terminals in this process.</summary>
    public bool IsInstalled => _files is not null;

    /// <summary>True: the terminals end when this app ends.</summary>
    internal bool EndWithApp { get; set; }

    private string StateFolder => Path.Combine(paths.Runtime, "terminals");

    /// <summary>The programs that still run in the daemon, also those that an earlier run of this app started. Never starts a daemon.</summary>
    internal async Task<IReadOnlyList<DaemonSession>> ListAsync(CancellationToken ct = default)
    {
        var connection = await ConnectAsync(start: false, ct).ConfigureAwait(false);
        return connection is null ? [] : await connection.ListAsync(ct).ConfigureAwait(false);
    }

    internal async Task<DaemonTerminal> StartAsync(ConPtySpec spec, string? owner, string? meta, bool plain, Action<ReadOnlyMemory<byte>> onOutput,
        Action<int?>? onExited, CancellationToken ct = default)
    {
        var connection = await ConnectAsync(start: true, ct).ConfigureAwait(false)
            ?? throw new TerminalDaemonException("start_failed", "The terminal service could not start.");
        var id = spec.SessionId ?? Ulid.NewUlid();
        var environment = new JsonObject();
        foreach (var (key, value) in plain ? Processes.ChildEnvironment.Build(spec.InjectEnvironment) : ConPtyLauncher.BuildTerminalEnvironment(spec.InjectEnvironment))
        {
            environment[key] = value;
        }

        var (file, arguments) = CommandOf(spec, plain);
        var result = await connection.RequestAsync("start", new JsonObject
        {
            ["sessionId"] = id,
            ["kind"] = plain ? "process" : "pty",
            ["file"] = file,
            ["args"] = arguments,
            ["cwd"] = spec.WorkingDirectory,
            ["env"] = environment,
            ["cols"] = Math.Clamp(spec.Cols, (short)20, (short)500),
            ["rows"] = Math.Clamp(spec.Rows, (short)5, (short)200),
            ["owner"] = owner,
            ["meta"] = meta,
        }, ct).ConfigureAwait(false) as JsonObject ?? throw new InvalidDataException("The terminal daemon sent no session.");
        var terminal = new DaemonTerminal(this, id, DaemonConnection.ReadSession(result).Pid, 0, onOutput, onExited);
        await FollowAsync(connection, terminal, 0, ct).ConfigureAwait(false);
        return terminal;
    }

    /// <summary>
    /// Follows a program that an earlier run of this app started. <paramref name="onOutput"/> gets the kept output first; when the beginning is gone it
    /// starts with a snapshot of the screen.
    /// </summary>
    internal async Task<DaemonTerminal?> AdoptAsync(string sessionId, Action<ReadOnlyMemory<byte>> onOutput, Action<int?>? onExited, CancellationToken ct = default)
    {
        var connection = await ConnectAsync(start: false, ct).ConfigureAwait(false);
        var session = connection is null ? null : (await connection.ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(s => s.SessionId == sessionId);
        if (session is null)
        {
            return null;
        }

        var terminal = new DaemonTerminal(this, sessionId, session.Pid, 0, onOutput, onExited);
        await FollowAsync(connection!, terminal, 0, ct).ConfigureAwait(false);
        return terminal;
    }

    internal async Task SetMetaAsync(string sessionId, string meta, CancellationToken ct = default)
    {
        if (await ConnectAsync(start: false, ct).ConfigureAwait(false) is { } connection)
        {
            await connection.SetMetaAsync(sessionId, meta, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Ends a program that nobody follows.</summary>
    internal async Task EndAsync(string sessionId)
    {
        try
        {
            await RequestAsync("kill", sessionId).ConfigureAwait(false);
            await RequestAsync("forget", sessionId).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TerminalDaemonException or TimeoutException)
        {
            log.LogDebug("Ending {Session}: {Reason}", sessionId, ex.Message);
        }
    }

    /// <summary>Ends every program and the daemon itself.</summary>
    public async Task StopAllAsync(CancellationToken ct = default)
    {
        if (await ConnectAsync(start: false, ct).ConfigureAwait(false) is not { } connection)
        {
            return;
        }

        try
        {
            await connection.RequestAsync("shutdown", new JsonObject
            {
                ["force"] = true,
            }, ct).ConfigureAwait(false);
        }
        catch (TerminalDaemonException ex) when (ex.Code == "gone")
        {
            // It ended before it could answer.
        }
    }

    internal async Task SendAsync(string sessionId, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        if (_connection is { } connection)
        {
            await connection.SendInputAsync(sessionId, bytes, ct).ConfigureAwait(false);
        }
    }

    internal async Task RequestAsync(string method, string sessionId, JsonObject? more = null)
    {
        if (_connection is not { } connection)
        {
            return;
        }

        var parameters = more ?? [];
        parameters["sessionId"] = sessionId;
        await connection.RequestAsync(method, parameters).ConfigureAwait(false);
    }

    internal void Unfollow(string sessionId) => _terminals.TryRemove(sessionId, out _);

    public async ValueTask DisposeAsync()
    {
        if (EndWithApp && !_disposed)
        {
            try
            {
                await StopAllAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TerminalDaemonException or TimeoutException or IOException)
            {
                log.LogWarning("The terminal service did not stop: {Reason}", ex.Message);
            }
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            _terminals.Clear();
            if (_connection is { } connection)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }

            _connection = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task FollowAsync(DaemonConnection connection, DaemonTerminal terminal, long afterOffset, CancellationToken ct)
    {
        _terminals[terminal.SessionId] = terminal;
        try
        {
            var attached = await connection.AttachAsync(terminal.SessionId, afterOffset, ct).ConfigureAwait(false);
            terminal.Attached(attached);
        }
        catch
        {
            Unfollow(terminal.SessionId);
            throw;
        }
    }

    private async Task<DaemonConnection?> ConnectAsync(bool start, CancellationToken ct)
    {
        if (_files is null)
        {
            return null;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_connection is not null)
            {
                return _connection;
            }

            var connection = await DaemonConnection.TryConnectAsync(StateFolder, ct).ConfigureAwait(false);
            if (connection is null && start)
            {
                connection = await StartDaemonAsync(_files, ct).ConfigureAwait(false);
            }

            if (connection is null)
            {
                return null;
            }

            connection.Output = (id, offset, bytes) => _terminals.GetValueOrDefault(id)?.Receive(offset, bytes);
            connection.Exited = (id, code) => _terminals.GetValueOrDefault(id)?.End(code);
            connection.Lost = () => _ = Task.Run(() => ReconnectAsync(connection));
            connection.Listen();
            _connection = connection;
            return connection;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<DaemonConnection?> StartDaemonAsync(Files files, CancellationToken ct)
    {
        Directory.CreateDirectory(StateFolder);
        var pid = DetachedProcessLauncher.StartInBackground(files.Node, [files.Script, "--state", StateFolder], StateFolder);
        log.LogInformation("Started the terminal service (process {Pid}).", pid);
        var deadline = Environment.TickCount64 + (long)StartTime.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            await Task.Delay(50, ct).ConfigureAwait(false);
            if (await DaemonConnection.TryConnectAsync(StateFolder, ct).ConfigureAwait(false) is { } connection)
            {
                return connection;
            }
        }

        log.LogWarning("The terminal service did not answer after it was started.");
        return null;
    }

    /// <summary>The connection broke. When the daemon still runs, every terminal goes on where it was; otherwise all of them ended.</summary>
    private async Task ReconnectAsync(DaemonConnection lost)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || _connection != lost)
            {
                return;
            }

            _connection = null;
        }
        finally
        {
            _gate.Release();
        }

        await lost.DisposeAsync().ConfigureAwait(false);
        var terminals = _terminals.Values.ToList();
        DaemonConnection? connection = null;
        try
        {
            connection = await ConnectAsync(start: false, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TerminalDaemonException or ObjectDisposedException)
        {
            log.LogWarning("The terminal service is gone: {Reason}", ex.Message);
        }

        foreach (var terminal in terminals)
        {
            if (connection is null)
            {
                terminal.End(null);
                continue;
            }

            try
            {
                await FollowAsync(connection, terminal, terminal.Offset, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TerminalDaemonException or TimeoutException)
            {
                terminal.End(null);
            }
        }
    }

    private static (string File, JsonNode Arguments) CommandOf(ConPtySpec spec, bool plain)
    {
        if (!OperatingSystem.IsWindows())
        {
            return (spec.FileName, new JsonArray([.. spec.Arguments.Select(a => (JsonNode)a)]));
        }

        var (application, commandLine) = ConPtyLauncher.BuildProcessCommand(spec.FileName, spec.Arguments);
        if (application is null && plain)
        {
            return (spec.FileName, new JsonArray([.. spec.Arguments.Select(a => (JsonNode)a)]));
        }

        // Windows looks a bare name up in the folders of PATH. The daemon does not.
        var file = application ?? (Path.IsPathRooted(spec.FileName) ? spec.FileName : Diagnostics.CommandProbe.Find(Path.GetFileNameWithoutExtension(spec.FileName)) ?? spec.FileName);
        var quoted = application is null ? ConPtyLauncher.BuildCommandLine(spec.FileName, []) : $"\"{application}\"";
        return (file, commandLine[quoted.Length..].TrimStart(' '));
    }

    private static Files? Locate(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            var own = Path.GetDirectoryName(Environment.ProcessPath);
            folder = own is null ? null : Path.Combine(Path.GetDirectoryName(own) ?? own, "terminal-daemon");
        }

        if (folder is null || !File.Exists(Path.Combine(folder, "daemon.cjs")))
        {
            return null;
        }

        var node = Path.Combine(folder, OperatingSystem.IsWindows() ? "node.exe" : "node");
        var found = File.Exists(node) ? node : Diagnostics.CommandProbe.Find("node");
        return found is null ? null : new Files(found, Path.Combine(folder, "daemon.cjs"));
    }
}
