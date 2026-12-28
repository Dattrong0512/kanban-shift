using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KanbanShift.Cli;
using KanbanShift.Infrastructure.Credentials;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.Providers;
using KanbanShift.Modules.Sessions.SlashCommands;
using KanbanShift.Modules.Workflow;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Tests;

/// <summary>Real Kestrel host on an ephemeral loopback port (D12 security integration tests).</summary>
public sealed class HostFixture : IAsyncDisposable
{
    internal static ProviderOptions IsolatedProviders { get; } = new()
    {
        PathVariableOverride = string.Empty,
        UserProfileOverride = string.Empty,
    };

    private readonly TempDir _dir = new();
    private Func<WebApplication> _build = null!;
    public WebApplication App { get; private set; } = null!;
    public ManualTime Time { get; } = new(DateTimeOffset.UtcNow);
    public InstanceIdentity Identity { get; } = new("test-" + Guid.NewGuid().ToString("N")[..10]);
    public List<string> OpenedUrls { get; } = [];
    public LaunchContext Launch { get; } = new();
    public string Origin => App.Services.GetRequiredService<LocalEndpoint>().Origin;

    /// <summary>Isolated Credential Manager prefix so tests never touch the user's real KanbanShift secrets.</summary>
    public CredentialStore Credentials { get; } = new("KanbanShift-Test-" + Guid.NewGuid().ToString("N")[..8]);

    public static async Task<HostFixture> StartAsync(Action<IServiceCollection>? configure = null, IFileProvider? spaFiles = null)
    {
        var f = new HostFixture();
        f._build = () => KanbanShiftHost.Build(new KanbanShiftHostOptions(f._dir.AppPaths, 0, f.Identity, url => { lock (f.OpenedUrls) { f.OpenedUrls.Add(url); } }, Time: f.Time,
            Modules: AppModules.All(), Launch: f.Launch, ConfigureServices: s =>
            {
                s.AddLogging(logging =>
                {
                    logging.SetMinimumLevel(LogLevel.Warning);
                    logging.AddFilter("KanbanShift", LogLevel.Warning);
                });
                s.AddSingleton(f.Credentials);
                s.AddSingleton(IsolatedProviders);
                // Most tests end at the code review. FormalGateTests turns the last gate on, as it is in the product.
                s.AddSingleton(new WorkflowOptions { FormalRequired = false });
                // Never list the commands and skills of the person who runs the tests: the demo recording is public.
                s.AddSingleton(new SlashCommandOptions { UserHomeDirectory = "" });
                configure?.Invoke(s);
            }, SpaFiles: spaFiles));
        await f.StartHostAsync();
        return f;
    }

    /// <summary>Closes the app and starts it again with the same data and the same services. Log in again: browser sessions end with the app.</summary>
    public async Task RestartAsync()
    {
        await App.StopAsync();
        await App.DisposeAsync();
        await StartHostAsync();
    }

    private async Task StartHostAsync()
    {
        App = _build();
        _dir.AppPaths.EnsureCreated();
        await KanbanShiftHost.InitializeAsync(App);
        await App.StartAsync();
    }

    public string IssueToken() => App.Services.GetRequiredService<BootstrapTokens>().Issue();

    public HttpClient Client() => new(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = new Uri(Origin) };

    public HttpRequestMessage Post(string path, object? body = null, string? origin = "default", string? cookie = null, string? csrf = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body ?? new { }) };
        if (origin is not null)
        {
            req.Headers.Add("Origin", origin == "default" ? Origin : origin);
        }

        if (cookie is not null)
        {
            req.Headers.Add("Cookie", cookie);
        }

        if (csrf is not null)
        {
            req.Headers.Add(LocalSecurityMiddleware.CsrfHeader, csrf);
        }

        return req;
    }

    /// <returns>("name=value" cookie, csrf token)</returns>
    public async Task<(string Cookie, string Csrf)> LoginAsync()
    {
        using var c = Client();
        using var res = await c.SendAsync(Post("/api/auth/exchange", new
        {
            token = IssueToken()
        }));
        res.EnsureSuccessStatusCode();
        var setCookie = res.Headers.GetValues("Set-Cookie").Single();
        var csrf = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("csrfToken").GetString()!;
        return (setCookie.Split(';')[0], csrf);
    }

    public async ValueTask DisposeAsync()
    {
        await App.StopAsync();
        await App.DisposeAsync();
        Credentials.DeleteAll();
        _dir.Dispose();
    }
}

