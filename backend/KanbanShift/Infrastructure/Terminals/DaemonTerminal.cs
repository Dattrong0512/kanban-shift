using System.Text;
using System.Text.Json.Nodes;

namespace KanbanShift.Infrastructure.Terminals;

/// <summary>A terminal whose program runs in the daemon. Output reaches the callback in order, without a lost or repeated byte.</summary>
internal sealed class DaemonTerminal(TerminalDaemon daemon, string sessionId, int pid, long offset, Action<ReadOnlyMemory<byte>> onOutput, Action<int?>? onExited)
    : ITerminalProcess
{
    private readonly Lock _lock = new();
    private readonly Queue<(long Offset, byte[] Bytes)> _early = new();
    private readonly TaskCompletionSource<int?> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _offset = offset;
    private bool _attached;
    private bool _left;
    private (bool Ended, int? ExitCode) _earlyEnd;

    public string SessionId => sessionId;

    public int Pid => pid;

    public int? ExitCode => _exited.Task.IsCompletedSuccessfully ? _exited.Task.Result : null;

    public bool HasExited => _exited.Task.IsCompleted;

    public bool OutlivesApp => true;

    /// <summary>The number of bytes received so far.</summary>
    public long Offset => Interlocked.Read(ref _offset);

    public Task WriteInputAsync(string text, CancellationToken ct = default) =>
        string.IsNullOrEmpty(text) || HasExited ? Task.CompletedTask : IgnoreGoneAsync(daemon.SendAsync(sessionId, Encoding.UTF8.GetBytes(text), ct));

    public void Resize(short cols, short rows) =>
        _ = IgnoreGoneAsync(daemon.RequestAsync("resize", sessionId, new JsonObject
        {
            ["cols"] = Math.Clamp(cols, (short)20, (short)500),
            ["rows"] = Math.Clamp(rows, (short)5, (short)200),
        }));

    public async Task KillAsync()
    {
        if (HasExited)
        {
            return;
        }

        await IgnoreGoneAsync(daemon.RequestAsync("kill", sessionId)).ConfigureAwait(false);
        try
        {
            await _exited.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            End(null);
        }
    }

    public async Task LeaveAsync()
    {
        lock (_lock)
        {
            _left = true;
        }

        daemon.Unfollow(sessionId);
        await IgnoreGoneAsync(daemon.RequestAsync("detach", sessionId)).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_left)
        {
            return;
        }

        await KillAsync().ConfigureAwait(false);
        daemon.Unfollow(sessionId);
        await IgnoreGoneAsync(daemon.RequestAsync("forget", sessionId)).ConfigureAwait(false);
    }

    /// <summary>The answer to "attach". Output can overtake it, because answers and output are handled on different threads.</summary>
    internal void Attached(DaemonAttachment attachment)
    {
        lock (_lock)
        {
            if (attachment.Snapshot is { Length: > 0 } snapshot)
            {
                onOutput(Encoding.UTF8.GetBytes(snapshot));
            }

            if (attachment.StartOffset > _offset)
            {
                Interlocked.Exchange(ref _offset, attachment.StartOffset);
            }

            _attached = true;
            while (_early.TryDequeue(out var chunk))
            {
                Deliver(chunk.Offset, chunk.Bytes);
            }
        }

        if (_earlyEnd.Ended)
        {
            End(_earlyEnd.ExitCode);
        }

        if (attachment.Session.Exited && attachment.Session.EndOffset <= Offset)
        {
            End(attachment.Session.ExitCode);
        }
    }

    internal void Receive(long start, ReadOnlyMemory<byte> bytes)
    {
        lock (_lock)
        {
            if (_left)
            {
                return;
            }

            if (!_attached)
            {
                _early.Enqueue((start, bytes.ToArray()));
                return;
            }

            Deliver(start, bytes);
        }
    }

    internal void End(int? exitCode)
    {
        lock (_lock)
        {
            if (!_attached)
            {
                // The output that came before the end is still waiting.
                _earlyEnd = (true, exitCode);
                return;
            }

            if (_left || !_exited.TrySetResult(exitCode))
            {
                return;
            }
        }

        onExited?.Invoke(exitCode);
    }

    private void Deliver(long start, ReadOnlyMemory<byte> bytes)
    {
        var known = _offset - start;
        if (known >= bytes.Length)
        {
            return;
        }

        var fresh = known > 0 ? bytes[(int)known..] : bytes;
        Interlocked.Exchange(ref _offset, start + bytes.Length);
        onOutput(fresh);
    }

    private static async Task IgnoreGoneAsync(Task request)
    {
        try
        {
            await request.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TerminalDaemonException or TimeoutException or OperationCanceledException)
        {
            // The program or the daemon is gone. The exit is reported on its own way.
        }
    }
}
