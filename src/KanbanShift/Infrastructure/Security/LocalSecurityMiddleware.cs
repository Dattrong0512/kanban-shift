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
/// </summary>
public sealed class LocalSecurityMiddleware(RequestDelegate next, LocalEndpoint endpoint, SessionStore sessions, InstanceIdentity identity)
{
    public const string CsrfHeader = "X-CSRF-Token";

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

    internal static void ApplyHeaders(HttpContext ctx, LocalEndpoint endpoint)
    {
        var h = ctx.Response.Headers;
        h.ContentSecurityPolicy =
            "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; font-src 'self'; " +
            $"connect-src 'self' ws://{endpoint.Host}; worker-src 'self' blob:; object-src 'none'; base-uri 'none'; " +
            "form-action 'self'; frame-ancestors 'none'";
        h.XContentTypeOptions = "nosniff";
        h.XFrameOptions = "DENY";
        h["Referrer-Policy"] = "no-referrer";
        h["Cross-Origin-Opener-Policy"] = "same-origin";
        h["Cross-Origin-Resource-Policy"] = "same-origin";
        h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=()";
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
