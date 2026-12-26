using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace KanbanShift.Infrastructure.Terminals;

/// <summary>The terminal daemon refused a request.</summary>
public sealed class TerminalDaemonException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>What the daemon knows about one session.</summary>
/// <param name="Meta">What <see cref="DaemonConnection.SetMetaAsync"/> stored. Only this app reads it.</param>
internal sealed record DaemonSession(string SessionId, int Pid, long StartedAt, short Cols, short Rows, long EndOffset, int? ExitCode, bool Exited, string? Owner,
    string? Meta);

/// <param name="Snapshot">The screen as text with escape codes. Set only when bytes after the wanted offset are gone.</param>
internal sealed record DaemonAttachment(DaemonSession Session, long StartOffset, bool Truncated, string? Snapshot);

/// <summary>One authenticated connection to the terminal daemon (D41). Output and exits arrive in order on one reader.</summary>
internal sealed class DaemonConnection : IAsyncDisposable
{
    internal const int Protocol = 1;
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    private readonly Stream _stream;
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly CancellationTokenSource _closed = new();
    private long _nextId;
    private int _disposed;

    private DaemonConnection(Stream stream, int daemonPid)
    {
        _stream = stream;
        DaemonPid = daemonPid;
    }

    public int DaemonPid { get; }

    /// <summary>Session id, offset of the first byte, bytes. Called on the reader, so it must be quick.</summary>
    public Action<string, long, ReadOnlyMemory<byte>>? Output { get; set; }

    /// <summary>Session id, exit code. Comes after the last output.</summary>
    public Action<string, int?>? Exited { get; set; }

    /// <summary>The connection is gone, for whatever reason except <see cref="DisposeAsync"/>.</summary>
    public Action? Lost { get; set; }

    /// <summary>Null when no daemon answers there. A process that is there but cannot prove the token is an error, not "none".</summary>
    public static async Task<DaemonConnection?> TryConnectAsync(string stateFolder, CancellationToken ct)
    {
        var state = await ReadStateAsync(stateFolder, ct).ConfigureAwait(false);
        if (state is null)
        {
            return null;
        }

        var stream = await TryOpenAsync(state.Value.Endpoint, ct).ConfigureAwait(false);
        if (stream is null)
        {
            return null;
        }

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(HandshakeTimeout);
            await HandshakeAsync(stream, state.Value.Token, limit.Token).ConfigureAwait(false);
            return new DaemonConnection(stream, state.Value.Pid);
        }
        catch (Exception ex)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            if (ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                throw new TerminalDaemonException("no_answer", "The terminal service does not answer.");
            }

            if (ex is EndOfStreamException or IOException)
            {
                return null;
            }