public class SecurityTests
{
    [Fact]
    public async Task Listens_on_loopback_only()
    {
        await using var f = await HostFixture.StartAsync();
        Assert.StartsWith("http://127.0.0.1:", f.Origin, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/api/system/info")]
    [InlineData("/hubs/app/negotiate?negotiateVersion=1")]
    public async Task Unauthenticated_api_and_hub_are_rejected(string path)
    {
        await using var f = await HostFixture.StartAsync();
        using var c = f.Client();
        var req = path.StartsWith("/hubs", StringComparison.Ordinal) ? f.Post(path) : new HttpRequestMessage(HttpMethod.Get, path);
        using var res = await c.SendAsync(req);
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("evil.example")]
    [InlineData("127.0.0.1")] // missing port
    public async Task Wrong_host_header_is_rejected_dns_rebinding(string host)
    {
        await using var f = await HostFixture.StartAsync();
        using var c = f.Client();
        var port = new Uri(f.Origin).Port;
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/auth/session");
        req.Headers.Host = host == "127.0.0.1" ? host : $"{host}:{port}";
        using var res = await c.SendAsync(req);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Theory]
    [InlineData("http://evil.example")]
    [InlineData("http://localhost")]
    [InlineData(null)]
    public async Task Exchange_requires_exact_origin(string? origin)
    {
        await using var f = await HostFixture.StartAsync();
        using var c = f.Client();
        using var res = await c.SendAsync(f.Post("/api/auth/exchange", new
        {
            token = f.IssueToken()
        }, origin));
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public async Task Exchange_sets_strict_httponly_cookie_and_token_is_single_use()
    {
        await using var f = await HostFixture.StartAsync();
        using var c = f.Client();
        var token = f.IssueToken();
        using var ok = await c.SendAsync(f.Post("/api/auth/exchange", new
        {
            token
        }));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var cookie = ok.Headers.GetValues("Set-Cookie").Single().ToLowerInvariant();
        Assert.Contains("httponly", cookie, StringComparison.Ordinal);
        Assert.Contains("samesite=strict", cookie, StringComparison.Ordinal);
        Assert.Contains("path=/", cookie, StringComparison.Ordinal);
        Assert.DoesNotContain("domain=", cookie, StringComparison.Ordinal);
        Assert.Equal("no-store", ok.Headers.CacheControl?.ToString());

        using var replay = await c.SendAsync(f.Post("/api/auth/exchange", new
        {
            token
        }));
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
    }

    [Fact]
    public async Task Expired_token_is_rejected()
    {
        await using var f = await HostFixture.StartAsync();
        using var c = f.Client();
        var token = f.IssueToken();
        f.Time.Advance(BootstrapTokens.Lifetime + TimeSpan.FromSeconds(1));
        using var res = await c.SendAsync(f.Post("/api/auth/exchange", new
        {
            token
        }));
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Concurrent_exchange_of_one_token_yields_exactly_one_session()
    {
        await using var f = await HostFixture.StartAsync();
        var token = f.IssueToken();
        var results = await Task.WhenAll(Enumerable.Range(0, 25).Select(async _ =>
        {
            using var c = f.Client();
            using var res = await c.SendAsync(f.Post("/api/auth/exchange", new
            {
                token
            }));
            return res.StatusCode;
        }));
        Assert.Equal(1, results.Count(s => s == HttpStatusCode.OK));
    }

    [Fact]
    public async Task Session_grants_access_and_mutations_need_csrf()
    {
        await using var f = await HostFixture.StartAsync();
        var (cookie, csrf) = await f.LoginAsync();
        using var c = f.Client();

        using var info = new HttpRequestMessage(HttpMethod.Get, "/api/system/info");
        info.Headers.Add("Cookie", cookie);
        using var infoRes = await c.SendAsync(info);
        Assert.Equal(HttpStatusCode.OK, infoRes.StatusCode);
        Assert.True((await infoRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("schemaVersion").GetInt64() >= 3);

        using var noCsrf = await c.SendAsync(f.Post("/api/auth/logout", cookie: cookie));
        Assert.Equal(HttpStatusCode.Forbidden, noCsrf.StatusCode);
        using var crossOrigin = await c.SendAsync(f.Post("/api/auth/logout", origin: "http://evil.example", cookie: cookie, csrf: csrf));
        Assert.Equal(HttpStatusCode.Forbidden, crossOrigin.StatusCode);
        using var logout = await c.SendAsync(f.Post("/api/auth/logout", cookie: cookie, csrf: csrf));
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);

        using var after = new HttpRequestMessage(HttpMethod.Get, "/api/system/info");
        after.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.SendAsync(after)).StatusCode);
    }

    [Fact]
    public async Task Get_is_not_accepted_for_mutation_endpoints()
    {
        await using var f = await HostFixture.StartAsync();
        var (cookie, _) = await f.LoginAsync();
        using var c = f.Client();
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/auth/logout");
        req.Headers.Add("Cookie", cookie);
        using var res = await c.SendAsync(req);
        Assert.NotEqual(HttpStatusCode.NoContent, res.StatusCode);
        Assert.True(res.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task Sessions_do_not_survive_restart()
    {
        string cookie;
        int port;
        await using (var f1 = await HostFixture.StartAsync())
        {
            (cookie, _) = await f1.LoginAsync();
            port = new Uri(f1.Origin).Port;
        }
        await using var f2 = await HostFixture.StartAsync();
        using var c = f2.Client();
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/system/info");
        req.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task Responses_carry_strict_security_headers()
    {
        await using var f = await HostFixture.StartAsync();
        using var c = f.Client();
        using var res = await c.GetAsync("/api/auth/session");
        var csp = res.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("default-src 'self'", csp, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", csp, StringComparison.Ordinal);
        // D12: only style attributes, which the diff view needs. Never inline scripts or style elements.
        Assert.Contains("; style-src-attr 'unsafe-inline';", csp, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-inline", csp.Replace("style-src-attr 'unsafe-inline'", "", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-eval", csp, StringComparison.Ordinal);
        Assert.Equal("nosniff", res.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("no-referrer", res.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal("DENY", res.Headers.GetValues("X-Frame-Options").Single());
    }

    [Theory]
    [InlineData("/board", "microphone=(self)")]
    [InlineData("/api/auth/session", "microphone=()")] // A file of the backend has the same origin, but it is not the app.
    public async Task Only_the_page_of_the_app_may_ask_for_the_microphone(string path, string expected)
    {
        await using var f = await HostFixture.StartAsync();
        using var c = f.Client();
        using var res = await c.GetAsync(path);

        var policy = res.Headers.GetValues("Permissions-Policy").Single().Split(", ");
        Assert.Equal(["camera=()", expected, "geolocation=()", "payment=()"], policy);
    }

    [Fact]
    public async Task Auth_fallback_preserves_no_store_cache_control()
    {
        using var spaDir = new TempDir();
        await File.WriteAllTextAsync(Path.Combine(spaDir.Path, "index.html"), "<!doctype html><title>KanbanShift</title>");
        using var spaFiles = new PhysicalFileProvider(spaDir.Path);
        await using var f = await HostFixture.StartAsync(spaFiles: spaFiles);
        using var c = f.Client();

        using var auth = await c.GetAsync("/auth");
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        Assert.Equal("no-store", auth.Headers.CacheControl?.ToString());

        using var app = await c.GetAsync("/board");
        Assert.Equal(HttpStatusCode.OK, app.StatusCode);
        Assert.Equal("no-cache", app.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task SignalR_requires_cookie_and_exact_origin_then_streams_events()
    {
        await using var f = await HostFixture.StartAsync();
        var (cookie, _) = await f.LoginAsync();

        HubConnection Hub(string origin) => new HubConnectionBuilder()
            .WithUrl(f.Origin + "/hubs/app", o =>
            {
                o.Headers["Cookie"] = cookie;
                o.Headers["Origin"] = origin;
            })
            .Build();

        await using (var bad = Hub("http://evil.example"))
        {
            await Assert.ThrowsAnyAsync<Exception>(() => bad.StartAsync());
        }

        await using var hub = Hub(f.Origin);
        var received = new TaskCompletionSource<JsonElement[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.On<JsonElement[]>("events", batch =>
        {
            if (batch.Any(e => e.GetProperty("type").GetString() == "TestPing"))
            {
                received.TrySetResult(batch);
            }
        });
        await hub.StartAsync();
        await f.App.Services.GetRequiredService<EventStore>().PublishAsync(EventEnvelope.Create("TestPing", new
        {
            hello = "hello — signalr"
        }));
        var batch = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var ping = batch.First(e => e.GetProperty("type").GetString() == "TestPing");
        Assert.Equal("hello — signalr", ping.GetProperty("payload").GetProperty("hello").GetString());
    }

    [Fact]
    public async Task Bootstrap_tokens_are_registered_for_redaction()
    {
        await using var f = await HostFixture.StartAsync();
        var token = f.IssueToken();
        var redacted = f.App.Services.GetRequiredService<SecretRedactor>().Redact($"GET /auth#t={token}");
        Assert.DoesNotContain(token, redacted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task System_info_reports_current_dev_version()
    {
        Assert.Matches(@"^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$", AppInfo.Version);

        await using var f = await HostFixture.StartAsync();
        var (cookie, _) = await f.LoginAsync();
        using var c = f.Client();
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/system/info");
        req.Headers.Add("Cookie", cookie);
        using var res = await c.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(AppInfo.Version, body.GetProperty("version").GetString());
    }

    [Fact]
    public async Task Test_host_suppresses_info_logs_by_default_and_preserves_warnings()
    {
        await using var f = await HostFixture.StartAsync();
        var startupLogger = f.App.Services.GetRequiredService<ILoggerFactory>().CreateLogger("KanbanShift.Startup");

        Assert.False(startupLogger.IsEnabled(LogLevel.Information));
        Assert.True(startupLogger.IsEnabled(LogLevel.Warning));
    }
}

public class SingleInstanceTests
{
    [Fact]
    public void Second_acquire_for_same_user_is_not_primary()
    {
        var id = new InstanceIdentity("si-" + Guid.NewGuid().ToString("N")[..10]);
        using var first = SingleInstance.Acquire(id);
        Assert.True(first.IsPrimary);
        // Named mutexes are re-entrant per thread, so the second acquire must run on a different OS thread.
        var second = true;
        var t = new Thread(() => { using var s = SingleInstance.Acquire(id); second = s.IsPrimary; });
        t.Start();
        t.Join();
        Assert.False(second);
    }

    [Fact]
    public async Task Pipe_opens_browser_without_returning_token_and_rejects_other_commands()
    {
        await using var f = await HostFixture.StartAsync();
        Assert.True(await InstancePipeClient.SendOpenBrowserAsync(f.Identity, TimeSpan.FromSeconds(5)));
        string url;
        lock (f.OpenedUrls)
        {
            url = Assert.Single(f.OpenedUrls);
        }

        Assert.StartsWith(f.Origin + "/auth#t=", url, StringComparison.Ordinal);

        await using var client = new System.IO.Pipes.NamedPipeClientStream(".", f.Identity.PipeName, System.IO.Pipes.PipeDirection.InOut,
            System.IO.Pipes.PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(5000);
        await client.WriteAsync("""{"command":"get-token"}"""u8.ToArray().Concat("\n"u8.ToArray()).ToArray());
        using var reader = new StreamReader(client);
        var response = await reader.ReadLineAsync();
        Assert.Contains("\"ok\":false", response, StringComparison.Ordinal);
        Assert.DoesNotContain(url.Split("#t=")[1], response!, StringComparison.Ordinal);
    }
}
