using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Realtime;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Infrastructure.Sqlite;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace KanbanShift.Infrastructure.Hosting;

public sealed record ExchangeRequest(string? Token);

internal static class ApiEndpoints
{
    public static void Map(WebApplication app)
    {
        var auth = app.MapGroup("/api/auth");

        // POST /api/auth/exchange { token } → session cookie + CSRF token (D12). Single-use, 60 s.
        auth.MapPost("/exchange", (ExchangeRequest body, HttpContext ctx, BootstrapTokens tokens, SessionStore sessions, InstanceIdentity identity) =>
        {
            if (!tokens.TryConsume(body.Token))
            {
                return Results.Json(new
                {
                    error = "invalid or expired token"
                }, statusCode: StatusCodes.Status401Unauthorized);
            }

            if (sessions.Get(ctx.Request.Cookies[identity.CookieName]) is { } existing)
            {
                return Results.Ok(new
                {
                    csrfToken = existing.CsrfToken
                });
            }

            var (id, session) = sessions.Create();
            ctx.Response.Cookies.Append(identity.CookieName, id, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Strict,
                Path = "/",
                Secure = false, // plain http on loopback
                IsEssential = true,
            });
            return Results.Ok(new
            {
                csrfToken = session.CsrfToken
            });
        });

        // GET /api/auth/session → lets a reloaded page recover its CSRF token (same-origin only; no CORS).
        auth.MapGet("/session", (HttpContext ctx) =>
            ctx.Items.TryGetValue(typeof(BrowserSession), out var s) && s is BrowserSession session
                ? Results.Ok(new
                {
                    authenticated = true,
                    csrfToken = session.CsrfToken
                })
                : Results.Ok(new
                {
                    authenticated = false
                }));

        auth.MapPost("/logout", (HttpContext ctx, SessionStore sessions, SessionConnections connections, InstanceIdentity identity) =>
        {
            var removedHash = sessions.Remove(ctx.Request.Cookies[identity.CookieName]);
            if (removedHash is not null)
            {
                connections.AbortSession(removedHash);
            }

            ctx.Response.Cookies.Delete(identity.CookieName, new CookieOptions { Path = "/", SameSite = SameSiteMode.Strict, HttpOnly = true });
            return Results.NoContent();
        });

        app.MapGet("/api/system/dead-letters", (long? after, OutboxMaintenance store, CancellationToken ct) =>
            store.ListAsync(after ?? 0, ct));
        app.MapPost("/api/system/dead-letters/{id:long}/retry", async (long id, OutboxMaintenance store, CancellationToken ct) =>
        {
            await store.RetryAsync(id, ct).ConfigureAwait(false);
            return Results.NoContent();
        });

        app.MapGet("/api/system/info", async (AppInfo info, SqliteDatabase db) =>
        {
            await using var c = await db.OpenReadAsync().ConfigureAwait(false);
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT sqlite_version(), (SELECT COALESCE(MAX(version), 0) FROM schema_migrations)";
            await using var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
            await r.ReadAsync().ConfigureAwait(false);
            var status = info.Snapshot();
            return Results.Ok(new
            {
                version = AppInfo.Version,
                startedAt = status.StartedAt,
                workingSetMb = status.WorkingSetMb,
                sqlite = r.GetString(0),
                schemaVersion = r.GetInt64(1),
                dataRoot = info.Paths.Root,
            });
        });

        app.MapGet("/api/system/update", async (HttpContext ctx, AppUpdater updater) =>
        {
            var rawRefresh = ctx.Request.Query["refresh"].ToString();
            var forceRefresh = string.Equals(rawRefresh, "1", StringComparison.Ordinal)
                               || string.Equals(rawRefresh, "true", StringComparison.OrdinalIgnoreCase);
            var status = await updater.CheckAsync(forceRefresh, ctx.RequestAborted).ConfigureAwait(false);
            return Results.Ok(status);
        });

        app.MapPost("/api/system/update/apply", async (AppUpdater updater) =>
        {
            var result = await updater.StartApplyAsync().ConfigureAwait(false);
            if (!result.Supported)
            {
                return Results.Json(new
                {
                    error = $"In-app update is only supported when running packaged {AppInfo.ExecutableName}.",
                    code = "not_supported",
                }, statusCode: StatusCodes.Status409Conflict);
            }

            return Results.Ok(result.Status);
        });
    }
}
