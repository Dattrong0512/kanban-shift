using System.Diagnostics;
using System.Net;
using System.Text.Json;
using KanbanShift.Cli;
using KanbanShift.Infrastructure.Security;

namespace KanbanShift.Tests;

public class CliTests
{
    private static readonly string Cwd = Path.GetTempPath();

    [Theory]
    [InlineData(new string[0], true, false, true)]
    [InlineData(new[] { "--no-browser" }, true, false, false)]
    [InlineData(new[] { "--no-browser", "--background" }, true, false, true)]
    [InlineData(new string[0], false, false, false)]
    [InlineData(new string[0], true, true, false)]
    public void Only_a_start_from_a_terminal_moves_to_the_background(string[] args, bool hasConsole, bool isChild, bool expected)
    {
        Assert.Equal(expected, BackgroundStart.IsWanted(CliArgs.Parse(args, Cwd), hasConsole, isChild));
    }

    [Fact]
    public void The_background_process_gets_the_same_options()
    {
        var cli = CliArgs.Parse(["--no-browser", "."], Cwd);

        Assert.Equal(["--background", "--no-browser", cli.ProjectPath!], BackgroundStart.Arguments(cli));
    }

    [Theory]
    [InlineData(new string[0], CliCommand.Launch)]
    [InlineData(new[] { "--help" }, CliCommand.Help)]
    [InlineData(new[] { "-v" }, CliCommand.Version)]
    [InlineData(new[] { "doctor" }, CliCommand.Doctor)]
    [InlineData(new[] { "STATUS" }, CliCommand.Status)]
    [InlineData(new[] { "stop" }, CliCommand.Stop)]
    public void Parses_commands(string[] args, CliCommand expected)
    {
        var a = CliArgs.Parse(args, Cwd);
        Assert.Null(a.Error);
        Assert.Equal(expected, a.Command);
    }

