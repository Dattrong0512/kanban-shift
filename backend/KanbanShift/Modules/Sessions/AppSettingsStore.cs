using System.Globalization;
using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Sessions.Contracts;
using Microsoft.Data.Sqlite;

namespace KanbanShift.Modules.Sessions;

/// <summary>
/// Exclusive SQLite owner of the <c>app_settings</c> table (D21).
/// Persists live concurrency limits (<c>max_concurrent_agents</c>, <c>max_per_subscription</c>) and notifies listeners on updates,
/// and the context size at which chats compact themselves (<c>auto_compact_at_tokens</c>, D8).
/// </summary>
internal sealed class AppSettingsStore(
    SqliteDatabase db,
    OutboxSignal outbox,
    SessionOptions options,
    TimeProvider time) : IAppSettings, IAgentLimitsProvider
{
    internal const string MaxConcurrentAgentsKey = "max_concurrent_agents";
    internal const string MaxPerSubscriptionKey = "max_per_subscription";

    internal const string AutoCompactAtTokensKey = "auto_compact_at_tokens";
    private const string AutoCompactDefault = "default";

    private sealed record Row(string Key, string Value, long Updated_At);

    public event Action? Changed;

    public async Task<AgentConcurrencyLimits> GetLimitsAsync(CancellationToken ct = default)
    {
        var dto = await GetConcurrencyLimitsAsync(ct).ConfigureAwait(false);
        return new AgentConcurrencyLimits(dto.MaxConcurrentAgents, dto.MaxPerSubscription);
    }

    public async Task<ConcurrencyLimitsDto> GetConcurrencyLimitsAsync(CancellationToken ct = default)
    {
        var fallback = FallbackLimits();
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = (await c.QueryAsync<Row>(new CommandDefinition(
            """
            SELECT key, value, updated_at
            FROM app_settings
            WHERE key IN (@concurrentKey, @subscriptionKey)
            """, new
            {
                concurrentKey = MaxConcurrentAgentsKey,
                subscriptionKey = MaxPerSubscriptionKey,
            }, cancellationToken: ct)).ConfigureAwait(false)).ToList();

        var maxConcurrent = fallback.MaxConcurrentAgents;
        var maxPerSubscription = fallback.MaxPerSubscription;
        long? updatedAt = null;

        foreach (var row in rows)
        {
            if (string.Equals(row.Key, MaxConcurrentAgentsKey, StringComparison.Ordinal)
                && TryParseInRange(row.Value, ConcurrencyLimitsBounds.MinConcurrentAgents, ConcurrencyLimitsBounds.MaxConcurrentAgents, out var parsedConcurrent))
            {
                maxConcurrent = parsedConcurrent;
                updatedAt = updatedAt.HasValue ? Math.Max(updatedAt.Value, row.Updated_At) : row.Updated_At;
            }
            else if (string.Equals(row.Key, MaxPerSubscriptionKey, StringComparison.Ordinal)
                     && TryParseInRange(row.Value, ConcurrencyLimitsBounds.MinPerSubscription, ConcurrencyLimitsBounds.MaxPerSubscription, out var parsedSub))
            {
                maxPerSubscription = parsedSub;
                updatedAt = updatedAt.HasValue ? Math.Max(updatedAt.Value, row.Updated_At) : row.Updated_At;
            }
        }

        return new ConcurrencyLimitsDto(maxConcurrent, maxPerSubscription, updatedAt);
    }

    public async Task<ConcurrencyLimitsDto> UpdateConcurrencyLimitsAsync(int maxConcurrentAgents, int maxPerSubscription, CancellationToken ct = default)
    {
        if (maxConcurrentAgents < ConcurrencyLimitsBounds.MinConcurrentAgents || maxConcurrentAgents > ConcurrencyLimitsBounds.MaxConcurrentAgents)
        {
            throw new SessionException("invalid_limits",
                $"Agents at once must be between {ConcurrencyLimitsBounds.MinConcurrentAgents} and {ConcurrencyLimitsBounds.MaxConcurrentAgents}.");
        }

        if (maxPerSubscription < ConcurrencyLimitsBounds.MinPerSubscription || maxPerSubscription > ConcurrencyLimitsBounds.MaxPerSubscription)
        {
            throw new SessionException("invalid_limits",
                $"Per subscription must be between {ConcurrencyLimitsBounds.MinPerSubscription} and {ConcurrencyLimitsBounds.MaxPerSubscription}.");
        }

        var now = time.GetUtcNow();
        var nowMs = now.ToUnixTimeMilliseconds();
        var concurrentValue = maxConcurrentAgents.ToString(CultureInfo.InvariantCulture);
        var subscriptionValue = maxPerSubscription.ToString(CultureInfo.InvariantCulture);

        await db.WriteAsync(async (c, tx) =>
        {
            await UpsertRowAsync(c, tx, MaxConcurrentAgentsKey, concurrentValue, nowMs, ct).ConfigureAwait(false);
            await UpsertRowAsync(c, tx, MaxPerSubscriptionKey, subscriptionValue, nowMs, ct).ConfigureAwait(false);
            await EventStore.AppendAsync(c, tx, EventEnvelope.Create(SessionEventTypes.ConcurrencyLimitsChanged, new
            {
                maxConcurrentAgents,
                maxPerSubscription,
                updatedAt = nowMs,
            }, at: now), ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        var dto = new ConcurrencyLimitsDto(maxConcurrentAgents, maxPerSubscription, nowMs);
        outbox.Notify();
        Changed?.Invoke();
        return dto;
    }

    public async Task<AutoCompactDto> GetAutoCompactAsync(CancellationToken ct = default)
    {
        var stored = await GetValueAsync(AutoCompactAtTokensKey, ct).ConfigureAwait(false);
        return long.TryParse(stored, NumberStyles.None, CultureInfo.InvariantCulture, out var tokens) && AutoCompactChoices.IsValid(tokens)
            ? new AutoCompactDto(tokens)
            : new AutoCompactDto(null);
    }

    public async Task<AutoCompactDto> UpdateAutoCompactAsync(long? thresholdTokens, CancellationToken ct = default)
    {
        if (thresholdTokens is { } tokens && !AutoCompactChoices.IsValid(tokens))
        {
            throw new SessionException("invalid_auto_compact",
                "Auto-compact must be Default or one of " + string.Join(", ", AutoCompactChoices.Tokens.Select(AutoCompactChoices.Label)) + ".");
        }

        await SetValueAsync(AutoCompactAtTokensKey, thresholdTokens?.ToString(CultureInfo.InvariantCulture) ?? AutoCompactDefault, ct).ConfigureAwait(false);
        return new AutoCompactDto(thresholdTokens);
    }

    public async Task<string?> GetValueAsync(string key, CancellationToken ct = default)
    {
        ValidateKey(key);
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT value FROM app_settings WHERE key = @key", new
            {
                key = key.Trim(),
            }, cancellationToken: ct)).ConfigureAwait(false);
    }

    public async Task SetValueAsync(string key, string value, CancellationToken ct = default)
    {
        var normalizedKey = ValidateKey(key);
        ArgumentNullException.ThrowIfNull(value);

        var nowMs = time.GetUtcNow().ToUnixTimeMilliseconds();
        await db.WriteAsync((c, tx) => UpsertRowAsync(c, tx, normalizedKey, value, nowMs, ct), ct).ConfigureAwait(false);

        if (normalizedKey is MaxConcurrentAgentsKey or MaxPerSubscriptionKey)
        {
            Changed?.Invoke();
        }
    }

    private ConcurrencyLimitsDto FallbackLimits() => new(
        Math.Max(ConcurrencyLimitsBounds.MinConcurrentAgents, options.MaxConcurrent),
        Math.Max(ConcurrencyLimitsBounds.MinPerSubscription, options.MaxPerSubscriptionProvider),
        null);

    private static Task<int> UpsertRowAsync(SqliteConnection c, SqliteTransaction tx, string key, string value, long updatedAt, CancellationToken ct) =>
        c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO app_settings(key, value, updated_at)
            VALUES (@key, @value, @updatedAt)
            ON CONFLICT(key) DO UPDATE SET
                value = excluded.value,
                updated_at = excluded.updated_at
            """, new
            {
                key,
                value,
                updatedAt,
            }, tx, cancellationToken: ct));

    private static bool TryParseInRange(string raw, int min, int max, out int parsed)
    {
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max)
        {
            parsed = value;
            return true;
        }

        parsed = 0;
        return false;
    }

    private static string ValidateKey(string? key)
    {
        var trimmed = (key ?? string.Empty).Trim();
        if (trimmed.Length == 0 || trimmed.Length > 128)
        {
            throw new SessionException("invalid_setting_key", "Setting key must be between 1 and 128 characters.");
        }

        return trimmed;
    }
}
