using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using KanbanShift.Infrastructure.MacOs;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.BrowserQa.Contracts;

namespace KanbanShift.Modules.BrowserQa;

internal sealed record PlaywrightResult(bool Ok, string Output);

/// <summary>
/// One browser of one run, driven through the Playwright CLI. The CLI starts a background process that keeps the browser open between
/// commands; every command is started inside one Job Object (D9), so closing it ends that process and the browser too.
/// The browser runs without a profile, and every address except the allowed ones goes to a proxy that does not exist.
/// </summary>
internal sealed class PlaywrightBrowser : IAsyncDisposable
{
    private const int MaxOutput = 200_000;
    private const string DeadProxy = "http://127.0.0.1:1";
    private static readonly TimeSpan PipeGrace = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan EndLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan EndPoll = TimeSpan.FromMilliseconds(20);

    private readonly ProcessLauncher _launcher;
    private readonly PlaywrightCommand _command;
    private readonly TimeSpan _timeout;
    private readonly JobObject _job = new();
    private readonly Dictionary<string, string> _environment;
    private readonly string _configFile;
    private bool _closed;

    /// <param name="launcher">Starts the CLI.</param>
    /// <param name="command">The CLI.</param>
    /// <param name="channel">msedge, chrome or the downloaded chromium.</param>
    /// <param name="variables">Where the CLI finds the downloaded browser.</param>
    /// <param name="app">The app under test.</param>
    /// <param name="allowed">Addresses of this computer that its pages may load, with the app's own.</param>
    /// <param name="secrets">Texts that the CLI types when it is given their name. It hides them in everything it prints.</param>
    /// <param name="folder">A private folder for this browser.</param>
    /// <param name="session">Unique name of this browser.</param>
    /// <param name="timeout">Limit of one command.</param>
    public PlaywrightBrowser(ProcessLauncher launcher, PlaywrightCommand command, string channel, IReadOnlyDictionary<string, string> variables, Uri app, IReadOnlyList<Uri> allowed,
        IReadOnlyDictionary<string, string> secrets, string folder, string session, TimeSpan timeout)
    {
        _launcher = launcher;
        _command = command;
        _timeout = timeout;
        App = app;
        Folder = folder;
        // Only the Windows user can read it, because it may hold a password.
        _configFile = PrivateFile.Write(folder, "cli.config", Config(channel, allowed, secrets, folder));
        _environment = new Dictionary<string, string>(variables)
        {
            // Without this the CLI asks npm for a newer version.
            ["NO_UPDATE_NOTIFIER"] = "1",
            ["PLAYWRIGHT_CLI_SESSION"] = session,
            // Keep the CLI's own state in this run's folder, and out of the user's configuration.
            ["PWTEST_DAEMON_SESSION_DIR"] = Path.Combine(folder, "daemon"),
            ["PWTEST_CLI_GLOBAL_CONFIG"] = _configFile,
        };
        if (_job.Mark is { } mark)
        {
            // The background process leaves the session of the command that starts it. This is how the job still finds it on macOS.
            _environment[ProcessTree.MarkVariable] = mark;
        }
    }

    public Uri App { get; }

    /// <summary>The working folder of the CLI. It is outside the ticket's workspace.</summary>
    public string Folder { get; }

    /// <summary>The processes that live as long as this browser.</summary>
    internal int[] ProcessIds() => _job.ProcessIds();

    /// <summary>Opens the browser, proves that it cannot reach another address, and only then opens the app.</summary>
    public async Task OpenAsync(CancellationToken ct)
    {
        var opened = await RunAsync(["open", "--config=" + _configFile], ct).ConfigureAwait(false);
        if (!opened.Ok)
        {
            throw new BrowserQaException("browser_failed", "The browser could not be opened: " + Short(opened.Output));
        }

        if (await CanReachAnotherAddressAsync(ct).ConfigureAwait(false))
        {
            throw new BrowserQaException("not_isolated",
                "The browser can open other addresses than the app, so QA did not start. A browser policy on this computer may replace its proxy settings.");
        }

        var page = await RunAsync(["goto", App.AbsoluteUri], ct).ConfigureAwait(false);
        if (!page.Ok)
        {
            throw new BrowserQaException("page_failed", "The browser could not open the app: " + Short(page.Output));
        }
    }