    [Fact]
    public void Dot_resolves_to_the_current_directory()
    {
        var a = CliArgs.Parse([".", "--no-browser"], Cwd);
        Assert.Equal(CliCommand.Launch, a.Command);
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Cwd)), a.ProjectPath);
        Assert.True(a.NoBrowser);
    }

    [Theory]
    [InlineData("--frobnicate")]
    [InlineData("no-such-folder-or-command")]
    public void Unknown_input_shows_help_with_an_error(string arg)
    {
        var a = CliArgs.Parse([arg], Cwd);
        Assert.Equal(CliCommand.Help, a.Command);
        Assert.NotNull(a.Error);
    }

    [Fact]
    public async Task A_folder_goes_to_the_running_instance()
    {
        await using var f = await HostFixture.StartAsync();
        using var primary = SingleInstance.Acquire(f.Identity);
        Assert.True(primary.IsPrimary);
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);

        var start = new ProcessStartInfo(FindExe(), ["."])
        {
            WorkingDirectory = repo.Path,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        start.Environment["KANBANSHIFT_INSTANCE"] = OperatingSystem.IsWindows() ? f.Identity.PipeName["KanbanShift-".Length..] : Path.GetFileNameWithoutExtension(f.Identity.PipeName);
        using var process = Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        Assert.Contains("already running", output, StringComparison.OrdinalIgnoreCase);

        var (cookie, _) = await f.LoginAsync();
        using var client = f.Client();
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/launch");
        req.Headers.Add("Cookie", cookie);
        using var res = await client.SendAsync(req);
        res.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var pending = doc.RootElement.GetProperty("pendingProject");
        Assert.Equal(repo.Path, pending.GetProperty("path").GetString(), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(repo.Path, pending.GetProperty("repoRoot").GetString(), StringComparer.OrdinalIgnoreCase);
        Assert.False(pending.GetProperty("alreadyAdded").GetBoolean());
    }

    [Fact]
    public async Task Commands_that_wait_for_their_turn_all_get_an_answer()
    {
        await using var f = await HostFixture.StartAsync();

        // All but the first connect while the server still answers another one, as "open-desktop" does right after "status".
        var answers = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ =>
            InstancePipeClient.SendAsync(f.Identity, new { command = "status" }, TimeSpan.FromSeconds(10))));

        Assert.All(answers, answer =>
        {
            using (answer)
            {
                Assert.True(InstancePipeClient.IsOk(answer));
            }
        });
    }

    [Fact]
    public async Task The_desktop_starts_the_server_once_and_stops_it_when_idle()
    {
        var home = Directory.CreateTempSubdirectory("ks-desktop-").FullName;
        var instance = "test-" + Guid.NewGuid().ToString("N");
        var desktop = Environment.ProcessPath!;
        var started = 0;
        try
        {
            var first = await AskAsync("--desktop", "--desktop-exe", desktop);
            Assert.True(first.GetProperty("ok").GetBoolean(), first.GetRawText());
            started = first.GetProperty("pid").GetInt32();
            var url = first.GetProperty("url").GetString()!;
            Assert.StartsWith("http://127.0.0.1:", url, StringComparison.Ordinal);

            var second = await AskAsync("--desktop", "--desktop-exe", desktop);
            Assert.Equal(started, second.GetProperty("pid").GetInt32());
            Assert.NotEqual(url, second.GetProperty("url").GetString());

            Assert.True((await AskAsync("--stop", "--when-idle")).GetProperty("stopped").GetBoolean());
            Assert.DoesNotContain(Process.GetProcesses(), p => p.Id == started && !p.WaitForExit(5000));
            started = 0;
            Assert.True((await AskAsync("--stop", "--when-idle")).GetProperty("stopped").GetBoolean());
        }
        finally
        {
            if (started != 0)
            {
                using var process = Process.GetProcessById(started);
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }

            Directory.Delete(home, recursive: true);
        }

        async Task<JsonElement> AskAsync(params string[] args)
        {
            var start = new ProcessStartInfo(FindExe(), args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            start.Environment["KANBANSHIFT_HOME"] = home;
            start.Environment["KANBANSHIFT_INSTANCE"] = instance;
            start.Environment["KANBANSHIFT_NO_TRAY"] = "1";
            using var process = Process.Start(start)!;
            // One line, and the pipe closes: the server does not hold it open.
            var output = await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(60));
            await process.WaitForExitAsync();
            return JsonElement.Parse(Assert.Single(output.Split('\n', StringSplitOptions.RemoveEmptyEntries)));
        }
    }

    [Fact]
    public void The_background_process_learns_about_the_desktop()
    {
        var desktop = Environment.ProcessPath!;
        var cli = CliArgs.Parse(["--desktop", "--desktop-exe", desktop], Cwd);

        Assert.Equal(CliCommand.Desktop, cli.Command);
        Assert.Equal(["--background", "--no-browser", "--desktop-exe", desktop], BackgroundStart.Arguments(cli with { NoBrowser = true }));
        Assert.Equal(CliCommand.Launch, CliArgs.Parse(["--background", "--no-browser", "--desktop-exe", desktop], Cwd).Command);
        Assert.Equal(CliCommand.StopWhenIdle, CliArgs.Parse(["--stop", "--when-idle"], Cwd).Command);
        Assert.Equal(2, CliArgs.Parse(["--stop", "--when-idle", "--terminal-protocol", "2"], Cwd).TerminalProtocol);
        Assert.NotNull(CliArgs.Parse(["--stop", "--when-idle", "--terminal-protocol", "x"], Cwd).Error);
        Assert.NotNull(CliArgs.Parse(["--desktop-exe", "relative.exe"], Cwd).Error);
    }

    private static string FindExe()
    {
        var bin = new DirectoryInfo(AppContext.BaseDirectory);
        var tfm = bin.Parent!.Name;
        var configuration = bin.Parent.Parent!.Name;
        var root = bin;
        while (!File.Exists(Path.Combine(root.FullName, "kanban-shift.slnx")))
        {
            root = root.Parent!;
        }

        return Path.Combine(root.FullName, "backend", "KanbanShift", "bin", configuration, tfm, bin.Name, TestOs.Exe("kanban-shift"));
    }
}
