using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using KanbanShift.Infrastructure.Processes;

namespace KanbanShift.Modules.Providers.Codex;

internal sealed class CodexRpcException(string method, int code, string message) : Exception($"{method}: {message} ({code})")
{
    public int Code { get; } = code;
}

/// <summary>
/// JSON-RPC with <c>codex app-server</c> (one message per line or frame, no "jsonrpc" field; PoC-Codex F2). Responses complete
/// pending requests; notifications and server requests (approvals) go to <see cref="Incoming"/>.
/// </summary>
internal sealed class CodexRpc : IAsyncDisposable
{
    private readonly CodexTransport _transport;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly Channel<JsonObject> _incoming = Channel.CreateUnbounded<JsonObject>();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Task _reader;
    private long _nextId;

    public CodexRpc(CodexTransport transport)
    {
        _transport = transport;
        _reader = Task.Run(ReadLoopAsync);
    }

    public ChannelReader<JsonObject> Incoming => _incoming.Reader;

    /// <summary>Null while the server runs, and when its end was not seen.</summary>
    public int? ExitCode => _transport.ExitCode;

    public static async Task<CodexRpc> StartAsync(ProcessLauncher launcher, string executable, string codexHome, string workingDirectory,
        string? sessionId, IReadOnlyDictionary<string, string>? extraEnvironment, CancellationToken ct)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["CODEX_HOME"] = codexHome,
        };
        if (extraEnvironment is not null)
        {
            foreach (var (k, v) in extraEnvironment)
            {
                env[k] = v;
            }
        }

        var process = await launcher.StartAsync(new ProcessSpec(executable, ["app-server"], workingDirectory, "agent", env, SessionId: sessionId), ct)
            .ConfigureAwait(false);
        return new CodexRpc(new CodexStdioTransport(process));
    }

    /// <summary>initialize + initialized handshake.</summary>
    public Task InitializeAsync(CancellationToken ct) => InitializeAsync(TimeSpan.FromSeconds(20), ct);

    public async Task InitializeAsync(TimeSpan timeout, CancellationToken ct)
    {
        await RequestAsync("initialize", new JsonObject
        {
            ["clientInfo"] = new JsonObject
            {
                ["name"] = "kanbanshift",
                ["title"] = "KanbanShift",
                ["version"] = typeof(CodexRpc).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
            },
        }, timeout, ct).ConfigureAwait(false);
        await NotifyAsync("initialized", null).ConfigureAwait(false);
    }

    public async Task<JsonNode?> RequestAsync(string method, JsonNode? parameters, TimeSpan timeout, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            await WriteAsync(new JsonObject
            {
                ["id"] = id,
                ["method"] = method,
                ["params"] = parameters,
            }).ConfigureAwait(false);
            var result = await tcs.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
            return result is JsonObject { } obj && obj["__error"] is JsonObject error
                ? throw new CodexRpcException(method, error["code"]?.GetValue<int>() ?? 0, error["message"]?.GetValue<string>() ?? "error")
                : result;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public Task NotifyAsync(string method, JsonNode? parameters) =>
        WriteAsync(new JsonObject
        {
            ["method"] = method,
            ["params"] = parameters,
        });

    /// <summary>Answers a server request (approval) by its id.</summary>
    public Task RespondAsync(JsonNode id, JsonNode result) =>
        WriteAsync(new JsonObject
        {
            ["id"] = id.DeepClone(),
            ["result"] = result,
        });

    private async Task WriteAsync(JsonObject message)
    {
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _transport.WriteAsync(message.ToJsonString()).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new CodexRpcException("write", -1, "codex app-server is not running: " + ex.Message);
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
            while (await _transport.ReadAsync().ConfigureAwait(false) is { } line)
            {
                if (line.Length == 0 || line[0] != '{')
                {
                    continue;
                }

                JsonObject? msg;
                try
                {
                    msg = JsonNode.Parse(line) as JsonObject;
                }
                catch (System.Text.Json.JsonException)
                {
                    continue;
                }

                if (msg is null)
                {
                    continue;
                }

                var hasMethod = msg["method"] is not null;
                if (!hasMethod && msg["id"] is JsonValue idValue && idValue.TryGetValue<long>(out var id) && _pending.TryGetValue(id, out var tcs))
                {
                    tcs.TrySetResult(msg["error"] is JsonObject error ? new JsonObject { ["__error"] = error.DeepClone() } : msg["result"]?.DeepClone());
                    continue;
                }

                if (hasMethod)
                {
                    _incoming.Writer.TryWrite(msg);
                }
            }
        }
        catch (IOException)
        {
            // process gone
        }
        catch (ObjectDisposedException)
        {
            // disposed
        }
        finally
        {
            _incoming.Writer.TryComplete();
            foreach (var (_, tcs) in _pending)
            {
                tcs.TrySetException(new CodexRpcException("read", -1, "codex app-server exited."));
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _transport.DisposeAsync().ConfigureAwait(false);
        try
        {
            await _reader.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }

        _writeLock.Dispose();
    }
}
