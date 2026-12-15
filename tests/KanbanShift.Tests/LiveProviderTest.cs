using KanbanShift.Infrastructure;
using KanbanShift.Modules.Providers;
using KanbanShift.Modules.Providers.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

public sealed class LiveProviderTest
{
    [Fact]
    public async Task Live_provider_answers_in_an_isolated_temporary_repository()
    {
        var selected = Environment.GetEnvironmentVariable("KANBANSHIFT_LIVE");
        if (string.IsNullOrEmpty(selected) || Environment.GetEnvironmentVariable("CI") == "true")
        {
            Assert.Skip("Opt in with KANBANSHIFT_LIVE=claudeCode or codex outside CI.");
        }

        Assert.True(ProviderCatalog.TryParse(selected, out var kind));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        using var repo = await GitTestRepo.CreateAsync(false);
        await using var host = await HostFixture.StartAsync();
        var services = host.App.Services;
        var profile = await services.GetRequiredService<IProviderRegistry>().ResolveAsync(kind, null, ct);
        Assert.Equal(ProfileAuthMode.Subscription, profile.AuthMode);
        if (kind == ProviderKind.Codex)
        {
            var home = ProviderCatalog.CodexHome(AppPaths.Default());
            Assert.True(Directory.Exists(home), "Sign in to the KanbanShift Codex home first.");
            profile = profile with { CodexHome = home };
        }

        var spec = new AgentSessionSpec(Guid.NewGuid().ToString(), repo.Path, AgentMode.Ask, profile, profile.Model, null, null, null, null, null);
        await using var session = await services.GetRequiredService<IAgentLauncher>().StartAsync(spec, ct);
        await session.SendAsync("Reply with only KANBAN_OK. Do not use any tools.", ct);
        var received = false;
        var complete = false;
        await foreach (var item in session.Events.ReadAllAsync(ct))
        {
            if (item.Kind == AgentEventKind.MessageCompleted)
            {
                received = item.Text?.Contains("KANBAN_OK", StringComparison.Ordinal) == true;
            }

            if (item.Kind is AgentEventKind.Error or AgentEventKind.TurnCompleted)
            {
                Assert.True(item.Status == "completed" && item.IsError != true, $"Live CLI failed ({item.Code ?? item.Status}).");
                complete = true;
                break;
            }
        }

        Assert.True(complete && received);
        Assert.Empty(await repo.GitAsync("status", "--porcelain"));
    }
}
