using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using KanbanShift.Infrastructure.Credentials;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.IssueTracking.Contracts;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace KanbanShift.Modules.IssueTracking;

internal sealed record JiraAuth(string ConnectionId, JiraAuthKind Kind, string? Email);

internal delegate Task<AuthorizationResult?> InteractiveAuthorization(AuthorizationCallbackContext context, CancellationToken ct);

/// <summary>
/// Long-lived MCP client to Atlassian (one per connection, F5), shared rate-limit state, and the mapping of
/// transport/tool failures to <see cref="JiraException"/>. Never logs tokens or tool payloads.
/// </summary>
internal sealed class JiraGateway : IAsyncDisposable
{
    public const string ApiTokenKind = "jira-api-token";

    private readonly JiraOptions _options;
    private readonly CredentialStore _credentials;
    private readonly SecretRedactor _redactor;
    private readonly ILogger<JiraGateway> _log;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _clientConnectionId;
    private McpClient? _client;

    public JiraGateway(JiraOptions options, CredentialStore credentials, SecretRedactor redactor, TimeProvider time, ILogger<JiraGateway> log)
    {
        _options = options;
        _credentials = credentials;
        _redactor = redactor;
        _log = log;
        RateLimit = new AtlassianRateLimit(time);
        _http = new HttpClient(new RateLimitHandler(RateLimit, time, options.MaxRateLimitWait)
        {
            InnerHandler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            },
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public AtlassianRateLimit RateLimit { get; }

    /// <summary>Connects (and, for OAuth with <paramref name="interactive"/>, signs in) and keeps the client for later calls.</summary>
    public async Task ConnectAsync(JiraAuth auth, InteractiveAuthorization? interactive, Uri? redirectUri, CancellationToken ct)
    {
        var client = await CreateClientAsync(auth, interactive, redirectUri, ct).ConfigureAwait(false);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await DisposeClientAsync().ConfigureAwait(false);
            _client = client;
            _clientConnectionId = auth.ConnectionId;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ResetAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await DisposeClientAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Calls a tool and returns its JSON result; a tool error becomes a <see cref="JiraException"/>.</summary>
    public async Task<JsonElement> CallJsonAsync(JiraAuth auth, string tool, IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        var result = await CallAsync(auth, tool, arguments, ct).ConfigureAwait(false);
        if (result.IsError)
        {
            throw ToolError(result.Text);
        }

        return ParseJson(result.Text);
    }

    public async Task<JiraToolResult> CallAsync(JiraAuth auth, string tool, IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        // Enforce read-only access even for an API token with broader permissions.
        if (tool is not ("getAccessibleAtlassianResources" or "atlassianUserInfo" or "searchJiraIssuesUsingJql" or "getJiraIssue"
            or "listJiraIssueComments" or "getConfluenceContent" or "searchConfluence" or "executeRead"))
        {
            throw new JiraException("read_only", "KanbanShift only reads Jira and Confluence.", 403);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_options.CallTimeout);
        var client = await GetClientAsync(auth, cts.Token).ConfigureAwait(false);
        try
        {
            var result = await client.CallToolAsync(tool, arguments, cancellationToken: cts.Token).ConfigureAwait(false);
            return new JiraToolResult(result.IsError == true, ResultText(result));
        }
        catch (Exception ex) when (ex is not JiraException && !(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            // A broken session is rebuilt on the next call.
            await ResetAsync().ConfigureAwait(false);
            throw Map(ex, ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ResetAsync().ConfigureAwait(false);
        _http.Dispose();
        _gate.Dispose();
    }

    private async Task<McpClient> GetClientAsync(JiraAuth auth, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_client is not null && _clientConnectionId == auth.ConnectionId)
            {
                return _client;
            }

            await DisposeClientAsync().ConfigureAwait(false);
            _client = await CreateClientAsync(auth, null, null, ct).ConfigureAwait(false);
            _clientConnectionId = auth.ConnectionId;
            return _client;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<McpClient> CreateClientAsync(JiraAuth auth, InteractiveAuthorization? interactive, Uri? redirectUri, CancellationToken ct)
    {
        var transportOptions = new HttpClientTransportOptions
        {
            Endpoint = _options.Endpoint,
            Name = "atlassian",
        };
        if (auth.Kind == JiraAuthKind.ApiToken)
        {
            var token = _credentials.Read(ApiTokenKind, auth.ConnectionId)
                        ?? throw new JiraException("reauth_required", "The Jira API token is missing. Connect Jira again.");
            _redactor.Register(token);
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{auth.Email}:{token}"));
            transportOptions.AdditionalHeaders = new Dictionary<string, string>
            {
                ["Authorization"] = new AuthenticationHeaderValue("Basic", basic).ToString(),
            };
        }
        else
        {
            transportOptions.OAuth = new ClientOAuthOptions
            {
                RedirectUri = redirectUri ?? new Uri("http://127.0.0.1/oauth/callback"),
                Scopes = [.. _options.Scopes],
                DynamicClientRegistration = new DynamicClientRegistrationOptions
                {
                    ClientName = "KanbanShift",
                },
                TokenCache = new CredentialTokenCache(_credentials, auth.ConnectionId),
                AuthorizationCallbackHandler = interactive is null ? RequireSignIn : (c, t) => interactive(c, t),
            };
        }

        var transport = new HttpClientTransport(transportOptions, _http, loggerFactory: null, ownsHttpClient: false);
        try
        {
            return await McpClient.CreateAsync(transport, new McpClientOptions
            {
                ClientInfo = new Implementation
                {
                    Name = "KanbanShift",
                    Version = typeof(JiraGateway).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
                },
            }, loggerFactory: null, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            throw Map(ex, ct);
        }
    }

    private static Task<AuthorizationResult?> RequireSignIn(AuthorizationCallbackContext context, CancellationToken ct) =>
        throw new JiraException("reauth_required", "Your Atlassian sign-in expired. Connect Jira again.");

    private async Task DisposeClientAsync()
    {
        var client = _client;
        _client = null;
        _clientConnectionId = null;
        if (client is not null)
        {
            try
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or ObjectDisposedException or OperationCanceledException)
            {
                _log.LogDebug("Closing the Atlassian MCP session failed: {Type}", ex.GetType().Name);
            }
        }
    }

    private JiraException Map(Exception ex, CancellationToken callerToken)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is JiraException jira)
            {
                return jira;
            }
        }

        _log.LogWarning("Atlassian MCP call failed: {Type} {Message}", ex.GetType().Name, _redactor.Redact(ex.Message));
        if (ex is OperationCanceledException && !callerToken.IsCancellationRequested)
        {
            return new JiraException("timeout", "Jira did not answer in time.", inner: ex);
        }

        var http = FindHttpStatus(ex);
        return http switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                new JiraException("reauth_required", "Atlassian rejected the credentials. Connect Jira again.", (int)http, ex),
            HttpStatusCode.TooManyRequests => new JiraException("rate_limited", "Jira rate limit reached. Try again in a minute.", 429, ex),
            not null => new JiraException("jira_error", $"Atlassian MCP answered HTTP {(int)http}.", (int)http, ex),
            null when ex is HttpRequestException => new JiraException("unreachable", "Cannot reach Atlassian. Check the network or proxy.", inner: ex),
            _ => new JiraException("mcp_error", "The Atlassian MCP server returned an error: " + _redactor.Redact(ex.Message), inner: ex),
        };
    }

    private static HttpStatusCode? FindHttpStatus(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is HttpRequestException { StatusCode: { } code })
            {
                return code;
            }
        }

        return null;
    }

