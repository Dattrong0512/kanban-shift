using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Infrastructure.Terminals;
using KanbanShift.Infrastructure.Windows;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;

namespace KanbanShift.Tests;

/// <summary>D41: the C# client against the real daemon. tools/verify.ps1 builds the daemon and sets the variable.</summary>
public sealed partial class TerminalDaemonTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ks-daemon-").FullName;
    private readonly StringBuilder _output = new();
    private readonly Lock _lock = new();

    // Not the variable of the app: with it, the other tests would open their chats in terminals.
    private static readonly string? Folder = Environment.GetEnvironmentVariable("KANBANSHIFT_TEST_DAEMON");

    public static bool HasDaemon => !string.IsNullOrWhiteSpace(Folder);

    private TerminalDaemon Client() => new(new AppPaths(_root), NullLogger<TerminalDaemon>.Instance, Folder);

    private void Collect(ReadOnlyMemory<byte> bytes)
    {
        lock (_lock)
        {
            _output.Append(Encoding.UTF8.GetString(bytes.Span));
        }
    }

    private string Text
    {
        get
        {
            lock (_lock)
            {
                return _output.ToString();
            }
        }
    }

    private int Count => Tick().Count(Text);

    /// <summary>Writes tick1, tick2, … every 50 ms.</summary>
    private ConPtySpec Ticker()
    {
        var script = Path.Combine(_root, "ticker.cjs");
        File.WriteAllText(script, "let n = 0; setInterval(() => console.log(`tick${++n}.`), 50)");
        return new ConPtySpec("node", [script], _root, "test");
    }

    [Fact(Skip = "Set KANBANSHIFT_TEST_DAEMON to the folder of the built daemon.", SkipUnless = nameof(HasDaemon))]
    public async Task A_terminal_goes_on_without_the_app_and_the_next_run_loses_and_repeats_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        int pid;
        string id;
        await using (var first = Client())
        {
            var terminal = await first.StartAsync(Ticker(), null, "kept", plain: false, Collect, null, ct);
            (pid, id) = (terminal.Pid, terminal.SessionId);
            await UntilAsync(() => Count >= 5);
            // The app ends without a word, as in a crash.
        }

        _output.Clear();
        await Task.Delay(500, ct);
        await using var second = Client();
        var session = Assert.Single(await second.ListAsync(ct));
        Assert.Equal((id, pid, false, "kept"), (session.SessionId, session.Pid, session.Exited, session.Meta));

        var adopted = await second.AdoptAsync(id, Collect, null, ct);
        Assert.Equal(pid, adopted!.Pid);
        await UntilAsync(() => Count >= 25);
        var ticks = Tick().Matches(Text).Select(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).ToList();
        Assert.Equal(Enumerable.Range(1, ticks.Count), ticks);

        await adopted.KillAsync();
        Assert.True(adopted.HasExited);
        AssertGone(pid);
    }

    [Fact(Skip = "Set KANBANSHIFT_TEST_DAEMON to the folder of the built daemon.", SkipUnless = nameof(HasDaemon))]
    public async Task Stop_all_leaves_no_process()
    {
        var ct = TestContext.Current.CancellationToken;
        int pid;
        await using (var daemon = Client())
        {
            var terminal = await daemon.StartAsync(Ticker(), null, null, plain: false, Collect, null, ct);
            pid = terminal.Pid;
            await UntilAsync(() => Count >= 1);
            await terminal.LeaveAsync();
            daemon.EndWithApp = true;
        }

        AssertGone(pid);
        await UntilAsync(() => !File.Exists(Path.Combine(_root, "runtime", "terminals", "daemon.json")));
    }

    [Fact(Skip = "Set KANBANSHIFT_TEST_DAEMON to the folder of the built daemon.", SkipUnless = nameof(HasDaemon))]
    public async Task Typed_text_reaches_the_program_and_its_exit_code_comes_back()
    {
        var ct = TestContext.Current.CancellationToken;
        var script = Path.Combine(_root, "echo.cjs");
        await File.WriteAllTextAsync(script, "process.stdout.write('ready.'); process.stdin.once('data', d => { console.log('got:' + String(d).trim()); process.exit(7) })", ct);
        await using var daemon = Client();
        var ended = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminal = await daemon.StartAsync(new ConPtySpec("node", [script], _root, "test"), null, null, plain: false, Collect, ended.SetResult, ct);
        await UntilAsync(() => Text.Contains("ready.", StringComparison.Ordinal));

        await terminal.WriteInputAsync("Grüße\r", ct);

        Assert.Equal(7, await ended.Task.WaitAsync(TimeSpan.FromSeconds(20), ct));
        Assert.Contains("got:Grüße", Text, StringComparison.Ordinal);
    }

    [Fact(Skip = "Set KANBANSHIFT_TEST_DAEMON to the folder of the built daemon.", SkipUnless = nameof(HasDaemon))]
    public async Task An_update_waits_for_terminals_that_it_could_not_take_over()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var daemon = Client();
        var stop = new AppStop(new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance), daemon, [], NullLogger<AppStop>.Instance);
        const int Same = DaemonConnection.Protocol;
        const int Unknown = 0;
        Assert.Empty(await stop.BusyForUpdateAsync(Unknown, ct));

        var terminal = await daemon.StartAsync(Ticker(), null, null, plain: false, Collect, null, ct);
        Assert.Empty(await stop.BusyForUpdateAsync(Same, ct));
        Assert.Equal(["1 open terminal"], await stop.BusyForUpdateAsync(Same + 1, ct));
        Assert.Equal(["1 open terminal"], await stop.BusyForUpdateAsync(Unknown, ct));

        await terminal.KillAsync();
        Assert.Empty(await stop.BusyForUpdateAsync(Same + 1, ct));
    }

    public void Dispose()
    {
        Task.Run(async () =>
        {
            await using var daemon = Client();
            daemon.EndWithApp = true;
        }).GetAwaiter().GetResult();
        for (var i = 0; i < 50; i++)
        {
            try
            {
                Directory.Delete(_root, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The daemon closes its log in a moment.
                Thread.Sleep(100);
            }
        }
    }

    private static void AssertGone(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            Assert.True(process.WaitForExit(5000), $"Process {pid} still runs.");
        }
        catch (ArgumentException)
        {
            // Gone.
        }
    }

    private static async Task UntilAsync(Func<bool> done)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < deadline, "It never happened.");
            await Task.Delay(50);
        }
    }

    [GeneratedRegex(@"tick(\d+)\.")]
    private static partial Regex Tick();
}
