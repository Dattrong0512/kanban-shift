using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace PoC.ClaudeCode;

/// <summary>
/// One Claude Code headless process speaking NDJSON over stdio
/// (--input-format stream-json --output-format stream-json).
/// </summary>
internal sealed class ClaudeProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly JobObject _job = new();
    private readonly Channel<JsonObject> _events = Channel.CreateUnbounded<JsonObject>();
    private readonly StreamWriter _transcript;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Task _stdoutPump;
    private readonly Task _stderrPump;
    private readonly StringBuilder _stderr = new();

    public long PeakWorkingSetBytes { get; private set; }
    public int ProcessId => _process.Id;
    public TimeSpan Elapsed => _clock.Elapsed;

    private ClaudeProcess(Process process, string transcriptPath)
    {
        _process = process;
        Directory.CreateDirectory(Path.GetDirectoryName(transcriptPath)!);
        _transcript = new StreamWriter(transcriptPath, append: false, new UTF8Encoding(false)) { AutoFlush = true };
        _job.Assign(process);
        _stdoutPump = Task.Run(PumpStdoutAsync);
        _stderrPump = Task.Run(PumpStderrAsync);
    }

    public static ClaudeProcess Start(
        string exe, string workDir, IEnumerable<string> args, string transcriptPath,
        IReadOnlyDictionary<string, string>? injectEnv = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false),
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment.Clear();
        foreach (var (k, v) in CleanEnvironment.Build(injectEnv)) psi.Environment[k] = v;

        var p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start claude");
        return new ClaudeProcess(p, transcriptPath);
    }

    public async Task SendAsync(JsonObject message)
    {
        var line = message.ToJsonString();
        Record("->", line);
        await _process.StandardInput.WriteLineAsync(line);
        await _process.StandardInput.FlushAsync();
    }

    public Task SendUserTextAsync(string text) => SendAsync(new JsonObject
    {
        ["type"] = "user",
        ["message"] = new JsonObject { ["role"] = "user", ["content"] = text },
    });

    public void CloseInput() => _process.StandardInput.Close();

    /// <summary>Read events until one matches, or timeout. Non-matching events are passed to onEvent.</summary>
    public async Task<JsonObject?> WaitForAsync(Func<JsonObject, bool> match, TimeSpan timeout, Action<JsonObject>? onEvent = null)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            while (await _events.Reader.WaitToReadAsync(cts.Token))
            {
                while (_events.Reader.TryRead(out var ev))
                {
                    onEvent?.Invoke(ev);
                    if (match(ev)) return ev;
                }
            }
        }
        catch (OperationCanceledException) { }
        return null;
    }

    public async Task<int?> WaitForExitAsync(TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await _process.WaitForExitAsync(cts.Token);
            return _process.ExitCode;
        }
        catch (OperationCanceledException) { return null; }
    }

    public void KillTree() => _job.Kill();

    public string Stderr => _stderr.ToString();

    public void Note(string text) => Record("##", text);

    private async Task PumpStdoutAsync()
    {
        string? line;
        while ((line = await _process.StandardOutput.ReadLineAsync()) is not null)
        {
            SampleMemory();
            Record("<-", line);
            try
            {
                if (JsonNode.Parse(line) is JsonObject obj)
                {
                    obj["_t_ms"] = _clock.ElapsedMilliseconds;
                    await _events.Writer.WriteAsync(obj);
                }
            }
            catch (JsonException)
            {
                Record("!!", "non-json stdout line");
            }
        }
        _events.Writer.TryComplete();
    }

    private async Task PumpStderrAsync()
    {
        string? line;
        while ((line = await _process.StandardError.ReadLineAsync()) is not null)
        {
            lock (_stderr) _stderr.AppendLine(Redactor.Apply(line));
            Record("e!", line);
        }
    }

    private void SampleMemory()
    {
        try
        {
            _process.Refresh();
            PeakWorkingSetBytes = Math.Max(PeakWorkingSetBytes, _process.PeakWorkingSet64);
        }
        catch (InvalidOperationException) { }
    }

    private void Record(string dir, string payload)
    {
        lock (_transcript)
            _transcript.WriteLine($"{_clock.ElapsedMilliseconds,7} {dir} {Redactor.Apply(payload)}");
    }

    public async ValueTask DisposeAsync()
    {
        try { if (!_process.HasExited) _job.Kill(); } catch { /* already gone */ }
        await Task.WhenAny(Task.WhenAll(_stdoutPump, _stderrPump), Task.Delay(2000));
        _job.Dispose();
        _process.Dispose();
        lock (_transcript) _transcript.Dispose();
    }
}
