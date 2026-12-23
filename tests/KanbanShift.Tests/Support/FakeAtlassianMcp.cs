using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Protocol;

namespace KanbanShift.Tests;

/// <summary>
/// Local stand-in for the Atlassian Remote MCP server (Streamable HTTP, Basic auth + OAuth 2.1 DCR/PKCE/refresh)
/// built on the official SDK. Tools answer with JSON text like the real server, including {error, message, statusCode}
/// tool errors.
/// </summary>
public sealed class FakeAtlassianMcp : IAsyncDisposable
{
    public const string Email = "dev@example.com";
    public const string Token = "fake-atlassian-token-123";

    private static readonly string[] DefaultScopes =
    [
        "read:me",
        "read:account",
        "offline_access",
        "read:jira:agent-interface",
        "search:jira:agent-interface",
        "read:confluence:agent-interface",
        "search:confluence:agent-interface",
    ];

    private readonly WebApplication _app;
    private int _refreshAttempts;
    private int _mcpRequestCount;
    private int _unauthorizedMcpResponses;
    private int _tokenGeneration = 1;

    private FakeAtlassianMcp(WebApplication app)
    {
        _app = app;
    }

    public Uri Endpoint { get; private set; } = null!;

    public string BaseOrigin { get; private set; } = "";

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

    /// <summary>Runs before an issue is returned, with its key.</summary>
    public Action<string>? OnGetIssue { get; set; }

    /// <summary>Visible Jira projects returned by executeRead(getVisibleJiraProjects).</summary>
    public List<object> Projects { get; } =
    [
        new
        {
            key = "ABC",
            name = "Alpha Board",
        },
    ];

    /// <summary>When false, executeRead(getVisibleJiraProjects) responds with an unsupported-operation error.</summary>
    public bool SupportListProjects { get; set; } = true;

    public int UnsupportedProjectsStatus { get; set; } = StatusCodes.Status404NotFound;

    public string UnsupportedProjectsMessage { get; set; } = "Unknown operation 'getVisibleJiraProjects'.";

    public int RateLimitRemaining { get; set; } = 99;

    /// <summary>Comments returned by listJiraIssueComments, by issue key.</summary>
    public Dictionary<string, List<object>> Comments { get; } = new(StringComparer.Ordinal);

    public string ValidApiToken { get; set; } = Token;

    public bool RejectBasicAuth { get; set; }

    public int BasicAuthFailureStatus { get; set; } = StatusCodes.Status401Unauthorized;

    public string ClientId { get; set; } = "fake-dcr-client-1";

    public string CurrentAccessToken { get; set; } = "oauth-access-token-gen1-secret987654";

    public string CurrentRefreshToken { get; set; } = "oauth-refresh-token-gen1-secret987654";

    public int AccessTokenExpiresInSeconds { get; set; } = 3600;

    /// <summary>When true, the MCP endpoint rejects CurrentAccessToken with 401 so OAuth refresh is exercised.</summary>
    public bool ExpireCurrentAccessToken { get; set; }

    /// <summary>When true, every Bearer token is rejected with 401 (even after refresh), to verify single-retry guard.</summary>
    public bool AlwaysRejectBearer { get; set; }

    /// <summary>When set (e.g. 400 or 401 or 503), POST /oauth/token with grant_type=refresh_token returns this status.</summary>
    public int? FailRefreshStatus { get; set; }

    public string FailRefreshError { get; set; } = "invalid_grant";

    public int RefreshAttempts => Volatile.Read(ref _refreshAttempts);

    public int McpRequestCount => Volatile.Read(ref _mcpRequestCount);

    public int UnauthorizedMcpResponses => Volatile.Read(ref _unauthorizedMcpResponses);

    public void ResetCounters()
    {
        Volatile.Write(ref _refreshAttempts, 0);
        Volatile.Write(ref _mcpRequestCount, 0);
        Volatile.Write(ref _unauthorizedMcpResponses, 0);
    }

