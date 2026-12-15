using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using PoC.ClaudeCode;

namespace PoC.Codex;

/// <summary>
/// JSON-RPC (newline-delimited, no "jsonrpc" field required) client for `codex app-server` over stdio.
/// Server→client requests (approvals) and notifications are delivered through <see cref="Inbound"/>.
/// </summary>
internal sealed class AppServerClient : IAsyncDisposable
{
    private readonly Process _process;
    private readonly JobObject _job = new();
    private readonly StreamWriter _transcript;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Dictionary<long, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly Channel<JsonObject> _inbound = Channel.CreateUnbounded<JsonObject>();
    private readonly StringBuilder _stderr = new();
    private readonly Task _pumpOut, _pumpErr;
    private long _nextId;

    public long PeakWorkingSetBytes { get; private set; }
    public TimeSpan Elapsed => _clock.Elapsed;
    public ChannelReader<JsonObject> Inbound => _inbound.Reader;
    public string Stderr { get { lock (_stderr) return _stderr.ToString(); } }

    private AppServerClient(Process p, string transcriptPath)
    {
        _process = p;
        Directory.CreateDirectory(Path.GetDirectoryName(transcriptPath)!);
        _transcript = new StreamWriter(transcriptPath, false, new UTF8Encoding(false)) { AutoFlush = true };
        _job.Assign(p);
        _pumpOut = Task.Run(PumpOut);
        _pumpErr = Task.Run(PumpErr);
    }

    public static AppServerClient Start(string exe, string cwd, IEnumerable<string> args, string transcript,
        IReadOnlyDictionary<string, string>? inject = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false),
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment.Clear();
        foreach (var (k, v) in CleanEnvironment.Build(inject)) psi.Environment[k] = v;
        return new AppServerClient(Process.Start(psi)!, transcript);
    }

    public async Task<JsonObject> RequestAsync(string method, JsonNode? @params, TimeSpan? timeout = null)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pending) _pending[id] = tcs;
        await WriteAsync(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = @params });
        var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout ?? TimeSpan.FromSeconds(60)));
        if (done != tcs.Task) throw new TimeoutException($"{method} timed out");
        return tcs.Task.Result;
    }

    public Task NotifyAsync(string method, JsonNode? @params = null) =>
        WriteAsync(new JsonObject { ["method"] = method, ["params"] = @params });

    public Task RespondAsync(JsonNode id, JsonNode result) =>
        WriteAsync(new JsonObject { ["id"] = id.DeepClone(), ["result"] = result });

    /// <summary>Wait for an inbound notification/request matching predicate; others go to onOther.</summary>
    public async Task<JsonObject?> WaitForAsync(Func<JsonObject, bool> match, TimeSpan timeout, Action<JsonObject>? onOther = null)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            while (await _inbound.Reader.WaitToReadAsync(cts.Token))
                while (_inbound.Reader.TryRead(out var m))
                {
                    if (match(m)) return m;
                    onOther?.Invoke(m);
                }
        }
        catch (OperationCanceledException) { }
        return null;
    }

    public void Note(string s) => Record("##", s);

    private async Task WriteAsync(JsonObject msg)
    {
        var line = msg.ToJsonString();
        Record("->", line);
        await _process.StandardInput.WriteLineAsync(line);
        await _process.StandardInput.FlushAsync();
    }

    private async Task PumpOut()
    {
        string? line;
        while ((line = await _process.StandardOutput.ReadLineAsync()) is not null)
        {
            try { _process.Refresh(); PeakWorkingSetBytes = Math.Max(PeakWorkingSetBytes, _process.PeakWorkingSet64); } catch { }
            Record("<-", line);
            JsonObject? obj;
            try { obj = JsonNode.Parse(line) as JsonObject; } catch { continue; }
            if (obj is null) continue;
            obj["_t_ms"] = _clock.ElapsedMilliseconds;
            var isResponse = obj.ContainsKey("id") && !obj.ContainsKey("method");
            if (isResponse && obj["id"] is JsonValue v && v.TryGetValue<long>(out var id))
            {
                TaskCompletionSource<JsonObject>? tcs;
                lock (_pending) _pending.Remove(id, out tcs);
                tcs?.TrySetResult(obj);
            }
            else
            {
                await _inbound.Writer.WriteAsync(obj);
            }
        }
        _inbound.Writer.TryComplete();
    }

    private async Task PumpErr()
    {
        string? line;
        while ((line = await _process.StandardError.ReadLineAsync()) is not null)
        {
            lock (_stderr) _stderr.AppendLine(Redactor.Apply(line));
            Record("e!", line);
        }
    }

    private void Record(string dir, string payload)
    {
        lock (_transcript) _transcript.WriteLine($"{_clock.ElapsedMilliseconds,7} {dir} {Redactor.Apply(payload)}");
    }

    public async ValueTask DisposeAsync()
    {
        try { _process.StandardInput.Close(); } catch { }
        await Task.WhenAny(_process.WaitForExitAsync(), Task.Delay(3000));
        try { if (!_process.HasExited) _job.Kill(); } catch { }
        await Task.WhenAny(Task.WhenAll(_pumpOut, _pumpErr), Task.Delay(2000));
        _job.Dispose();
        _process.Dispose();
        lock (_transcript) _transcript.Dispose();
    }
}
