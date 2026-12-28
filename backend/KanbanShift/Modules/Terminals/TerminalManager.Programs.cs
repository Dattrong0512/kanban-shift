using System.Collections.Concurrent;
using KanbanShift.Infrastructure.Terminals;
using KanbanShift.Infrastructure.Windows;
using KanbanShift.Modules.Terminals.Contracts;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Terminals;

/// <summary>D42: the CLIs of chats. The user sees and uses them like any terminal; workspace, slot and MCP access belong to the chat.</summary>
internal sealed partial class TerminalManager
{
    private readonly ConcurrentDictionary<string, ChatProgram> _programs = new(StringComparer.Ordinal);

    bool ITerminalPrograms.Available => daemon.IsInstalled;

    async Task<IReadOnlyList<string>> ITerminalPrograms.ListAsync(CancellationToken ct)
    {
        try
        {
            return [.. (await daemon.ListAsync(ct).ConfigureAwait(false)).Where(s => !s.Exited).Select(s => s.SessionId)];
        }
        catch (TerminalDaemonException ex)
        {
            throw new TerminalException("not_running", ex.Message);
        }
    }

    async Task<ITerminalProgram> ITerminalPrograms.StartAsync(TerminalProgramRequest request, Action<ReadOnlyMemory<byte>> onOutput, CancellationToken ct)
    {
        if (_stopping)
        {
            throw new TerminalException("shutting_down", "KanbanShift is shutting down.");
        }

        var program = new ChatProgram(daemon, request.SessionId, request.State);
        var spec = new ConPtySpec(request.FileName, request.Arguments, request.WorkspacePath, "chat", 120, 32, request.Environment, SessionId: request.SessionId,
            WorkspaceId: request.TicketId ?? request.ProjectId);
        _programs[program.Id] = program;
        if (!request.Visible)
        {
            try
            {
                program.Process = await daemon.StartAsync(spec, request.Owner, request.State, plain: true, bytes => program.Receive(bytes, onOutput),
                    exitCode => EndProgram(program, exitCode), ct).ConfigureAwait(false);
                return program;
            }
            catch
            {
                _programs.TryRemove(program.Id, out _);
                throw;
            }
        }

        string? ticketKey;
        if (request.TicketId is { } ticketId)
        {
            var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) ?? throw new TerminalException("not_found", "Ticket not found.");
            ticketKey = ticket.IssueKey;
        }
        else
        {
            var project = await projects.GetAsync(request.ProjectId, ct).ConfigureAwait(false) ?? throw new TerminalException("not_found", "Project not found.");
            if (!PathsEqual(request.WorkspacePath, project.RepoPath))
            {
                throw new TerminalException("invalid_request", "A project chat terminal must run in the project's own folder.");
            }

            ticketKey = null;
        }

        var live = new LiveTerminal(
            request.SessionId,
            request.ProjectId,
            request.TicketId,
            ticketKey,
            TerminalKind.Chat,
            profile: null,
            request.Provider,
            request.ProfileId,
            request.Model,
            request.Effort,
            TerminalRole.Code,
            request.ReadOnly,
            request.ReadOnly ? TerminalPermissionMode.ReadOnly : TerminalPermissionMode.Default,
            request.CliSessionId,
            resumedFromSessionId: null,
            replacedTerminalId: null,
            request.WorkspacePath,
            request.CodexHome,
            spec.Cols,
            spec.Rows,
            Now(),
            options.ScrollbackCapacityBytes)
        {
            Status = TerminalStatus.Starting,
        };
        lock (_stateLock)
        {
            _terminals[live.Id] = live;
            TrackActiveLocked(live.TicketId, live.Id);
        }