    public TokenContainer CreateTokenContainer(bool expired = false) => new()
    {
        TokenType = "Bearer",
        AccessToken = CurrentAccessToken,
        RefreshToken = CurrentRefreshToken,
        ExpiresIn = AccessTokenExpiresInSeconds,
        Scope = string.Join(" ", DefaultScopes),
        ObtainedAt = expired ? DateTimeOffset.UtcNow.AddHours(-2) : DateTimeOffset.UtcNow,
        ClientId = ClientId,
        TokenEndpointAuthMethod = "none",
        AuthorizationServer = BaseOrigin,
    };

    public async Task CompleteAuthorizeCallbackAsync(Uri authorizeUrl)
    {
        var query = HttpUtility.ParseQueryString(authorizeUrl.Query);
        var redirectUri = query["redirect_uri"] ?? throw new InvalidOperationException("Missing redirect_uri in authorize URL.");
        var state = query["state"] ?? throw new InvalidOperationException("Missing state in authorize URL.");
        var callback = $"{redirectUri}?code=fake-auth-code&state={Uri.EscapeDataString(state)}&iss={Uri.EscapeDataString(BaseOrigin)}";
        using var http = new HttpClient();
        using var response = await http.GetAsync(callback).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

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

        app.MapGet("/.well-known/oauth-protected-resource/v2/mcp", () => Results.Json(new
        {
            resource = self.Endpoint.AbsoluteUri,
            authorization_servers = new[] { self.BaseOrigin },
            scopes_supported = DefaultScopes,
        }));

        app.MapGet("/.well-known/oauth-authorization-server", () => Results.Json(new
        {
            issuer = self.BaseOrigin,
            authorization_endpoint = self.BaseOrigin + "/oauth/authorize",
            token_endpoint = self.BaseOrigin + "/oauth/token",
            registration_endpoint = self.BaseOrigin + "/oauth/register",
            response_types_supported = new[] { "code" },
            grant_types_supported = new[] { "authorization_code", "refresh_token" },
            token_endpoint_auth_methods_supported = new[] { "none", "client_secret_post" },
            code_challenge_methods_supported = new[] { "S256" },
            scopes_supported = DefaultScopes,
            authorization_response_iss_parameter_supported = true,
        }));

        app.MapPost("/oauth/register", async (HttpRequest req) =>
        {
            using var doc = await JsonDocument.ParseAsync(req.Body).ConfigureAwait(false);
            var redirectUris = doc.RootElement.TryGetProperty("redirect_uris", out var ru) && ru.ValueKind == JsonValueKind.Array
                ? ru.EnumerateArray().Select(x => x.GetString() ?? "").ToArray()
                : Array.Empty<string>();
            return Results.Json(new
            {
                client_id = self.ClientId,
                token_endpoint_auth_method = "none",
                redirect_uris = redirectUris,
                grant_types = new[] { "authorization_code", "refresh_token" },
                response_types = new[] { "code" },
            }, statusCode: StatusCodes.Status201Created);
        });

        app.MapPost("/oauth/token", async (HttpRequest req) => await self.HandleTokenRequestAsync(req).ConfigureAwait(false));

        app.Use(async (http, next) =>
        {
            if (!http.Request.Path.StartsWithSegments("/v2/mcp", StringComparison.Ordinal))
            {
                await next().ConfigureAwait(false);
                return;
            }

            Interlocked.Increment(ref self._mcpRequestCount);
            if (!self.TryAuthorizeMcp(http))
            {
                return;
            }

            http.Response.Headers["X-Ratelimit-Limit"] = "100";
            http.Response.Headers["X-Ratelimit-Remaining"] = self.RateLimitRemaining.ToString(CultureInfo.InvariantCulture);
            http.Response.Headers["X-Ratelimit-Reset"] = DateTimeOffset.UtcNow.AddSeconds(30).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            await next().ConfigureAwait(false);
        });
        app.MapMcp("/v2/mcp");
        await app.StartAsync().ConfigureAwait(false);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        self.BaseOrigin = address.TrimEnd('/');
        self.Endpoint = new Uri(new Uri(address), "/v2/mcp");
        return self;
    }

