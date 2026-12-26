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
    [InlineData(new[] { "--wait-pid", "12" }, true, false, false)]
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
    [InlineData(new[] { "update" }, CliCommand.Update)]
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
    public void Parses_restart_handoff_options()
    {
        var waitOnly = CliArgs.Parse(["--wait-pid", "4242"], Cwd);
        Assert.Null(waitOnly.Error);
        Assert.Equal(CliCommand.Launch, waitOnly.Command);
        Assert.Equal(4242, waitOnly.WaitPid);
        Assert.Null(waitOnly.ReplaceExePath);
        Assert.False(waitOnly.NoBrowser);

        var target = Path.Combine(Path.GetTempPath(), "kanban-shift-portable", "kanban-shift.exe");
        var combined = CliArgs.Parse(["--no-browser", "--wait-pid", "9876", "--replace-exe", target], Cwd);
        Assert.Null(combined.Error);
        Assert.Equal(CliCommand.Launch, combined.Command);
        Assert.True(combined.NoBrowser);
        Assert.Equal(9876, combined.WaitPid);
        Assert.Equal(Path.GetFullPath(target), combined.ReplaceExePath);
    }

    [Theory]
    [InlineData("--wait-pid", null)]
    [InlineData("--wait-pid", "0")]
    [InlineData("--wait-pid", "-5")]
    [InlineData("--wait-pid", "not-a-pid")]
    [InlineData("--replace-exe", null)]
    [InlineData("--replace-exe", "")]
    [InlineData("--replace-exe", "   ")]
    [InlineData("--replace-exe", "relative\\kanban-shift.exe")]
    public void Rejects_invalid_restart_handoff_options(string flag, string? value)
    {
        var args = value is null ? new[] { flag } : new[] { flag, value };
        var a = CliArgs.Parse(args, Cwd);
        Assert.Equal(CliCommand.Help, a.Command);
        Assert.NotNull(a.Error);
    }

    [Theory]
    [InlineData("0.1.0-dev", "0.1.0", -1)]
    [InlineData("v0.2.0", "0.1.9", 1)]
    [InlineData("1.0.0-alpha.2", "1.0.0-alpha.10", -1)]
    [InlineData("1.0.0-alpha", "1.0.0-beta", -1)]
    [InlineData("1.2.3+build.5", "1.2.3", 0)]
    public void SemVer_orders_versions(string a, string b, int sign)
    {
        Assert.True(SemVer.TryParse(a, out var x));
        Assert.True(SemVer.TryParse(b, out var y));
        Assert.Equal(sign, Math.Sign(x.CompareTo(y)));
    }

    [Fact]
    public void Install_method_is_detected()
    {
        Assert.Equal(InstallKind.Npx, InstallMethod.Detect(n => n == "KANBANSHIFT_LAUNCHER" ? "npm" : null));
        Assert.Equal(InstallKind.Portable, InstallMethod.Detect(_ => null));
    }

    private sealed class FakeHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public Uri? Requested;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requested = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    [Fact]
    public async Task Update_prints_instructions_when_a_newer_release_exists()
    {
        using var handler = new FakeHandler(HttpStatusCode.OK, """{"tag_name":"v99.0.0"}""");
        var o = new StringWriter();
        var code = await CliCommands.UpdateAsync(o, handler);
        Assert.Equal(0, code);
        Assert.Equal(CliCommands.ReleasesApi, handler.Requested!.ToString());
        Assert.Contains("Latest release:  99.0.0", o.ToString(), StringComparison.Ordinal);
        Assert.Contains("releases/latest", o.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Update_handles_no_releases_yet()
    {
        using var handler = new FakeHandler(HttpStatusCode.NotFound, "{}");
        var o = new StringWriter();
        Assert.Equal(0, await CliCommands.UpdateAsync(o, handler));
        Assert.Contains("No release has been published yet", o.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Npm_launcher_dot_forwards_current_git_repository_to_running_instance()
    {
        await using var f = await HostFixture.StartAsync();
        using var primary = SingleInstance.Acquire(f.Identity);
        Assert.True(primary.IsPrimary);
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);

        var (root, exe) = FindRepoAndExe();
        var launcher = Path.Combine(root, "packaging", "npm", "bin", "kanban-shift.js");
        Assert.True(File.Exists(launcher), $"Expected npm launcher at {launcher}");
        Assert.True(File.Exists(exe), $"Expected built exe at {exe}");

        var psi = new ProcessStartInfo("node")
        {
            WorkingDirectory = repo.Path,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add(launcher);
        psi.ArgumentList.Add(".");
        psi.Environment["KANBANSHIFT_BINARY"] = exe;
        psi.Environment["KANBANSHIFT_INSTANCE"] = OperatingSystem.IsWindows() ? f.Identity.PipeName["KanbanShift-".Length..] : Path.GetFileNameWithoutExtension(f.Identity.PipeName);

        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));

        var errText = await stderr;
        Assert.True(process.ExitCode == 0, $"Launcher exited {process.ExitCode}: {errText}");
        Assert.Contains("already running", await stdout, StringComparison.OrdinalIgnoreCase);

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
            var start = new ProcessStartInfo(FindRepoAndExe().Exe, args)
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
        Assert.NotNull(CliArgs.Parse(["--desktop-exe", "relative.exe"], Cwd).Error);
    }

    private static (string Root, string Exe) FindRepoAndExe()
    {
        var bin = new DirectoryInfo(AppContext.BaseDirectory);
        var tfm = bin.Parent!.Name;
        var configuration = bin.Parent.Parent!.Name;
        var root = bin;
        while (!File.Exists(Path.Combine(root.FullName, "kanban-shift.slnx")))
        {
            root = root.Parent!;
        }

        var exe = Path.Combine(root.FullName, "backend", "KanbanShift", "bin", configuration, tfm, bin.Name, TestOs.Exe("kanban-shift"));
        return (root.FullName, exe);
    }
}
