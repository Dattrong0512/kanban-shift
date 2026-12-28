using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace KanbanShift.Infrastructure.Security;

/// <summary>
/// D12 local API protection, in order:
/// 1. Host must be exactly 127.0.0.1:&lt;port&gt; (defeats DNS rebinding; forwarded headers are never trusted).
/// 2. Strict security headers on every response.
/// 3. Origin must match exactly for every mutation and for SignalR (negotiate + WebSocket).
/// 4. /api and /hubs require the session cookie (except the auth exchange/session probe).
/// 5. Mutations on /api also require X-CSRF-Token bound to the session (defense in depth).
/// 6. The Agent MCP Proxy (/mcp/agent) never accepts browser requests (any Origin is rejected) and needs a per-session
///    bearer token instead of the cookie (D14).
/// </summary>
public sealed class LocalSecurityMiddleware(RequestDelegate next, LocalEndpoint endpoint, SessionStore sessions, InstanceIdentity identity,
    AgentTokens agentTokens)
{
    public const string AgentPath = "/mcp/agent";

    public const string CsrfHeader = "X-CSRF-Token";

    public const string CspNonceItemKey = "ks:cspNonce";

    public async Task InvokeAsync(HttpContext ctx)
    {
        var req = ctx.Request;
        var path = req.Path;

        if (!string.Equals(req.Host.Value, endpoint.Host, StringComparison.OrdinalIgnoreCase))
        {
            await Reject(ctx, StatusCodes.Status400BadRequest, "invalid host").ConfigureAwait(false);
            return;
        }

        ApplyHeaders(ctx, endpoint);

        if (path.StartsWithSegments(AgentPath, StringComparison.OrdinalIgnoreCase))
        {
            await HandleAgentAsync(ctx).ConfigureAwait(false);
            return;
        }

        var isApi = path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase);
        var isHub = path.StartsWithSegments("/hubs", StringComparison.OrdinalIgnoreCase);
        var unsafeMethod = !(HttpMethods.IsGet(req.Method) || HttpMethods.IsHead(req.Method) || HttpMethods.IsOptions(req.Method));
        var isWebSocket = ctx.WebSockets.IsWebSocketRequest;

        if ((unsafeMethod || isHub || isWebSocket) && !string.Equals(req.Headers.Origin.ToString(), endpoint.Origin, StringComparison.Ordinal))
        {
            await Reject(ctx, StatusCodes.Status403Forbidden, "origin not allowed").ConfigureAwait(false);
            return;
        }

        if (isApi || isHub)
        {
            var publicAuth = path.StartsWithSegments("/api/auth/exchange", StringComparison.OrdinalIgnoreCase)
                             || path.StartsWithSegments("/api/auth/session", StringComparison.OrdinalIgnoreCase);
            var session = sessions.Get(req.Cookies[identity.CookieName]);
            if (session is null && !publicAuth)
            {
                await Reject(ctx, StatusCodes.Status401Unauthorized, "not authenticated").ConfigureAwait(false);
                return;
            }
            if (session is not null)
            {
                ctx.Items[typeof(BrowserSession)] = session;
            }

            if (isApi && unsafeMethod && !publicAuth && !FixedTimeEquals(req.Headers[CsrfHeader].ToString(), session!.CsrfToken))
            {
                await Reject(ctx, StatusCodes.Status403Forbidden, "csrf token missing or invalid").ConfigureAwait(false);
                return;
            }
        }

        await next(ctx).ConfigureAwait(false);
    }

    private async Task HandleAgentAsync(HttpContext ctx)
    {
        var req = ctx.Request;
        if (req.Headers.ContainsKey("Origin") || ctx.WebSockets.IsWebSocketRequest)
        {
            await Reject(ctx, StatusCodes.Status403Forbidden, "browser requests are not allowed").ConfigureAwait(false);
            return;
        }

        var header = req.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.Ordinal) ? header["Bearer ".Length..].Trim() : null;
        var grant = agentTokens.Validate(token);
        if (grant is null)
        {
            ctx.Response.Headers.WWWAuthenticate = "Bearer";
            await Reject(ctx, StatusCodes.Status401Unauthorized, "invalid or expired agent token").ConfigureAwait(false);
            return;
        }

        ctx.Items[typeof(AgentGrant)] = grant;
        await next(ctx).ConfigureAwait(false);
    }

    internal static void ApplyHeaders(HttpContext ctx, LocalEndpoint endpoint)
    {
        var path = ctx.Request.Path;
        var styleSrc = "'self'";
        if (HttpMethods.IsGet(ctx.Request.Method)
            && !path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase)
            && !path.StartsWithSegments("/hubs", StringComparison.OrdinalIgnoreCase)
            && !path.StartsWithSegments("/mcp", StringComparison.OrdinalIgnoreCase)
            && !path.StartsWithSegments("/assets", StringComparison.OrdinalIgnoreCase))
        {
            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            ctx.Items[CspNonceItemKey] = nonce;
            styleSrc = $"'self' 'nonce-{nonce}'";
        }

        var h = ctx.Response.Headers;
        h.ContentSecurityPolicy =
            $"default-src 'self'; script-src 'self'; style-src {styleSrc}; style-src-attr 'unsafe-inline'; img-src 'self' data:; font-src 'self'; " +
            $"connect-src 'self' ws://{endpoint.Host}; worker-src 'self' blob:; object-src 'none'; base-uri 'none'; " +
            "form-action 'self'; frame-ancestors 'none'";
        h.XContentTypeOptions = "nosniff";
        h.XFrameOptions = "DENY";
        h["Referrer-Policy"] = "no-referrer";
        h["Cross-Origin-Opener-Policy"] = "same-origin";
        h["Cross-Origin-Resource-Policy"] = "same-origin";
        // Dictation of the desktop app. A file from /api, such as evidence of a test, has the same origin and gets nothing.
        var microphone = path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase) ? "()" : "(self)";
        h["Permissions-Policy"] = $"camera=(), microphone={microphone}, geolocation=(), payment=()";
        if (ctx.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase)
            || ctx.Request.Path.StartsWithSegments("/auth", StringComparison.OrdinalIgnoreCase))
        {
            h.CacheControl = "no-store";
        }
    }

    private static bool FixedTimeEquals(string a, string b) =>
        a.Length == b.Length && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static Task Reject(HttpContext ctx, int status, string error)
    {
        ctx.Response.StatusCode = status;
        return ctx.Response.WriteAsJsonAsync(new
        {
            error
        });
    }
}