    private bool TryAuthorizeMcp(HttpContext http)
    {
        var authHeader = http.Request.Headers.Authorization.ToString();
        if (authHeader.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            var expectedBasic = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Email}:{ValidApiToken}"));
            if (!RejectBasicAuth && string.Equals(authHeader, expectedBasic, StringComparison.Ordinal))
            {
                return true;
            }

            Interlocked.Increment(ref _unauthorizedMcpResponses);
            http.Response.StatusCode = BasicAuthFailureStatus;
            return false;
        }

        if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var bearer = authHeader["Bearer ".Length..].Trim();
            if (!AlwaysRejectBearer && !ExpireCurrentAccessToken && string.Equals(bearer, CurrentAccessToken, StringComparison.Ordinal))
            {
                return true;
            }
        }

        Interlocked.Increment(ref _unauthorizedMcpResponses);
        http.Response.StatusCode = StatusCodes.Status401Unauthorized;
        http.Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{BaseOrigin}/.well-known/oauth-protected-resource/v2/mcp\"";
        return false;
    }

    private async Task<IResult> HandleTokenRequestAsync(HttpRequest req)
    {
        var form = await req.ReadFormAsync().ConfigureAwait(false);
        var grantType = form["grant_type"].ToString();
        var clientId = form["client_id"].ToString();
        if (!string.Equals(clientId, ClientId, StringComparison.Ordinal))
        {
            return Results.Json(new
            {
                error = "invalid_client",
                error_description = "Unknown client_id.",
            }, statusCode: StatusCodes.Status401Unauthorized);
        }

        if (grantType == "authorization_code")
        {
            return Results.Json(new
            {
                token_type = "Bearer",
                access_token = CurrentAccessToken,
                refresh_token = CurrentRefreshToken,
                expires_in = AccessTokenExpiresInSeconds,
                scope = string.Join(" ", DefaultScopes),
            });
        }

        if (grantType == "refresh_token")
        {
            Interlocked.Increment(ref _refreshAttempts);
            if (FailRefreshStatus is { } failStatus)
            {
                return Results.Json(new
                {
                    error = FailRefreshError,
                    error_description = "Refresh token was rejected.",
                }, statusCode: failStatus);
            }

            var refresh = form["refresh_token"].ToString();
            if (!string.Equals(refresh, CurrentRefreshToken, StringComparison.Ordinal))
            {
                return Results.Json(new
                {
                    error = "invalid_grant",
                    error_description = "Refresh token is invalid or revoked.",
                }, statusCode: StatusCodes.Status400BadRequest);
            }

            var gen = Interlocked.Increment(ref _tokenGeneration);
            CurrentAccessToken = $"oauth-access-token-gen{gen}-secret987654";
            CurrentRefreshToken = $"oauth-refresh-token-gen{gen}-secret987654";
            ExpireCurrentAccessToken = false;
            return Results.Json(new
            {
                token_type = "Bearer",
                access_token = CurrentAccessToken,
                refresh_token = CurrentRefreshToken,
                expires_in = AccessTokenExpiresInSeconds,
                scope = string.Join(" ", DefaultScopes),
            });
        }

        return Results.Json(new
        {
            error = "unsupported_grant_type",
        }, statusCode: StatusCodes.Status400BadRequest);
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

        if (p.Name == "getJiraIssue")
        {
            OnGetIssue?.Invoke(Str(args, "issueIdOrKey") ?? "");
        }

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
            "executeRead" => HandleExecuteRead(args),
            _ => Error(403, "Forbidden in fake."),
        };
    }

    private CallToolResult HandleExecuteRead(JsonElement args)
    {
        if (Str(args, "name") == "getVisibleJiraProjects")
        {
            if (Str(args, "cloudId") != "cloud-1" && Str(args, "cloudId") != "cloud-2")
            {
                return Error(400, "cloudId is required.");
            }

            if (!SupportListProjects)
            {
                return Error(UnsupportedProjectsStatus, UnsupportedProjectsMessage);
            }

            return Ok(new
            {
                values = Projects,
            });
        }

        return Ok(new
        {
            values = Array.Empty<object>(),
        });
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