    private static string ResultText(CallToolResult result)
    {
        if (result.StructuredContent is { } structured)
        {
            return structured.ToString();
        }

        var sb = new StringBuilder();
        foreach (var block in result.Content)
        {
            if (block is TextContentBlock text)
            {
                if (sb.Length > 0)
                {
                    sb.Append('\n');
                }

                sb.Append(text.Text);
            }
        }

        return sb.ToString();
    }

    internal static JsonElement ParseJson(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(text);
        }
    }

    /// <summary>Tool errors look like {"error": "...", "message": "...", "statusCode": 404} (PoC #14).</summary>
    internal JiraException ToolError(string text)
    {
        int? status = null;
        var message = text;
        var root = ParseJson(text);
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("statusCode", out var sc) && sc.TryGetInt32(out var n))
            {
                status = n;
            }

            if (root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
            {
                message = m.GetString() ?? text;
            }
        }

        if (message.Length > 500)
        {
            message = message[..500] + "…";
        }

        var code = status switch
        {
            400 => "bad_request",
            401 or 403 => "forbidden",
            404 => "not_found",
            429 => "rate_limited",
            _ => "jira_error",
        };
        return new JiraException(code, _redactor.Redact(message), status);
    }
}

/// <summary>Atlassian publishes X-Ratelimit-Limit/-Remaining/-Reset (epoch seconds), ~100 requests per ≤60 s (PoC #15).</summary>
internal sealed class AtlassianRateLimit(TimeProvider time)
{
    private readonly Lock _lock = new();
    private int? _remaining;
    private DateTimeOffset? _resetAt;
    private DateTimeOffset? _retryAt;

    public int? Remaining
    {
        get
        {
            lock (_lock)
            {
                return _remaining;
            }
        }
    }

    public TimeSpan DelayBeforeNext()
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (_retryAt is { } retry && retry > now)
            {
                return retry - now;
            }

            if (_remaining is <= 0 && _resetAt is { } reset && reset > now)
            {
                return reset - now;
            }

            return TimeSpan.Zero;
        }
    }

    public void Observe(HttpResponseMessage response)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (TryHeader(response, "X-Ratelimit-Remaining", out var remaining))
            {
                _remaining = (int)Math.Max(0, remaining);
            }

            if (TryHeader(response, "X-Ratelimit-Reset", out var reset))
            {
                _resetAt = DateTimeOffset.FromUnixTimeSeconds(reset);
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var delta = response.Headers.RetryAfter?.Delta
                            ?? (response.Headers.RetryAfter?.Date is { } date ? date - now : TimeSpan.FromSeconds(10));
                _retryAt = now + (delta < TimeSpan.Zero ? TimeSpan.Zero : delta);
            }
        }
    }

    private static bool TryHeader(HttpResponseMessage response, string name, out long value)
    {
        value = 0;
        return response.Headers.TryGetValues(name, out var values)
               && long.TryParse(values.FirstOrDefault(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out value);
    }
}

internal sealed class RateLimitHandler(AtlassianRateLimit state, TimeProvider time, TimeSpan maxWait) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var delay = state.DelayBeforeNext();
        if (delay > maxWait)
        {
            throw new JiraException("rate_limited", "Jira rate limit reached. Try again in a minute.", 429);
        }

        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, time, cancellationToken).ConfigureAwait(false);
        }

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        state.Observe(response);
        return response;
    }
}
