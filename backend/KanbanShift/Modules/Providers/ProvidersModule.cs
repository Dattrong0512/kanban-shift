using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Providers.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Providers;

public sealed record ProviderPathRequest(string? Path);

public sealed record AddProfileRequest(string? Name, ProfileAuthMode? AuthMode, string? ApiKey, string? DefaultModel);

public sealed record UpdateProfileRequest(string? DefaultModel, bool? IsDefault);

internal sealed class ProviderOptions
{
    public string? CodexHomeOverride { get; init; }

    public string? PathVariableOverride { get; init; }

    public string? UserProfileOverride { get; init; }

    public string? RoamingApplicationDataOverride { get; init; }

    /// <summary>How long a CLI's sign-in file must stay unchanged before the CLI is asked again.</summary>
    public TimeSpan SignInQuietPeriod { get; init; } = TimeSpan.FromSeconds(1);
}

internal sealed class ProviderStartupDetector(
    ProviderService providers,
    AdditionalCli additional,
    AppPaths paths,
    ILogger<ProviderStartupDetector> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        try
        {
            var primary = providers.DetectOnStartupAsync(stoppingToken);
            var gemini = additional.DetectOnStartupAsync(stoppingToken);
            if (string.Equals(paths.Root, AppPaths.Default().Root, StringComparison.OrdinalIgnoreCase))
            {
                AdditionalCli.CleanupOldProbes(new DirectoryInfo(Path.GetTempPath()), DateTime.UtcNow.AddDays(-1));
            }

            await Task.WhenAll(primary, gemini).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected during host shutdown while initial background probe is in flight.
        }
        catch (ObjectDisposedException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected during rapid test host teardown.
        }
        catch (Exception ex)
        {
            log.LogDebug(ex, "Initial background provider detection did not complete.");
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        additional.CancelPendingProbes();
        await providers.StopPendingProbesAsync().ConfigureAwait(false);
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }
}

