using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Sessions;

internal sealed partial class SessionManager : ISessionUsageQuery
{
    private const int UsageEventBatchSize = 200;

    private sealed record UsageSessionRow(
        string Id,
        string Project_Id,
        string? Ticket_Id,
        string Provider_Kind,
        string? Model,
        string? Cli_Session_Id,
        string? Workflow_Step,
        string Workspace_Path,
        string Status,
        string? Status_Code,
        string? Usage_Json,
        long Created_At,
        long? Started_At,
        long? Ended_At,
        string? Agent_Role);

    private sealed record UsageEventRow(string Session_Id, long Seq, string Type, string Payload_Json, long At);

    private sealed record ActivityCountRow(long Running, long Waiting);

    public async Task<IReadOnlyList<SessionUsageRecord>> ListUsageSinceAsync(long sinceUnixMs, CancellationToken ct = default)
    {
        List<UsageSessionRow> rows;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            rows = [.. await c.QueryAsync<UsageSessionRow>(new CommandDefinition(
                """
                SELECT id, project_id, ticket_id, provider_kind, model, cli_session_id, workflow_step, workspace_path,
                       status, status_code, usage_json, created_at, started_at, ended_at, agent_role
                FROM agent_sessions
                WHERE COALESCE(ended_at, started_at, created_at) >= @since
                   OR status IN ('queued', 'starting', 'running', 'awaitingApproval', 'idle')
                ORDER BY created_at, id
                """,
                new
                {
                    since = sinceUnixMs,
                },
                cancellationToken: ct)).ConfigureAwait(false)];

            if (rows.Count == 0)
            {
                return [];
            }

            var eventsBySession = new Dictionary<string, List<UsageEventRow>>(StringComparer.Ordinal);
            for (var i = 0; i < rows.Count; i += UsageEventBatchSize)
            {
                var batchIds = rows.Skip(i).Take(UsageEventBatchSize).Select(r => r.Id).ToArray();
                var events = await c.QueryAsync<UsageEventRow>(new CommandDefinition(
                    """
                    SELECT session_id, seq, type, payload_json, at
                    FROM session_events
                    WHERE session_id IN @ids AND type IN ('turnCompleted', 'error', 'toolStarted', 'toolCompleted')
                    ORDER BY session_id, seq
                    """,
                    new
                    {
                        ids = batchIds,
                    },
                    cancellationToken: ct)).ConfigureAwait(false);

                foreach (var evt in events)
                {
                    if (!eventsBySession.TryGetValue(evt.Session_Id, out var list))
                    {
                        list = [];
                        eventsBySession[evt.Session_Id] = list;
                    }

                    list.Add(evt);
                }
            }

            var results = new List<SessionUsageRecord>(rows.Count);
            foreach (var row in rows)
            {
                var turns = eventsBySession.TryGetValue(row.Id, out var sessionEvents)
                    ? BuildTurnUsageRecords(row, sessionEvents)
                    : [];

                results.Add(new SessionUsageRecord(
                    row.Id,
                    row.Project_Id,
                    row.Ticket_Id,
                    KindOf(row.Provider_Kind),
                    row.Model,
                    row.Cli_Session_Id,
                    row.Workspace_Path,
                    StatusOf(row.Status),
                    ParseSessionUsageJson(row),
                    row.Created_At,
                    row.Started_At,
                    row.Ended_At,
                    turns)
                {
                    AgentRole = row.Agent_Role,
                });
            }

            return results;
        }
    }

    private sealed record ConversationSessionRow(
        string Id,
        string Project_Id,
        string? Ticket_Id,
        string Provider_Kind,
        string? Cli_Session_Id,
        string? Workflow_Step,
        string Workspace_Path,
        string Status,
        long Created_At,
        long? Started_At,
        long? Ended_At);

    public async Task<IReadOnlyList<SessionConversationRecord>> ListRecentConversationsAsync(int limit = 100, CancellationToken ct = default)
    {
        var clamped = Math.Clamp(limit, 1, 500);
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<ConversationSessionRow>(new CommandDefinition(
            """
            SELECT id, project_id, ticket_id, provider_kind, cli_session_id, workflow_step, workspace_path, status,
                   created_at, started_at, ended_at
            FROM agent_sessions
            ORDER BY COALESCE(ended_at, started_at, created_at) DESC, id DESC
            LIMIT @limit
            """,
            new
            {
                limit = clamped,
            },
            cancellationToken: ct)).ConfigureAwait(false);
        return
        [
            .. rows.Select(r => new SessionConversationRecord(
                r.Id,
                r.Project_Id,
                r.Ticket_Id,
                KindOf(r.Provider_Kind),
                r.Cli_Session_Id,
                r.Workflow_Step,
                r.Workspace_Path,
                StatusOf(r.Status),
                r.Created_At,
                r.Started_At,
                r.Ended_At)),
        ];
    }

    public async Task<SessionActivityCounts> GetActivityCountsAsync(CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var row = await c.QuerySingleOrDefaultAsync<ActivityCountRow>(new CommandDefinition(
            """
            SELECT
                COALESCE(SUM(CASE WHEN status IN ('starting', 'running') THEN 1 ELSE 0 END), 0) AS Running,
                COALESCE(SUM(CASE WHEN status IN ('queued', 'awaitingApproval') THEN 1 ELSE 0 END), 0) AS Waiting
            FROM agent_sessions
            WHERE status IN ('queued', 'starting', 'running', 'awaitingApproval')
            """,
            cancellationToken: ct)).ConfigureAwait(false);

        if (row is null)
        {
            return new SessionActivityCounts(0, 0);
        }

        return new SessionActivityCounts((int)row.Running, (int)row.Waiting);
    }

    public IReadOnlyList<LiveSessionUsageDto> ListLiveUsageForTicket(string ticketId) =>
        summaryTracker.SnapshotAllForTicket(ticketId);

    private static List<SessionTurnUsageRecord> BuildTurnUsageRecords(UsageSessionRow row, List<UsageEventRow> events)
    {
        var turns = new List<SessionTurnUsageRecord>();
        var pendingTools = new Dictionary<string, long>(StringComparer.Ordinal);
        var anonToolStarts = new Queue<long>();
        var toolCalls = 0;
        long computedToolMs = 0;
        var hasComputedToolMs = false;
        (long Seq, long At, string? Code)? pendingError = null;

        foreach (var evt in events)
        {
            if (string.Equals(evt.Type, "toolStarted", StringComparison.Ordinal))
            {
                toolCalls++;
                var callId = ExtractStringField(evt.Payload_Json, "callId");
                if (!string.IsNullOrWhiteSpace(callId))
                {
                    pendingTools[callId] = evt.At;
                }
                else
                {
                    anonToolStarts.Enqueue(evt.At);
                }

                continue;
            }

            if (string.Equals(evt.Type, "toolCompleted", StringComparison.Ordinal))
            {
                var callId = ExtractStringField(evt.Payload_Json, "callId");
                if (!string.IsNullOrWhiteSpace(callId) && pendingTools.Remove(callId, out var startAt))
                {
                    computedToolMs += Math.Max(0, evt.At - startAt);
                    hasComputedToolMs = true;
                }
                else if (anonToolStarts.Count > 0)
                {
                    var anonStart = anonToolStarts.Dequeue();
                    computedToolMs += Math.Max(0, evt.At - anonStart);
                    hasComputedToolMs = true;
                }

                continue;
            }

            if (string.Equals(evt.Type, "error", StringComparison.Ordinal))
            {
                if (pendingError is { } prevErr)
                {
                    turns.Add(CreateStandaloneErrorTurn(row, prevErr.Seq, prevErr.At, prevErr.Code, toolCalls, hasComputedToolMs ? computedToolMs : null));
                    pendingTools.Clear();
                    anonToolStarts.Clear();
                    toolCalls = 0;
                    computedToolMs = 0;
                    hasComputedToolMs = false;
                }

                pendingError = (evt.Seq, evt.At, ExtractStringField(evt.Payload_Json, "code"));
                continue;
            }

            if (!string.Equals(evt.Type, "turnCompleted", StringComparison.Ordinal))
            {
                continue;
            }

            var record = BuildTurnCompletedRecord(
                row,
                evt,
                toolCalls,
                hasComputedToolMs ? computedToolMs : null,
                pendingError?.Code);

            if (record is not null)
            {
                turns.Add(record);
            }

            pendingError = null;
            pendingTools.Clear();
            anonToolStarts.Clear();
            toolCalls = 0;
            computedToolMs = 0;
            hasComputedToolMs = false;
        }

        if (pendingError is { } trailingErr)
        {
            turns.Add(CreateStandaloneErrorTurn(row, trailingErr.Seq, trailingErr.At, trailingErr.Code, toolCalls, hasComputedToolMs ? computedToolMs : null));
        }

        return turns;
    }

    private static SessionTurnUsageRecord? BuildTurnCompletedRecord(
        UsageSessionRow row,
        UsageEventRow evt,
        int observedToolCalls,
        long? observedToolMs,
        string? priorErrorCode)
    {
        if (string.IsNullOrWhiteSpace(evt.Payload_Json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(evt.Payload_Json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            JsonNode? usageNode = null;
            long? nestedDurationApiMs = null;
            string? nestedModel = null;
            if (root.TryGetProperty("usage", out var usageEl)
                && usageEl.ValueKind != JsonValueKind.Null
                && usageEl.ValueKind != JsonValueKind.Undefined)
            {
                usageNode = JsonNode.Parse(usageEl.GetRawText());
                if (usageEl.ValueKind == JsonValueKind.Object)
                {
                    nestedDurationApiMs = ReadLong(usageEl, "durationApiMs") ?? ReadLong(usageEl, "duration_api_ms");
                    nestedModel = ReadString(usageEl, "model");
                }
            }

            var rawOutcome = ReadString(root, "outcomeStatus");
            var rawStatus = ReadString(root, "status");
            var rawCode = ReadString(root, "errorCode") ?? ReadString(root, "code") ?? priorErrorCode;
            var isError = ReadBool(root, "isError") == true;
            var normalizedStatus = NormalizeOutcomeStatus(rawOutcome, rawStatus, rawCode, isError);
            var effectiveErrorCode = string.Equals(normalizedStatus, "ok", StringComparison.Ordinal) ? null : rawCode;

            var startedAtMs = ReadLong(root, "startedAtMs");
            var firstTokenAtMs = ReadLong(root, "firstTokenAtMs");
            var endedAtMs = ReadLong(root, "endedAtMs") ?? evt.At;
            var durationApiMs = ReadLong(root, "durationApiMs") ?? ReadLong(root, "duration_api_ms") ?? nestedDurationApiMs;
            var modelMs = ReadLong(root, "modelMs") ?? durationApiMs;
            var toolMs = ReadLong(root, "toolMs") ?? observedToolMs;
            var toolCalls = ReadInt(root, "toolCalls") ?? observedToolCalls;
            var model = ReadString(root, "model") ?? nestedModel;

            var meta = new JsonObject
            {
                ["seq"] = evt.Seq,
                ["eventType"] = "turnCompleted",
                ["status"] = normalizedStatus,
                ["toolCalls"] = Math.Max(0, toolCalls),
            };

            if (startedAtMs is not null)
            {
                meta["startedAtMs"] = startedAtMs.Value;
            }

            if (firstTokenAtMs is not null)
            {
                meta["firstTokenAtMs"] = firstTokenAtMs.Value;
            }

            meta["endedAtMs"] = endedAtMs;

            if (durationApiMs is not null)
            {
                meta["durationApiMs"] = durationApiMs.Value;
            }

            if (modelMs is not null)
            {
                meta["modelMs"] = modelMs.Value;
            }

            if (toolMs is not null)
            {
                meta["toolMs"] = toolMs.Value;
            }

            if (!string.IsNullOrWhiteSpace(effectiveErrorCode))
            {
                meta["errorCode"] = effectiveErrorCode;
            }

            if (!string.IsNullOrWhiteSpace(model))
            {
                meta["model"] = model;
            }

            if (!string.IsNullOrWhiteSpace(row.Workflow_Step))
            {
                meta["workflowStep"] = row.Workflow_Step;
            }

            var wrapper = new JsonObject
            {
                ["__ksTurnMeta"] = meta,
            };

            if (usageNode is not null)
            {
                wrapper["usage"] = usageNode;
            }

            return new SessionTurnUsageRecord(evt.At, JsonElement.Parse(wrapper.ToJsonString()));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static SessionTurnUsageRecord CreateStandaloneErrorTurn(
        UsageSessionRow row,
        long seq,
        long at,
        string? errorCode,
        int toolCalls,
        long? toolMs)
    {
        var normalizedStatus = NormalizeOutcomeStatus(null, "error", errorCode, isError: true);
        var meta = new JsonObject
        {
            ["seq"] = seq,
            ["eventType"] = "error",
            ["startedAtMs"] = at,
            ["endedAtMs"] = at,
            ["status"] = normalizedStatus,
            ["toolCalls"] = Math.Max(0, toolCalls),
        };

        if (!string.IsNullOrWhiteSpace(errorCode))
        {
            meta["errorCode"] = errorCode;
        }

        if (toolMs is not null)
        {
            meta["toolMs"] = toolMs.Value;
        }

        if (!string.IsNullOrWhiteSpace(row.Workflow_Step))
        {
            meta["workflowStep"] = row.Workflow_Step;
        }

        var wrapper = new JsonObject
        {
            ["__ksTurnMeta"] = meta,
        };

        return new SessionTurnUsageRecord(at, JsonElement.Parse(wrapper.ToJsonString()));
    }

    private static JsonElement? ParseSessionUsageJson(UsageSessionRow row)
    {
        var hasWorkflowStep = !string.IsNullOrWhiteSpace(row.Workflow_Step);
        var hasTerminalStatus = row.Status is "failed" or "interrupted";

        if (string.IsNullOrWhiteSpace(row.Usage_Json))
        {
            if (!hasWorkflowStep && !hasTerminalStatus)
            {
                return null;
            }

            var synth = new JsonObject();
            AttachSessionMeta(synth, row);
            return JsonElement.Parse(synth.ToJsonString());
        }

        try
        {
            if (!hasWorkflowStep && !hasTerminalStatus)
            {
                return JsonElement.Parse(row.Usage_Json);
            }

            if (JsonNode.Parse(row.Usage_Json) is JsonObject obj)
            {
                AttachSessionMeta(obj, row);
                return JsonElement.Parse(obj.ToJsonString());
            }

            return JsonElement.Parse(row.Usage_Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void AttachSessionMeta(JsonObject target, UsageSessionRow row)
    {
        var meta = new JsonObject();
        if (!string.IsNullOrWhiteSpace(row.Workflow_Step))
        {
            meta["workflowStep"] = row.Workflow_Step;
        }

        if (row.Status is "failed" or "interrupted")
        {
            meta["status"] = NormalizeOutcomeStatus(null, row.Status, row.Status_Code, row.Status == "failed");
            if (!string.IsNullOrWhiteSpace(row.Status_Code))
            {
                meta["errorCode"] = row.Status_Code;
            }
        }

        if (meta.Count > 0)
        {
            target["__ksSessionMeta"] = meta;
        }
    }

    private static string NormalizeOutcomeStatus(string? outcomeStatus, string? status, string? errorCode, bool isError)
    {
        if (!string.IsNullOrWhiteSpace(outcomeStatus))
        {
            var lowerOutcome = outcomeStatus.Trim().ToLowerInvariant();
            if (lowerOutcome is "ok" or "error" or "rate_limited" or "interrupted")
            {
                return lowerOutcome;
            }
        }

        if (!string.IsNullOrWhiteSpace(errorCode)
            && errorCode.Contains("rate_limit", StringComparison.OrdinalIgnoreCase))
        {
            return "rate_limited";
        }

        var lowerStatus = status?.Trim().ToLowerInvariant();
        if (lowerStatus is "interrupted" or "cancelled" or "aborted")
        {
            return "interrupted";
        }

        if (lowerStatus is "rate_limited")
        {
            return "rate_limited";
        }

        if (isError || lowerStatus is "failed" or "error")
        {
            return "error";
        }

        return "ok";
    }

    private static string? ExtractStringField(string payloadJson, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? ReadString(doc.RootElement, propertyName) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static long? ReadLong(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var value) ? value : null;

    private static int? ReadInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var value) ? value : null;

    private static bool? ReadBool(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop)
            ? prop.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            }
            : null;
}
