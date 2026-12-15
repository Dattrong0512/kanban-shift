using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

namespace KanbanShift.Tests;

/// <summary>
/// Local stand-in for the Atlassian Remote MCP server (Streamable HTTP, Basic auth) built on the official SDK.
/// Tools answer with JSON text like the real server, including {error, message, statusCode} tool errors.
/// </summary>
public sealed class FakeAtlassianMcp : IAsyncDisposable
{
    public const string Email = "dev@example.com";
    public const string Token = "fake-atlassian-token-123";

    private readonly WebApplication _app;

    private FakeAtlassianMcp(WebApplication app)
    {
        _app = app;
    }

    public Uri Endpoint { get; private set; } = null!;

    public ConcurrentQueue<(string Tool, JsonElement Args)> Calls { get; } = new();

    public List<object> Sites { get; } =
    [
        new
        {
            id = "cloud-1",
            name = "acme",
            url = "https://acme.atlassian.net",
            scopes = new[] { "read:jira-work" },
        },
    ];

    /// <summary>All issues known to the fake, by key; search returns them in pages of maxResults.</summary>
    public Dictionary<string, object> Issues { get; } = new(StringComparer.Ordinal);

    public int RateLimitRemaining { get; set; } = 99;

    /// <summary>Comments returned by listJiraIssueComments, by issue key.</summary>
    public Dictionary<string, List<object>> Comments { get; } = new(StringComparer.Ordinal);

    public static async Task<FakeAtlassianMcp> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        FakeAtlassianMcp? self = null;
        builder.Services
            .AddMcpServer(o => o.ServerInfo = new Implementation
            {
                Name = "fake-atlassian",
                Version = "1.0.0",
            })
            .WithHttpTransport(o => o.Stateless = true)
            .WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult
            {
                Tools = [.. ToolNames.Select(n => new Tool
                {
                    Name = n,
                    InputSchema = JsonElement.Parse("""{"type":"object"}"""),
                })],
            }))
            .WithCallToolHandler((ctx, _) => ValueTask.FromResult(self!.Handle(ctx.Params!)));

        var app = builder.Build();
        self = new FakeAtlassianMcp(app);
        var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Email}:{Token}"));
        app.Use(async (http, next) =>
        {
            if (http.Request.Headers.Authorization.ToString() != expected)
            {
                http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            http.Response.Headers["X-Ratelimit-Limit"] = "100";
            http.Response.Headers["X-Ratelimit-Remaining"] = self.RateLimitRemaining.ToString(System.Globalization.CultureInfo.InvariantCulture);
            http.Response.Headers["X-Ratelimit-Reset"] = DateTimeOffset.UtcNow.AddSeconds(30).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
            await next();
        });
        app.MapMcp("/v2/mcp");
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        self.Endpoint = new Uri(new Uri(address), "/v2/mcp");
        return self;
    }

    public static readonly string[] ToolNames =
    [
        "getAccessibleAtlassianResources",
        "atlassianUserInfo",
        "searchJiraIssuesUsingJql",
        "getJiraIssue",
        "listJiraIssueComments",
        "executeRead",
        "executeWrite",
        "executeDestructive",
        "discover",
        "search",
    ];

    public void AddIssue(string key, string summary, string description, string status = "To Do", object? customFields = null) =>
        Issues[key] = new
        {
            key,
            fields = new
            {
                summary,
                description,
                status = new
                {
                    name = status,
                },
                issuetype = new
                {
                    name = "Story",
                },
                priority = new
                {
                    name = "Medium",
                },
                labels = new[] { "web" },
                updated = "2026-12-15T09:30+0700",
                customFields,
                comment = new
                {
                    total = 0,
                },
            },
        };

    private CallToolResult Handle(CallToolRequestParams p)
    {
        var args = JsonSerializer.SerializeToElement(p.Arguments ?? new Dictionary<string, JsonElement>());
        Calls.Enqueue((p.Name, args));
        return p.Name switch
        {
            "getAccessibleAtlassianResources" => Ok(Sites),
            "atlassianUserInfo" => Ok(new
            {
                account_id = "acc-1",
                email = Email,
                name = "Dev",
            }),
            "searchJiraIssuesUsingJql" => Search(args),
            "getJiraIssue" => Issues.TryGetValue(Str(args, "issueIdOrKey") ?? "", out var issue)
                ? Ok(issue)
                : Error(404, "Issue does not exist or you do not have permission to see it."),
            "listJiraIssueComments" => Ok(new
            {
                comments = Comments.GetValueOrDefault(Str(args, "issueIdOrKey") ?? "") ?? [],
                startAt = 0,
                maxResults = 50,
                total = (Comments.GetValueOrDefault(Str(args, "issueIdOrKey") ?? "") ?? []).Count,
                isLast = true,
            }),
            "executeRead" => Ok(new
            {
                values = Array.Empty<object>(),
            }),
            _ => Error(403, "Forbidden in fake."),
        };
    }

    private CallToolResult Search(JsonElement args)
    {
        if (Str(args, "cloudId") != "cloud-1" && Str(args, "cloudId") != "cloud-2")
        {
            return Error(400, "cloudId is required.");
        }

        var max = args.TryGetProperty("maxResults", out var m) && m.TryGetInt32(out var n) ? n : 50;
        var start = int.TryParse(Str(args, "nextPageToken")?.Replace("page-", "", StringComparison.Ordinal), out var s) ? s : 0;
        var all = Issues.Values.ToList();
        var page = all.Skip(start).Take(max).ToList();
        var last = start + max >= all.Count;
        return last
            ? Ok(new
            {
                issues = page,
                isLast = true,
            })
            : Ok(new
            {
                issues = page,
                nextPageToken = "page-" + (start + max),
                isLast = false,
            });
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static CallToolResult Ok(object payload) => new()
    {
        Content = [new TextContentBlock
        {
            Text = JsonSerializer.Serialize(payload),
        }],
    };

    private static CallToolResult Error(int status, string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock
        {
            Text = JsonSerializer.Serialize(new
            {
                error = "Error",
                message,
                statusCode = status,
            }),
        }],
    };

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
