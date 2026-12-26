using System.Net.WebSockets;
using System.Text;
using KanbanShift.Infrastructure.Processes;

namespace KanbanShift.Modules.Providers.Codex;

/// <summary>Carries the messages of <see cref="CodexRpc"/>. A broken connection throws <see cref="IOException"/>.</summary>
internal abstract class CodexTransport : IAsyncDisposable
{
    public abstract int? ExitCode { get; }

    /// <summary>The next message, or null at the end.</summary>
    public abstract Task<string?> ReadAsync();

    /// <summary>Called by one writer at a time.</summary>
    public abstract Task WriteAsync(string message);

    public abstract ValueTask DisposeAsync();
}

/// <summary>A server that this app started and that ends with it.</summary>
internal sealed class CodexStdioTransport : CodexTransport
{
    private readonly ManagedProcess _process;

    public CodexStdioTransport(ManagedProcess process)
    {
        _process = process;
        _ = Task.Run(DrainStderrAsync);
    }

    public override int? ExitCode
    {
        get
        {
            try
            {
                return _process.Process.HasExited ? _process.Process.ExitCode : null;
            }
            catch (InvalidOperationException)
            {
                // Disposed.
                return null;
            }
        }
    }

    public override Task<string?> ReadAsync() => _process.Process.StandardOutput.ReadLineAsync();

    public override async Task WriteAsync(string message)
    {
        await _process.Process.StandardInput.WriteAsync(message + "\n").ConfigureAwait(false);
        await _process.Process.StandardInput.FlushAsync().ConfigureAwait(false);
    }

    private async Task DrainStderrAsync()
    {
        var buffer = new char[4096];
        try
        {
            while (await _process.Process.StandardError.ReadAsync(buffer).ConfigureAwait(false) > 0)
            {
                // Discarded: stderr may contain account details; protocol errors arrive as JSON-RPC errors.
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
    }

    public override async ValueTask DisposeAsync()
    {
        try
        {
            _process.Process.StandardInput.Close();
        }
        catch (IOException)
        {
        }

        try
        {
            await _process.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }

        await _process.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>D42: a server in the terminal service, shared with the Codex terminal of the same chat. Closing the connection does not end it.</summary>
internal sealed class CodexSocketTransport : CodexTransport
{
    private const int MaxMessage = 64 * 1024 * 1024;
    private static readonly TimeSpan CloseTime = TimeSpan.FromSeconds(2);
    private readonly ClientWebSocket _socket;
    private readonly byte[] _buffer = new byte[64 * 1024];

    private CodexSocketTransport(ClientWebSocket socket) => _socket = socket;

    public override int? ExitCode => null;

    /// <summary>Tries until the server listens.</summary>
    public static async Task<CodexSocketTransport> ConnectAsync(Uri address, string token, TimeSpan patience, Task stopped, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + (long)patience.TotalMilliseconds;
        while (true)
        {
            var socket = new ClientWebSocket();
            socket.Options.Proxy = null;
            socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
            try
            {
                await socket.ConnectAsync(address, ct).ConfigureAwait(false);
                return new CodexSocketTransport(socket);
            }
            catch (WebSocketException ex)
            {
                socket.Dispose();
                if (stopped.IsCompleted || Environment.TickCount64 > deadline)
                {
                    throw new IOException("codex app-server does not answer: " + ex.Message, ex);
                }
            }
            catch
            {
                socket.Dispose();
                throw;
            }

            await Task.Delay(100, ct).ConfigureAwait(false);
        }
    }

    public override async Task<string?> ReadAsync()
    {
        using var message = new MemoryStream();
        try
        {
            while (true)
            {
                var part = await _socket.ReceiveAsync(_buffer.AsMemory(), CancellationToken.None).ConfigureAwait(false);
                if (part.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                message.Write(_buffer, 0, part.Count);
                if (message.Length > MaxMessage)
                {
                    throw new IOException("codex app-server sent a message that is too large.");
                }

                if (part.EndOfMessage)
                {
                    return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or InvalidOperationException)
        {
            throw new IOException("The connection to codex app-server ended.", ex);
        }
    }

    public override async Task WriteAsync(string message)
    {
        try
        {
            await _socket.SendAsync(Encoding.UTF8.GetBytes(message).AsMemory(), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or InvalidOperationException)
        {
            throw new IOException("The connection to codex app-server ended.", ex);
        }
    }

    public override async ValueTask DisposeAsync()
    {
        try
        {
            using var limit = new CancellationTokenSource(CloseTime);
            await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or InvalidOperationException or OperationCanceledException)
        {
            // Already closed.
        }

        _socket.Abort();
        _socket.Dispose();
    }
}