            throw;
        }
    }

    /// <summary>Starts reading. Set the callbacks first.</summary>
    public void Listen() => _ = Task.Run(ReadLoopAsync);

    public async Task<JsonNode?> RequestAsync(string method, JsonObject parameters, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var answer = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = answer;
        try
        {
            if (_closed.IsCancellationRequested)
            {
                throw Gone();
            }

            await WriteAsync(DaemonFrame.EncodeJson(new JsonObject
            {
                ["id"] = id,
                ["method"] = method,
                ["params"] = parameters,
            }), ct).ConfigureAwait(false);
            return await answer.Task.WaitAsync(RequestTimeout, ct).ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public async Task<IReadOnlyList<DaemonSession>> ListAsync(CancellationToken ct = default)
    {
        var result = await RequestAsync("list", [], ct).ConfigureAwait(false);
        return [.. (result?["sessions"] as JsonArray ?? []).OfType<JsonObject>().Select(ReadSession)];
    }

    public async Task<DaemonAttachment> AttachAsync(string sessionId, long afterOffset, CancellationToken ct = default)
    {
        var result = await RequestAsync("attach", new JsonObject
        {
            ["sessionId"] = sessionId,
            ["afterOffset"] = afterOffset,
        }, ct).ConfigureAwait(false) as JsonObject ?? throw new InvalidDataException("The terminal daemon sent no session.");
        return new DaemonAttachment(
            ReadSession((JsonObject)result["session"]!),
            result["startOffset"]!.GetValue<long>(),
            result["truncated"]?.GetValue<bool>() ?? false,
            result["snapshot"]?.GetValue<string>());
    }

    public Task SetMetaAsync(string sessionId, string meta, CancellationToken ct = default) =>
        RequestAsync("setMeta", new JsonObject
        {
            ["sessionId"] = sessionId,
            ["meta"] = meta,
        }, ct);

    public Task SendInputAsync(string sessionId, ReadOnlyMemory<byte> bytes, CancellationToken ct = default) =>
        WriteAsync(DaemonFrame.EncodeInput(sessionId, bytes.Span), ct);

    public static DaemonSession ReadSession(JsonObject session) => new(
        session["sessionId"]!.GetValue<string>(),
        session["pid"]!.GetValue<int>(),
        session["startedAt"]?.GetValue<long>() ?? 0,
        (short)(session["cols"]?.GetValue<int>() ?? 0),
        (short)(session["rows"]?.GetValue<int>() ?? 0),
        session["endOffset"]?.GetValue<long>() ?? 0,
        session["exitCode"]?.GetValue<int>(),
        session["exited"]?.GetValue<bool>() ?? false,
        session["owner"]?.GetValue<string>(),
        session["meta"]?.GetValue<string>());

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        await _closed.CancelAsync().ConfigureAwait(false);
        await _stream.DisposeAsync().ConfigureAwait(false);
        FailPending();
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (await DaemonFrame.ReadAsync(_stream, _closed.Token).ConfigureAwait(false) is { } frame)
            {
                Dispatch(frame);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidDataException or JsonException)
        {
            // The daemon ended or sent something wrong. Both end this connection.
        }

        var lost = Volatile.Read(ref _disposed) == 0;
        await _closed.CancelAsync().ConfigureAwait(false);
        FailPending();
        if (lost)
        {
            Lost?.Invoke();
        }
    }

    private void Dispatch(DaemonFrame frame)
    {
        if (frame.Type == DaemonFrame.Output)
        {
            var (sessionId, offset, bytes) = frame.ReadOutput();
            Output?.Invoke(sessionId, offset, bytes);
            return;
        }

        if (frame.Type != DaemonFrame.Json)
        {
            return;
        }

        var message = frame.ReadJson();
        if (message["event"]?.GetValue<string>() == "exit")
        {
            Exited?.Invoke(message["sessionId"]!.GetValue<string>(), message["exitCode"]?.GetValue<int>());
            return;
        }

        if (message["id"]?.GetValue<long>() is not { } id || !_pending.TryRemove(id, out var answer))
        {
            return;
        }

        if (message["error"] is JsonObject error)
        {
            answer.TrySetException(new TerminalDaemonException(error["code"]?.GetValue<string>() ?? "invalid", error["message"]?.GetValue<string>() ?? "The terminal service refused."));
            return;
        }

        answer.TrySetResult(message["result"]);
    }

    private async Task WriteAsync(byte[] frame, CancellationToken ct)
    {
        await _write.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Half a frame would break everything after it, so a started write is never canceled.
            await _stream.WriteAsync(frame, CancellationToken.None).ConfigureAwait(false);
            await _stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            throw Gone();
        }
        finally
        {
            _write.Release();
        }
    }

    private void FailPending()
    {
        foreach (var id in _pending.Keys)
        {
            if (_pending.TryRemove(id, out var answer))
            {
                answer.TrySetException(Gone());
            }
        }
    }

    private static TerminalDaemonException Gone() => new("gone", "The terminal service stopped.");

    /// <summary>Both sides prove that they know the token. It is never sent, so a stranger on the same pipe name learns nothing.</summary>
    private static async Task HandshakeAsync(Stream stream, string token, CancellationToken ct)
    {
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        await stream.WriteAsync(DaemonFrame.EncodeJson(new JsonObject
        {
            ["hello"] = new JsonObject
            {
                ["protocol"] = Protocol,
                ["nonce"] = nonce,
            },
        }), ct).ConfigureAwait(false);
        var hello = (await ReadJsonAsync(stream, ct).ConfigureAwait(false))["hello"] as JsonObject;
        var theirs = hello?["nonce"]?.GetValue<string>();
        if (theirs is null || hello!["protocol"]?.GetValue<int>() != Protocol
            || !SameText(hello["proof"]?.GetValue<string>(), Proof(token, $"daemon:{nonce}:{theirs}")))
        {
            throw new TerminalDaemonException("not_trusted", "Another program answers as the terminal service.");
        }

        await stream.WriteAsync(DaemonFrame.EncodeJson(new JsonObject
        {
            ["auth"] = Proof(token, $"client:{nonce}:{theirs}"),
        }), ct).ConfigureAwait(false);
        if ((await ReadJsonAsync(stream, ct).ConfigureAwait(false))["ready"]?.GetValue<bool>() != true)
        {
            throw new TerminalDaemonException("not_trusted", "The terminal service refused the connection.");
        }
    }

    private static async Task<JsonObject> ReadJsonAsync(Stream stream, CancellationToken ct) =>
        (await DaemonFrame.ReadAsync(stream, ct).ConfigureAwait(false) ?? throw new EndOfStreamException()).ReadJson();

    private static string Proof(string token, string text) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(text)));

    private static bool SameText(string? a, string b) =>
        a is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static async Task<(string Endpoint, string Token, int Pid)?> ReadStateAsync(string stateFolder, CancellationToken ct)
    {
        try
        {
            var text = await File.ReadAllTextAsync(Path.Combine(stateFolder, "daemon.json"), ct).ConfigureAwait(false);
            return JsonNode.Parse(text) is JsonObject state
                   && state["endpoint"]?.GetValue<string>() is { Length: > 0 } endpoint
                   && state["token"]?.GetValue<string>() is { Length: > 0 } token
                ? (endpoint, token, state["pid"]?.GetValue<int>() ?? 0)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static async Task<Stream?> TryOpenAsync(string endpoint, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(endpoint), ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException)
            {
                socket.Dispose();
                return null;
            }
        }

        const string prefix = @"\\.\pipe\";
        if (!endpoint.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var pipe = new NamedPipeClientStream(".", endpoint[prefix.Length..], PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            return pipe;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            return null;
        }
    }
}