public sealed class ProvidersModule : IAppModule
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.TryAddSingleton(new ProviderOptions());
        services.AddSingleton<AdditionalCli>();
        services.AddSingleton<ProvidersFacade>(sp => new ProvidersFacade(
            sp.GetService<SqliteDatabase>(),
            sp.GetService<AdditionalCli>(),
            sp.GetService<ProviderOptions>()));
        services.TryAddSingleton<ITerminalLauncher, TerminalLauncher>();
        services.AddSingleton<ISignInFiles, SignInFiles>();
        services.AddSingleton<ClaudeSettingsReader>();
        services.AddSingleton<ClaudeLongLivedSignIn>();
        services.AddSingleton<ProviderService>();
        services.AddSingleton<IProviderRegistry>(sp => sp.GetRequiredService<ProviderService>());
        services.AddSingleton<IProviderQuotaReader>(sp => sp.GetRequiredService<ProviderService>());
        services.AddSingleton<Agents.Terminal.AgentHooks>();
        services.AddSingleton<IAgentLauncher, Agents.AgentLauncher>();
        services.AddSingleton<ProviderTester>();
        services.AddHostedService<ProviderStartupDetector>();
        services.AddHostedService<SignInWatcher>();
    }

    public void MapRootEndpoints(IEndpointRouteBuilder app) => Agents.Terminal.AgentHooks.Map(app);

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/providers");
        g.MapGet("/extensions", async (string? projectId, IProjectsFacade projects, CancellationToken ct) =>
        {
            var root = projectId is null ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                : (await projects.GetAsync(projectId, ct).ConfigureAwait(false))?.RepoPath;
            return string.IsNullOrWhiteSpace(root) ? Results.NotFound() : Results.Ok(LocalExtensions.Scan(root, ct));
        });
        g.MapGet("/additional", (AdditionalCli probes, CancellationToken ct) => probes.ListAsync(ct));
        g.MapPost("/check-additional", (AdditionalCli probes, CancellationToken ct) => probes.CheckAsync(ct));
        g.MapPut("/additional/{kind}/path", (string kind, ProviderPathRequest body, AdditionalCli probes, CancellationToken ct) =>
            WithAdditionalKind(kind, k => probes.SetPathAsync(k, body.Path, ct)));
        g.MapGet("", (ProviderService s, CancellationToken ct) => Run(() => s.ListAsync(ct)));
        g.MapPost("/{kind}/refresh", (string kind, ProviderService s, CancellationToken ct) => WithKind(kind, k => s.RefreshAsync(k, ct)));
        g.MapPost("/recheck", async (ProviderService s, AdditionalCli probes, CancellationToken ct) =>
        {
            await s.RecheckOnReturnAsync(ct).ConfigureAwait(false);
            await probes.ListAsync(ct).ConfigureAwait(false);
            return Results.NoContent();
        });
        g.MapPost("/{kind}/test", (string kind, ProviderTester t, CancellationToken ct) => WithAnyKind(kind, k => t.TestAsync(k, ct)));
        g.MapPost("/{kind}/quota/refresh", (string kind, ProviderService s, CancellationToken ct) => WithAnyKind(kind, k => s.RefreshQuotaAsync(k, ct)));
        g.MapPut("/{kind}/path", (string kind, ProviderPathRequest body, ProviderService s, CancellationToken ct) =>
            WithKind(kind, k => s.SetPathAsync(k, body.Path, ct)));
        g.MapPost("/{kind}/install", (string kind, ProviderService s, CancellationToken ct) => WithAnyKind(kind, async k =>
        {
            await s.OpenInstallAsync(k, ct).ConfigureAwait(false);
            return new { opened = true };
        }));
        g.MapPost("/{kind}/login", (string kind, ProviderService s, CancellationToken ct) => WithAnyKind(kind, async k =>
        {
            await s.OpenLoginAsync(k, ct).ConfigureAwait(false);
            return new
            {
                opened = true,
            };
        }));
        g.MapPost("/claudeCode/long-lived/open", (ProviderService s, CancellationToken ct) => Run(async () =>
        {
            await s.OpenLongLivedLoginAsync(ct).ConfigureAwait(false);
            return new
            {
                opened = true,
            };
        }));
        g.MapPut("/claudeCode/long-lived", (LongLivedSignInRequest body, ProviderService s, CancellationToken ct) =>
            Run(() => s.SaveLongLivedAsync(body.Token, ct)));
        g.MapDelete("/claudeCode/long-lived", (ProviderService s, CancellationToken ct) => Run(() => s.RemoveLongLivedAsync(ct)));
        g.MapPost("/{kind}/profiles", (string kind, AddProfileRequest body, ProviderService s, CancellationToken ct) =>
            WithKind(kind, k => s.AddProfileAsync(k, body.Name, body.AuthMode ?? ProfileAuthMode.Subscription, body.ApiKey, body.DefaultModel, ct)));

        var profiles = api.MapGroup("/provider-profiles");
        profiles.MapPut("/{id}", async (string id, UpdateProfileRequest body, ProviderService s, CancellationToken ct) =>
        {
            try
            {
                return await s.UpdateProfileAsync(id, body.DefaultModel, body.IsDefault, ct).ConfigureAwait(false) is { } p ? Results.Ok(p) : NotFound();
            }
            catch (ProviderException ex)
            {
                return Error(ex);
            }
        });
        profiles.MapDelete("/{id}", async (string id, ProviderService s, CancellationToken ct) =>
        {
            try
            {
                return await s.DeleteProfileAsync(id, ct).ConfigureAwait(false) ? Results.NoContent() : NotFound();
            }
            catch (ProviderException ex)
            {
                return Error(ex);
            }
        });
    }

    private static Task<IResult> WithKind<T>(string kind, Func<ProviderKind, Task<T>> action)
    {
        if (!ProviderCatalog.TryParse(kind, out var k))
        {
            return Task.FromResult(NotFound());
        }

        return Run(() => action(k));
    }

    /// <summary>Includes Gemini CLI, which has no stored profiles.</summary>
    private static Task<IResult> WithAnyKind<T>(string kind, Func<ProviderKind, Task<T>> action)
    {
        if (!ProviderWireNames.TryParse(kind, out var k))
        {
            return Task.FromResult(NotFound());
        }

        return Run(() => action(k));
    }

    private static Task<IResult> WithAdditionalKind<T>(string kind, Func<ProviderKind, Task<T>> action)
    {
        if (!AdditionalCli.TryParseKind(kind, out var k))
        {
            return Task.FromResult(NotFound());
        }

        return Run(() => action(k));
    }

    private static async Task<IResult> Run<T>(Func<Task<T>> action)
    {
        try
        {
            return Results.Ok(await action().ConfigureAwait(false));
        }
        catch (ProviderException ex)
        {
            return Error(ex);
        }
    }

    private static IResult NotFound() => Results.Json(new
    {
        error = "Not found.",
        code = "not_found",
    }, statusCode: StatusCodes.Status404NotFound);

    private static IResult Error(ProviderException ex) => Results.Json(new
    {
        error = ex.Message,
        code = ex.Code,
    }, statusCode: ex.Code is "not_installed" or "default_profile" or "duplicate" or "provider_busy" or "not_supported" ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest);
}
