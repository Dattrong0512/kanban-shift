using System.Net.Sockets;
using System.Text;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Modules.BrowserQa.Contracts;

namespace KanbanShift.Modules.BrowserQa;

/// <summary>The project's own app, started with the approved command inside a Job Object (D9). Disposing stops the whole tree.</summary>
internal sealed class QaApp : IAsyncDisposable
{
    private const int MaxLog = 256 * 1024;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(300);

    private readonly ManagedProcess _process;
    private readonly Lock _lock = new();
    private readonly StringBuilder _log = new();

    private QaApp(ManagedProcess process)
    {
        _process = process;
        _ = PumpAsync(process.Process.StandardOutput);
        _ = PumpAsync(process.Process.StandardError);
    }

    /// <summary>The last 256 KB of output, not redacted yet.</summary>
    public string Log
    {
        get
        {
            lock (_lock)
            {
                return _log.ToString();
            }
        }
    }

    /// <param name="launcher">Starts the command.</param>
    /// <param name="command">The approved command.</param>
    /// <param name="directory">Where it runs.</param>
    /// <param name="environment">The parameters of the application. They may hold secrets.</param>
    /// <param name="ct">Stops the start.</param>
    public static async Task<QaApp> StartAsync(ProcessLauncher launcher, string command, string directory, IReadOnlyDictionary<string, string> environment,
        CancellationToken ct)
    {
        try
        {
            return new QaApp(await launcher.StartAsync(new ProcessSpec(Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe", [], directory,
                "browserQaApp", environment, RedirectStdin: false, NewProcessGroup: true, RawArguments: $"/d /s /c \"{command}\""), ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            throw new BrowserQaException("app_failed", "The start command could not run.");
        }
    }

    /// <summary>True when something already listens there. Testing it would test another program than the ticket's code.</summary>
    public static async Task<bool> AnswersAsync(Uri url, CancellationToken ct)
    {
        using var client = new TcpClient();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await client.ConnectAsync(url.DnsSafeHost, url.Port, limit.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is SocketException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return false;
        }
    }

    /// <summary>Waits for any HTTP answer. A start command that ends with an error stops the wait at once.</summary>
    public async Task WaitUntilReadyAsync(Uri url, TimeSpan timeout, CancellationToken ct)
    {
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
        };
        using var http = new HttpClient(handler);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            while (true)
            {
                if (_process.Process.HasExited && _process.Process.ExitCode != 0)
                {
                    throw new BrowserQaException("app_failed", $"The start command ended with exit code {_process.Process.ExitCode}. {Tail()}".TrimEnd());
                }

                try
                {
                    using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
                    return;
                }
                catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError)
                {
                    // It answers with a development certificate that this computer does not trust.
                    return;
                }
                catch (HttpRequestException)
                {
                    // Not listening yet.
                }

                await Task.Delay(PollInterval, limit.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BrowserQaException("app_not_ready", $"The app did not answer at {url} within {timeout.TotalSeconds:0} seconds. {Tail()}".TrimEnd());
        }
    }

    public string Tail()
    {
        var text = Log.Trim();
        return text.Length == 0 ? "" : "Last output: " + (text.Length > 600 ? "…" + text[^600..] : text);
    }

    private async Task PumpAsync(StreamReader reader)
    {
        var buffer = new char[4096];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                lock (_lock)
                {
                    _log.Append(buffer, 0, read);
                    if (_log.Length > MaxLog)
                    {
                        _log.Remove(0, _log.Length - MaxLog);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Process killed: keep what was read.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _process.StopAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        await _process.DisposeAsync().ConfigureAwait(false);
    }
}
