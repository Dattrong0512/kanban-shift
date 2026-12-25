using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;

namespace KanbanShift.Tests;

public sealed class ToolSetupTests
{
    private sealed class FakeTool(bool installed, bool fails = false) : ITool
    {
        public string Name => "tool";

        public bool IsInstalled { get; private set; } = installed;

        public int Installs { get; private set; }

        public Task InstallAsync(CancellationToken ct)
        {
            Installs++;
            IsInstalled = !fails;
            return fails ? Task.FromException(new HttpRequestException("offline")) : Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Installs_only_missing_tools_after_the_start_and_survives_a_failure()
    {
        using var home = new TempDir();
        var present = new FakeTool(installed: true);
        var broken = new FakeTool(installed: false, fails: true);
        var missing = new FakeTool(installed: false);
        var lifetime = new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance);
        using var setup = new ToolSetup([present, broken, missing], new AppPaths(home.Path), lifetime, NullLoggerFactory.Instance);

        await setup.StartAsync(CancellationToken.None);
        Assert.Equal(0, missing.Installs);
        lifetime.NotifyStarted();
        await setup.ExecuteTask!;

        Assert.Equal(0, present.Installs);
        Assert.Equal(1, broken.Installs);
        Assert.Equal(1, missing.Installs);
    }
}
