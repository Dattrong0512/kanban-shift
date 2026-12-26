using System.Net;
using System.Reflection;
using KanbanShift.Infrastructure.Credentials;
using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Realtime;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Infrastructure.Sqlite;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace KanbanShift.Infrastructure.Hosting;

public sealed record KanbanShiftHostOptions(AppPaths Paths, int Port, InstanceIdentity Identity, Action<string>? BrowserOpener = null,
    bool RunPipeServer = true, TimeProvider? Time = null, IReadOnlyList<IAppModule>? Modules = null, LaunchContext? Launch = null,
    Action<IServiceCollection>? ConfigureServices = null, IFileProvider? SpaFiles = null, bool NoBrowser = false, bool InstallTools = false);

/// <summary>Composition root shared by Program and integration tests.</summary>
public static class KanbanShiftHost
{
    public static WebApplication Build(KanbanShiftHostOptions options, string[]? args = null)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = args ?? [],
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production,
        });
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Logging.AddFilter("KanbanShift", LogLevel.Information);
        builder.Services.AddSingleton<ILoggerProvider, FileLoggerProvider>();
        builder.Services.AddSingleton<ILoggerProvider>(sp => new ConsoleEventsProvider(sp.GetRequiredService<SecretRedactor>(), sp.GetRequiredService<TimeProvider>()));

        // D12: loopback only, never a wildcard bind address, no CORS.
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, options.Port));

        var s = builder.Services;
        s.AddSingleton(options.Paths);
        s.AddSingleton(options.Identity);
        s.AddSingleton(options.Time ?? TimeProvider.System);
        s.AddSingleton<SecretRedactor>();
        s.AddSingleton(_ => new SqliteDatabase(options.Paths.Database));
        s.AddSingleton<MigrationRunner>();
        s.AddSingleton<OutboxSignal>();
        s.AddSingleton<EventStore>();
        s.AddSingleton<OutboxMaintenance>();
        s.AddSingleton<ProcessRegistry>();
        s.AddSingleton<ProcessLauncher>();
        s.AddSingleton<KanbanShift.Infrastructure.Windows.ConPtyLauncher>();
        s.AddSingleton<KanbanShift.Infrastructure.Terminals.TerminalDaemon>();
        s.AddSingleton<KanbanShift.Infrastructure.Terminals.TerminalHost>();
        s.AddSingleton(_ => new CredentialStore());
        s.AddSingleton<LocalEndpoint>();
        s.AddSingleton<AppStop>();
        s.AddSingleton<BootstrapTokens>();
        s.AddSingleton<AgentTokens>();
        s.AddHttpContextAccessor();
        s.AddSingleton<SessionStore>();
        s.AddSingleton<SessionConnections>();
        s.AddSingleton(sp => new BrowserLauncher(sp.GetRequiredService<BootstrapTokens>(), sp.GetRequiredService<LocalEndpoint>(), options.BrowserOpener));
        s.AddSingleton(new ExternalBrowser(options.BrowserOpener));
        s.AddSingleton<AppInfo>();
        s.AddSingleton(new AppUpdaterOptions
        {
            NoBrowser = options.NoBrowser,
            // KanbanShift Desktop replaces this program together with itself.
            CanApplyOverride = options.Launch?.DesktopExe is null ? null : false,
        });
        s.AddSingleton(sp => new AppUpdater(
            sp.GetRequiredService<AppPaths>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<RealtimeBatcher>(),
            sp.GetRequiredService<IHostApplicationLifetime>(),
            sp.GetRequiredService<ILogger<AppUpdater>>(),
            sp.GetRequiredService<AppUpdaterOptions>()));
        s.AddSingleton(options.Launch ?? new LaunchContext());
        var modules = options.Modules ?? [];
        foreach (var m in modules)
        {
            m.ConfigureServices(s);
        }

        // Test seam: later registrations win (fake MCP endpoints, isolated credential prefix).
        options.ConfigureServices?.Invoke(s);

        // API JSON & SignalR: camelCase enums as strings ("ok", "claudeCode", "running") for the UI; reject arbitrary integer values.
        s.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(
            new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase, allowIntegerValues: false)));
        s.AddSignalR(o =>
        {
            o.MaximumReceiveMessageSize = 64 * 1024;
            o.EnableDetailedErrors = false;
        }).AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(
            new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase, allowIntegerValues: false)));
        s.AddSingleton<RealtimeBatcher>();
        s.AddHostedService(sp => sp.GetRequiredService<RealtimeBatcher>());
        s.AddSingleton<IEventHandler, RealtimeEventForwarder>();
        s.AddHostedService<OutboxDispatcher>();
        s.AddHostedService<SystemStatusPublisher>();
        if (options.InstallTools)
        {
            s.AddHostedService<ToolSetup>();
        }

        if (options.RunPipeServer)
        {
            s.AddHostedService<InstancePipeServer>();
        }

        var app = builder.Build();

        app.Lifetime.ApplicationStarted.Register(() =>
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            app.Services.GetRequiredService<LocalEndpoint>().SetPort(new Uri(address).Port);
        });

        app.UseMiddleware<SlowRequestMiddleware>();
        app.UseMiddleware<LocalSecurityMiddleware>();
        app.UseWebSockets();

        var spa = options.SpaFiles ?? EmbeddedSpa();
        app.UseWhen(
            ctx => !ctx.Request.Path.Equals("/index.html", StringComparison.OrdinalIgnoreCase),
            branch => branch.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = spa,
                OnPrepareResponse = ctx =>
                {
                    if (ctx.Context.Request.Path.StartsWithSegments("/assets", StringComparison.Ordinal))
                    {
                        ctx.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
                    }
                },
            }));

        app.MapHub<AppHub>("/hubs/app");
        ApiEndpoints.Map(app);
        var api = app.MapGroup("/api");
        foreach (var m in modules)
        {
            m.MapEndpoints(api);
            m.MapRootEndpoints(app);
        }

        app.MapGet("/", ctx => ServeSpaIndexAsync(ctx, spa));
        app.MapGet("/index.html", ctx => ServeSpaIndexAsync(ctx, spa));

        // SPA fallback for client-side routes (never for /api or /hubs).
        app.MapFallback(ctx =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api") || ctx.Request.Path.StartsWithSegments("/hubs") || ctx.Request.Path.StartsWithSegments("/mcp")
                || !HttpMethods.IsGet(ctx.Request.Method))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return Task.CompletedTask;
            }

            return ServeSpaIndexAsync(ctx, spa);
        });

        return app;
    }

    private static async Task ServeSpaIndexAsync(HttpContext ctx, IFileProvider spa)
    {
        var index = spa.GetFileInfo("index.html");
        if (!index.Exists)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            await ctx.Response.WriteAsync("UI not built.").ConfigureAwait(false);
            return;
        }

        ctx.Response.ContentType = "text/html; charset=utf-8";
        if (StringValues.IsNullOrEmpty(ctx.Response.Headers.CacheControl))
        {
            ctx.Response.Headers.CacheControl = "no-cache";
        }

        await using var stream = index.CreateReadStream();
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
        var html = await reader.ReadToEndAsync(ctx.RequestAborted).ConfigureAwait(false);
        if (ctx.Items.TryGetValue(LocalSecurityMiddleware.CspNonceItemKey, out var nonceValue) && nonceValue is string nonce)
        {
            var meta = $"<meta name=\"csp-nonce\" content=\"{nonce}\" />";
            var headIndex = html.IndexOf("<head>", StringComparison.OrdinalIgnoreCase);
            html = headIndex >= 0
                ? html.Insert(headIndex + "<head>".Length, meta)
                : meta + html;
        }

        await ctx.Response.WriteAsync(html, ctx.RequestAborted).ConfigureAwait(false);
    }

    private static IFileProvider EmbeddedSpa()
    {
        try
        {
            return new ManifestEmbeddedFileProvider(Assembly.GetExecutingAssembly(), "wwwroot");
        }
        catch (InvalidOperationException)
        {
            // UI not built (backend-only dev/test)
            return new NullFileProvider();
        }
    }

    /// <summary>Startup steps that must finish before serving: migrations, process registry recovery.</summary>
    public static async Task InitializeAsync(WebApplication app, CancellationToken ct = default)
    {
        var sp = app.Services;
        var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("KanbanShift.Startup");
        var applied = await sp.GetRequiredService<MigrationRunner>().MigrateAsync(ct: ct).ConfigureAwait(false);
        if (applied.Count > 0)
        {
            log.LogInformation("Applied migrations: {Versions}", string.Join(", ", applied));
        }

        var orphans = await sp.GetRequiredService<ProcessRegistry>().RecoverAsync(ct).ConfigureAwait(false);
        if (orphans.Count > 0)
        {
            log.LogInformation("Process registry recovery: {Count} stale entries resolved.", orphans.Count);
        }
    }
}
