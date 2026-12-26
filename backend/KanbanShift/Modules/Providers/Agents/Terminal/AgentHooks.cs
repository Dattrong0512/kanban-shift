using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using KanbanShift.Infrastructure.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace KanbanShift.Modules.Providers.Agents.Terminal;

/// <summary>
/// D42: a CLI in a terminal reports what it does here, with the token of its own session. A CLI waits for the answer, and goes on without one when
/// the app is closed.
/// </summary>
internal sealed class AgentHooks
{
    public const string Path = LocalSecurityMiddleware.AgentPath + "/hooks";
    private const long MaxBody = 16 * 1024 * 1024;

    private readonly ConcurrentDictionary<string, Func<JsonObject, CancellationToken, Task<JsonObject>>> _sessions = new(StringComparer.Ordinal);

    public void Listen(string sessionId, Func<JsonObject, CancellationToken, Task<JsonObject>> handler) => _sessions[sessionId] = handler;

    public void Forget(string sessionId) => _sessions.TryRemove(sessionId, out _);

    public static void Map(IEndpointRouteBuilder app) => app.MapPost(Path, async (HttpContext http, AgentHooks hooks, CancellationToken ct) =>
    {
        if (http.Items[typeof(AgentGrant)] is not AgentGrant grant || !hooks._sessions.TryGetValue(grant.SessionId, out var handler))
        {
            return Results.Json(new JsonObject());
        }

        if (http.Request.ContentLength > MaxBody)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        JsonObject? body;
        try
        {
            body = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: ct).ConfigureAwait(false) as JsonObject;
        }
        catch (JsonException)
        {
            body = null;
        }

        return Results.Json(body is null ? [] : await handler(body, ct).ConfigureAwait(false));
    });
}
