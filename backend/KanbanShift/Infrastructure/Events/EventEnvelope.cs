using System.Text.Json;
using System.Text.Json.Serialization;

namespace KanbanShift.Infrastructure.Events;

/// <summary>Event envelope shared by the in-process bus and SignalR.</summary>
public sealed record EventEnvelope(
    string Id,
    string Type,
    long At,
    JsonElement Payload,
    string? ProjectId = null,
    string? TicketId = null,
    string? SessionId = null,
    string? WorkflowRunId = null,
    long? Seq = null)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters =
        {
            new JsonStringEnumConverter(JsonNamingPolicy.CamelCase),
        },
    };

    public static EventEnvelope Create<T>(string type, T payload, string? projectId = null, string? ticketId = null,
        string? sessionId = null, string? workflowRunId = null, long? seq = null, DateTimeOffset? at = null) =>
        new(Ulid.NewUlid(), type, (at ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds(),
            JsonSerializer.SerializeToElement(payload, Json), projectId, ticketId, sessionId, workflowRunId, seq);
}

/// <summary>Idempotent in-process handler fed by the outbox dispatcher.</summary>
public interface IEventHandler
{
    bool CanHandle(string eventType);
    Task HandleAsync(EventEnvelope envelope, CancellationToken ct);
}
