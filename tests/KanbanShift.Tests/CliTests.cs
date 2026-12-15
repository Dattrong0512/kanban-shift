using System.Net;
using KanbanShift.Cli;

namespace KanbanShift.Tests;

public class CliTests
{
    private static readonly string Cwd = Path.GetTempPath();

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
        Assert.Equal(InstallKind.Npx, InstallMethod.Detect(@"C:\x\kanban-shift.exe", n => n == "KANBANSHIFT_LAUNCHER" ? "npm" : null));
        Assert.Equal(InstallKind.WinGet, InstallMethod.Detect(@"C:\Users\me\AppData\Local\Microsoft\WinGet\Packages\Dattrong0512.KanbanShift_x\kanban-shift.exe", _ => null));
        Assert.Equal(InstallKind.Portable, InstallMethod.Detect(@"C:\tools\kanban-shift.exe", _ => null));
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
        var code = await CliCommands.UpdateAsync(o, handler, @"C:\tools\kanban-shift.exe");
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
}