        try
        {
            await store.InsertAsync(live.ToRecord(), ct).ConfigureAwait(false);
            live.OutputFlushTask = Task.Run(() => FlushOutputLoopAsync(live), CancellationToken.None);
            var process = await daemon.StartAsync(
                spec,
                request.Owner,
                request.State,
                plain: false,
                bytes =>
                {
                    OnProcessOutput(live, bytes);
                    program.Receive(bytes, onOutput);
                },
                exitCode => _ = Task.Run(() => FinishTerminalAsync(live, exitCode, errorDetail: null)),
                ct).ConfigureAwait(false);
            await RunningAsync(live, program, process).ConfigureAwait(false);
            return program;
        }
        catch (Exception ex)
        {
            await FinishTerminalAsync(live, exitCode: null, redactor.Redact(ex.Message)).ConfigureAwait(false);
            _programs.TryRemove(program.Id, out _);
            throw;
        }
    }

    async Task<ITerminalProgram?> ITerminalPrograms.AdoptAsync(string id, Action<ReadOnlyMemory<byte>> onOutput, CancellationToken ct)
    {
        var session = (await daemon.ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(s => s.SessionId == id);
        if (session is null || session.Exited)
        {
            return null;
        }

        var program = new ChatProgram(daemon, id, session.Meta);
        _programs[id] = program;
        if (await store.GetAsync(id, ct).ConfigureAwait(false) is not { Kind: TerminalKind.Chat } row)
        {
            program.Process = await daemon.AdoptAsync(id, bytes => program.Receive(bytes, onOutput), exitCode => EndProgram(program, exitCode), ct).ConfigureAwait(false);
            return program.Process is null ? null : program;
        }

        string? issueKey;
        if (row.TicketId is null)
        {
            if (await projects.GetAsync(row.ProjectId, ct).ConfigureAwait(false) is null)
            {
                return null;
            }

            issueKey = null;
        }
        else
        {
            issueKey = (await tickets.GetAsync(row.TicketId, ct).ConfigureAwait(false))?.IssueKey ?? row.TicketId;
        }

        var live = LiveTerminal.FromPersisted(row, issueKey, options.ScrollbackCapacityBytes, running: true);
        live.Cols = session.Cols;
        live.Rows = session.Rows;
        live.OutputFlushTask = Task.Run(() => FlushOutputLoopAsync(live), CancellationToken.None);
        lock (_stateLock)
        {
            _terminals[live.Id] = live;
            TrackActiveLocked(live.TicketId, live.Id);
        }

        var process = await daemon.AdoptAsync(
            id,
            bytes =>
            {
                OnProcessOutput(live, bytes);
                program.Receive(bytes, onOutput);
            },
            exitCode => _ = Task.Run(() => FinishTerminalAsync(live, exitCode, errorDetail: null)),
            ct).ConfigureAwait(false);
        if (process is null)
        {
            await FinishTerminalAsync(live, exitCode: null, errorDetail: null).ConfigureAwait(false);
            return null;
        }

        await RunningAsync(live, program, process).ConfigureAwait(false);
        return program;
    }

    private void EndProgram(ChatProgram program, int? exitCode)
    {
        _programs.TryRemove(KeyValuePair.Create(program.Id, program));
        program.End(exitCode);
    }

    private async Task RunningAsync(LiveTerminal live, ChatProgram program, DaemonTerminal process)
    {
        program.Process = process;
        TerminalDescriptor? started = null;
        lock (_stateLock)
        {
            if (Volatile.Read(ref live.FinishedFlag) == 0)
            {
                live.StartedAt ??= Now();
                live.Process = process;
                live.Status = TerminalStatus.Running;
                started = ToDescriptorWithResumeLocked(live);
            }
        }

        if (started is null)
        {
            await process.DisposeAsync().ConfigureAwait(false);
            return;
        }

        await TryPersistLifecycleAsync(live.Id, TerminalStatus.Running, live.CliSessionId, live.StartedAt, endedAt: null, exitCode: null, errorDetail: null)
            .ConfigureAwait(false);
        EmitLifecycle(started, "started", "Opened the terminal of the chat");
    }

    /// <summary>Lets the chats go on, then ends their programs that no chat took back.</summary>
    private async Task ReattachChatsAsync(IReadOnlyList<DaemonSession> running, CancellationToken ct)
    {
        await sessions.ReattachAsync(ct).ConfigureAwait(false);
        foreach (var session in running.Where(s => !_terminals.ContainsKey(s.SessionId) && !_programs.ContainsKey(s.SessionId)))
        {
            var row = await store.GetAsync(session.SessionId, ct).ConfigureAwait(false);
            if (row is null or { Kind: TerminalKind.Chat })
            {
                log.LogInformation("Ending {Program}: no chat uses it any more.", session.SessionId);
                await daemon.EndAsync(session.SessionId).ConfigureAwait(false);
            }
        }
    }

    private sealed class ChatProgram(TerminalDaemon daemon, string id, string? state) : ITerminalProgram
    {
        private static readonly byte[] PasteMode = "\e[?2004"u8.ToArray();
        private readonly TaskCompletionSource<int?> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<byte> _tail = [];

        public string Id => id;

        public string? State { get; private set; } = state;

        public DaemonTerminal? Process { get; set; }

        public Task<int?> Exited => _exited.Task;

        public bool AcceptsPaste { get; private set; }

        public Task WriteAsync(string text, CancellationToken ct = default) =>
            Process is { } process ? process.WriteInputAsync(text, ct) : throw new TerminalException("not_running", "Terminal is not running.");

        public async Task SaveStateAsync(string value, CancellationToken ct = default)
        {
            State = value;
            try
            {
                await daemon.SetMetaAsync(id, value, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TerminalDaemonException or TimeoutException)
            {
                // The program is ending; nobody needs its state any more.
            }
        }

        public Task StopAsync() => Process is { } process ? process.KillAsync() : Task.CompletedTask;

        public void End(int? exitCode) => _exited.TrySetResult(exitCode);

        public void Receive(ReadOnlyMemory<byte> bytes, Action<ReadOnlyMemory<byte>> next)
        {
            TrackPasteMode(bytes.Span);
            next(bytes);
        }

        /// <summary>The sequence can be cut in two, so the last bytes of the previous chunk are kept.</summary>
        private void TrackPasteMode(ReadOnlySpan<byte> bytes)
        {
            _tail.AddRange(bytes);
            var text = _tail.ToArray().AsSpan();
            for (var at = text.IndexOf(PasteMode); at >= 0 && at + PasteMode.Length < text.Length; at = text.IndexOf(PasteMode))
            {
                AcceptsPaste = text[at + PasteMode.Length] == (byte)'h';
                text = text[(at + PasteMode.Length + 1)..];
            }

            var keep = Math.Min(text.Length, PasteMode.Length);
            _tail.Clear();
            _tail.AddRange(text[^keep..]);
        }
    }
}