    /// <summary>Runs one CLI command. Callers pass fixed command names; text of the agent or the page always comes after "--".</summary>
    public async Task<PlaywrightResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var spec = new ProcessSpec(_command.FileName, [.. _command.Prefix, .. arguments], Folder, "browserQa", _environment, RedirectStdin: false);
        ManagedProcess process;
        try
        {
            process = await _launcher.StartAsync(spec, (_, started) => _job.Assign(started.SafeHandle), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return new PlaywrightResult(false, "The Playwright CLI could not start.");
        }

        await using (process)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(_timeout);
            var stdout = ReadAsync(process.Process.StandardOutput);
            var stderr = ReadAsync(process.Process.StandardError);
            try
            {
                await process.Process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Only this command: its own job is empty, because it belongs to the job of the run.
                KillOnly(process);
                ct.ThrowIfCancellationRequested();
                return new PlaywrightResult(false, $"The browser did not answer within {_timeout.TotalSeconds:0} seconds.");
            }

            var output = "";
            try
            {
                await Task.WhenAll(stdout, stderr).WaitAsync(PipeGrace, CancellationToken.None).ConfigureAwait(false);
                output = (await stdout.ConfigureAwait(false) + "\n" + await stderr.ConfigureAwait(false)).Trim();
            }
            catch (TimeoutException)
            {
                output = "The browser kept its output open.";
            }

            return new PlaywrightResult(process.Process.ExitCode == 0, output.Replace(Folder, "", StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// The lock is checked on every run, not assumed: the browser is asked to open a listener on another loopback port. A connection, or a
    /// page that opens, means the proxy settings did not apply.
    /// </summary>
    private async Task<bool> CanReachAnotherAddressAsync(CancellationToken ct)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var opened = await RunAsync(["goto", $"http://127.0.0.1:{port}/"], ct).ConfigureAwait(false);
        return opened.Ok || listener.Pending();
    }

    private static readonly JsonSerializerOptions IgnoreNull = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static string Config(string channel, IReadOnlyList<Uri> allowed, IReadOnlyDictionary<string, string> secrets, string folder) => JsonSerializer.Serialize(new
    {
        browser = new
        {
            browserName = "chromium",
            isolated = true,
            launchOptions = new
            {
                // Without a channel Playwright starts its own Chromium.
                channel = channel == PlaywrightLocator.Chromium ? null : channel,
                headless = true,
                args = new[]
                {
                    // <-loopback> removes Chromium's own exception for loopback addresses, so only the allowed hosts and ports are left.
                    "--proxy-server=" + DeadProxy,
                    "--proxy-bypass-list=<-loopback>;" + string.Join(';', allowed.Select(a => $"{a.Host}:{a.Port}").Distinct()),
                    "--force-webrtc-ip-handling-policy=disable_non_proxied_udp",
                },
            },
            contextOptions = new
            {
                acceptDownloads = false,
                // Development certificates are self-signed. The address is loopback.
                ignoreHTTPSErrors = true,
            },
        },
        outputDir = folder,
        secrets,
    }, IgnoreNull);

    private static void KillOnly(ManagedProcess process)
    {
        try
        {
            process.Process.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone.
        }
    }

    private static async Task<string> ReadAsync(StreamReader reader)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                text.Append(buffer, 0, Math.Min(read, MaxOutput - text.Length));
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The process was killed: keep what was read.
        }

        return text.ToString();
    }

    private static string Short(string text) => text.Length > 400 ? text[..400] + "…" : text;

    public async ValueTask DisposeAsync()
    {
        if (_closed)
        {
            return;
        }

        try
        {
            await RunAsync(["close"], CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            await EndProcessesAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Ends every process of this browser and waits until they are gone. Windows only starts to end them when a job is terminated, and the run
    /// must not report its end or release the workspace before that is done.
    /// </summary>
    private async Task EndProcessesAsync()
    {
        try
        {
            // With the start time, because another program can get the id of a process that ended.
            var processes = _job.ProcessIds().Select(id => (Id: id, Started: ProcessInfo.CreationTimeUtcTicks(id))).Where(p => p.Started is not null).ToList();
            _job.Terminate();
            var watch = Stopwatch.StartNew();
            while (processes.Any(p => ProcessInfo.CreationTimeUtcTicks(p.Id) == p.Started) || _job.ProcessIds().Length > 0)
            {
                if (watch.Elapsed > EndLimit)
                {
                    throw new TimeoutException("The browser processes did not end.");
                }

                await Task.Delay(EndPoll).ConfigureAwait(false);
            }
        }
        finally
        {
            CloseJob();
        }
    }

    /// <summary>Ends every process of this browser, also when the CLI does not answer any more. It does not wait for them.</summary>
    internal void CloseJob()
    {
        _closed = true;
        _job.Terminate();
        _job.Dispose();
    }
}
