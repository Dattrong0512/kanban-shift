using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Providers.Agents;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Providers.Gemini;

internal sealed class GeminiAcpRpcException(string method, int code, string message) : Exception($"{method}: {message} ({code})")
{
    public int Code { get; } = code;

    public string Detail { get; } = message;
}

/// <summary>
/// JSON-RPC 2.0 NDJSON transport over stdio for <c>gemini --acp</c>.
/// Notifications (<c>session/update</c>) and server requests (<c>session/request_permission</c>) are dispatched
/// synchronously in strict stdout arrival order before any subsequent response completes its pending caller,
/// eliminating races between trailing text chunks and <c>session/prompt</c> completion.
/// </summary>
internal sealed class GeminiAcpRpc : IAsyncDisposable
{
    private readonly ManagedProcess _process;
    private readonly SecretRedactor _redactor;
    private readonly ILogger _log;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly StringBuilder _stderr = new();
    private readonly Lock _stderrLock = new();
    private readonly Task _stderrReader;
    private Task? _reader;
    private long _nextId;
    private int _disposed;

    private GeminiAcpRpc(ManagedProcess process, SecretRedactor redactor, ILogger log)
    {
        _process = process;
        Background = new BackgroundProcesses(process);
        _redactor = redactor;
        _log = log;
        _stderrReader = Task.Run(DrainStderrAsync);
    }

    public BackgroundProcesses Background { get; }

    /// <summary>Starts reading stdout JSON-RPC frames in strict arrival order.</summary>
    public void StartReading(Action<JsonObject> onIncoming, Action<int?>? onClosed = null)
    {
        _reader ??= Task.Run(() => ReadLoopAsync(onIncoming, onClosed));
    }

    public string Stderr
    {
        get
        {
            lock (_stderrLock)
            {
                return _stderr.ToString().Trim();
            }
        }
    }

    public static async Task<GeminiAcpRpc> StartAsync(
        ProcessLauncher launcher,
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        string sessionId,
        IReadOnlyDictionary<string, string> environment,
        SecretRedactor redactor,
        ILogger log,
        CancellationToken ct)
    {
        var process = await launcher.StartAsync(
            new ProcessSpec(executable, arguments, workingDirectory, "agent", environment, SessionId: sessionId),
            ct).ConfigureAwait(false);
        return new GeminiAcpRpc(process, redactor, log);
    }

    public Task<JsonNode?> InitializeAsync(TimeSpan timeout, CancellationToken ct) =>
        RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = 1,
            ["clientCapabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject
            {
                ["name"] = "kanbanshift",
                ["title"] = "KanbanShift",
                ["version"] = typeof(GeminiAcpRpc).Assembly.GetName().Version?.ToString(3) ?? "1.0.0",
            },
        }, timeout, ct);

    public async Task<JsonNode?> RequestAsync(string method, JsonNode? parameters, TimeSpan timeout, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            var payload = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
            };
            if (parameters is not null)
            {
                payload["params"] = parameters;
            }

            await WriteAsync(payload).ConfigureAwait(false);
            var waitTask = timeout == Timeout.InfiniteTimeSpan
                ? tcs.Task.WaitAsync(ct)
                : tcs.Task.WaitAsync(timeout, ct);
            var result = await waitTask.ConfigureAwait(false);
            if (result is JsonObject obj && obj["__error"] is JsonObject error)
            {
                var code = error["code"] is JsonValue cv && cv.TryGetValue<int>(out var parsedCode) ? parsedCode : 0;
                var message = error["message"]?.GetValue<string>() ?? "ACP request failed.";
                throw new GeminiAcpRpcException(method, code, message);
            }

            return result;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public Task NotifyAsync(string method, JsonNode? parameters)
    {
        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
        };
        if (parameters is not null)
        {
            payload["params"] = parameters;
        }

        return WriteAsync(payload);
    }

    /// <summary>Replies to a server-initiated JSON-RPC request such as <c>session/request_permission</c>.</summary>
    public Task RespondAsync(JsonNode id, JsonNode result) =>
        WriteAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id.DeepClone(),
            ["result"] = result,
        });

    private async Task WriteAsync(JsonObject message)
    {
        var line = message.ToJsonString() + "\n";
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _process.Process.StandardInput.WriteAsync(line).ConfigureAwait(false);
            await _process.Process.StandardInput.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            throw new GeminiAcpRpcException("write", -1, "Gemini CLI ACP process is not running: " + ex.Message);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadLoopAsync(Action<JsonObject> onIncoming, Action<int?>? onClosed)
    {
        var reader = _process.Process.StandardOutput;
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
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
                catch (JsonException)
                {
                    _log.LogDebug("Gemini CLI ACP wrote a non-JSON line.");
                    continue;
                }

                if (msg is null)
                {
                    continue;
                }

                var hasMethod = msg["method"] is not null;
                if (!hasMethod && msg["id"] is JsonValue idValue && idValue.TryGetValue<long>(out var id) && _pending.TryGetValue(id, out var tcs))
                {
                    var wrapped = msg["error"] is JsonObject error
                        ? new JsonObject
                        {
                            ["__error"] = error.DeepClone(),
                        }
                        : msg["result"]?.DeepClone();
                    tcs.TrySetResult(wrapped);
                    continue;
                }

                if (hasMethod)
                {
                    try
                    {
                        onIncoming(msg);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        _log.LogWarning(ex, "Gemini CLI ACP incoming frame handler threw an exception.");
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            _log.LogDebug("Gemini CLI ACP stdout closed: {Type}", ex.GetType().Name);
        }
        finally
        {
            int? exitCode = null;
            if (_process.Process.HasExited)
            {
                try
                {
                    exitCode = _process.Process.ExitCode;
                }
                catch (InvalidOperationException)
                {
                    // Process handle already closed.
                }
            }

            onClosed?.Invoke(exitCode);
            var exitDetail = string.IsNullOrWhiteSpace(Stderr) ? "Gemini CLI ACP process exited." : Stderr;
            foreach (var (_, tcs) in _pending)
            {
                tcs.TrySetException(new GeminiAcpRpcException("read", -1, exitDetail));
            }
        }
    }

    private async Task DrainStderrAsync()
    {
        try
        {
            while (await _process.Process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.Length == 0)
                {
                    continue;
                }

                var clean = _redactor.Redact(line);
                _log.LogDebug("gemini acp stderr: {Line}", clean);
                lock (_stderrLock)
                {
                    if (_stderr.Length < 4000)
                    {
                        if (_stderr.Length > 0)
                        {
                            _stderr.AppendLine();
                        }

                        _stderr.Append(clean);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Process exited.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _process.Process.StandardInput.Close();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Already closed.
        }

        try
        {
            await _process.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or ObjectDisposedException or InvalidOperationException)
        {
            // Job Object will terminate the full process tree below.
        }

        await _process.DisposeAsync().ConfigureAwait(false);
        try
        {
            var readerTask = _reader ?? Task.CompletedTask;
            await Task.WhenAll(readerTask, _stderrReader).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Streams already closed.
        }

        _writeLock.Dispose();
    }
}
