using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Modules.Providers.Agents;
using KanbanShift.Modules.Providers.Codex;
using KanbanShift.Modules.Providers.Contracts;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Providers;

internal sealed partial class ProviderService : IProviderQuotaReader
{
    private static readonly TimeSpan QuotaProbeTimeout = TimeSpan.FromSeconds(10);
    private const int MaxRolloutFilesToScan = 25;

    public async Task<IReadOnlyList<ProviderQuotaSummaryDto>> ListQuotasAsync(CancellationToken ct = default)
    {
        var rows = await ReadAllRowsAsync(ct).ConfigureAwait(false);
        var list = new List<ProviderQuotaSummaryDto>(ProviderCatalog.All.Length);
        foreach (var kind in ProviderCatalog.All)
        {
            ProviderQuotaDto? quota = null;
            if (rows.TryGetValue(ProviderCatalog.Db(kind), out var row) && !string.IsNullOrWhiteSpace(row.Quota_Json))
            {
                quota = DeserializeQuota(row.Quota_Json);
            }

            list.Add(new ProviderQuotaSummaryDto(kind, ProviderCatalog.DisplayName(kind), quota));
        }

        return list;
    }

    /// <summary>
    /// Refreshes cached subscription quota for one provider without ever reading CLI credential files (D5):
    /// Codex queries <c>codex app-server</c> (<c>account/rateLimits/read</c>) and falls back to passive rollout
    /// <c>token_count.rate_limits</c> JSONL logs; Claude scans recent local session logs for <c>rate_limit_event</c>.
    /// </summary>
    public async Task<ProviderQuotaSummaryDto> RefreshQuotaAsync(ProviderKind kind, CancellationToken ct = default)
    {
        if (kind == ProviderKind.GeminiCli)
        {
            return new ProviderQuotaSummaryDto(kind, ProviderCatalog.DisplayName(kind), null);
        }

        var row = await ReadRowAsync(kind, ct).ConfigureAwait(false);
        var stored = DeserializeQuota(row?.Quota_Json);
        ProviderQuotaDto? best = stored;

        if (kind == ProviderKind.Codex)
        {
            var live = await ProbeCodexQuotaLiveAsync(row?.Path_Override, ct).ConfigureAwait(false);
            if (IsNewerQuota(live, best))
            {
                best = live;
            }

            var rollout = await ScanLatestCodexRolloutQuotaAsync(ct).ConfigureAwait(false);
            if (IsNewerQuota(rollout, best) && IsFromCurrentAccount(rollout, row))
            {
                best = rollout;
            }
        }
        else if (kind == ProviderKind.ClaudeCode)
        {
            var logQuota = await ScanLatestClaudeLogQuotaAsync(ct).ConfigureAwait(false);
            if (IsNewerQuota(logQuota, best) && IsFromCurrentAccount(logQuota, row))
            {
                best = logQuota;
            }
        }

        if (best is not null && (stored is null || best.UpdatedAt > stored.UpdatedAt || best != stored))
        {
            await SaveQuotaUpsertAsync(kind, best, stored, ct).ConfigureAwait(false);
        }

        return new ProviderQuotaSummaryDto(kind, ProviderCatalog.DisplayName(kind), best);
    }

    private async Task<ProviderQuotaDto?> ProbeCodexQuotaLiveAsync(string? pathOverride, CancellationToken ct)
    {
        var exe = ProviderLocator.Find(ProviderKind.Codex, pathOverride, options);
        if (exe is null)
        {
            return null;
        }

        try
        {
            var home = EnsureCodexHome();
            var cwd = Path.GetTempPath();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(QuotaProbeTimeout);

            await using var rpc = await CodexRpc.StartAsync(launcher, exe, home, cwd, null, null, timeoutCts.Token).ConfigureAwait(false);
            await rpc.InitializeAsync(timeoutCts.Token).ConfigureAwait(false);
            return await ReadCodexQuotaAsync(rpc, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is CodexRpcException or TimeoutException or IOException or InvalidOperationException
                                       or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            log.LogDebug("Codex live quota probe did not return rate limits: {Type}", ex.GetType().Name);
            return null;
        }
    }

    /// <summary>The usage of the account that is signed in right now, or null when Codex does not report it.</summary>
    private async Task<ProviderQuotaDto?> ReadCodexQuotaAsync(CodexRpc rpc, CancellationToken ct)
    {
        try
        {
            var response = await rpc.RequestAsync("account/rateLimits/read", new JsonObject(), QuotaProbeTimeout, ct).ConfigureAwait(false);
            var payload = response?["rateLimits"] ?? response?["rate_limits"] ?? response;
            return ProviderSignals.FromCodex(payload, time.GetUtcNow().ToUnixTimeMilliseconds());
        }
        catch (Exception ex) when (ex is CodexRpcException or TimeoutException)
        {
            log.LogDebug("Codex did not report its rate limits: {Type}", ex.GetType().Name);
            return null;
        }
    }

    /// <summary>Session logs do not name the account, so entries from before the last account change do not count.</summary>
    private static bool IsFromCurrentAccount(ProviderQuotaDto? quota, ProviderRow? row) =>
        quota is not null && (row?.Quota_Since is not { } since || quota.UpdatedAt >= since);

    private async Task<ProviderQuotaDto?> ScanLatestCodexRolloutQuotaAsync(CancellationToken ct)
    {
        var sessionsDir = Path.Combine(ProviderCatalog.CodexHome(paths, options), "sessions");
        if (!Directory.Exists(sessionsDir))
        {
            return null;
        }

        List<FileInfo> files;
        try
        {
            files = Directory.EnumerateFiles(sessionsDir, "rollout-*.jsonl", SearchOption.AllDirectories)
                .Select(p => new FileInfo(p))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(MaxRolloutFilesToScan)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        ProviderQuotaDto? latest = null;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var parsed = await ReadLatestCodexQuotaFromFileAsync(file.FullName, ct).ConfigureAwait(false);
            if (IsNewerQuota(parsed, latest))
            {
                latest = parsed;
            }
        }

        return latest;
    }

    private async Task<ProviderQuotaDto?> ScanLatestClaudeLogQuotaAsync(CancellationToken ct)
    {
        var userProfile = options.UserProfileOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(userProfile))
        {
            return null;
        }

        var projectsDir = Path.Combine(userProfile, ".claude", "projects");
        if (!Directory.Exists(projectsDir))
        {
            return null;
        }

        List<FileInfo> files;
        try
        {
            files = Directory.EnumerateFiles(projectsDir, "*.jsonl", SearchOption.AllDirectories)
                .Select(p => new FileInfo(p))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(MaxRolloutFilesToScan)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        ProviderQuotaDto? latest = null;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var parsed = await ReadLatestClaudeQuotaFromFileAsync(file.FullName, ct).ConfigureAwait(false);
            if (IsNewerQuota(parsed, latest))
            {
                latest = parsed;
            }
        }

        return latest;
    }

    internal static async Task<ProviderQuotaDto?> ReadLatestCodexQuotaFromFileAsync(string filePath, CancellationToken ct = default)
    {
        ProviderQuotaDto? latest = null;
        long fileFallbackMs;
        try
        {
            fileFallbackMs = new DateTimeOffset(File.GetLastWriteTimeUtc(filePath), TimeSpan.Zero).ToUnixTimeMilliseconds();
            await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line) || !line.Contains("rate_limit", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(line);
                }
                catch (JsonException)
                {
                    continue;
                }

                using (doc)
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var ts = ParseTimestampMs(root) ?? fileFallbackMs;
                    if (TryExtractCodexRateLimitsElement(root, out var rateLimits))
                    {
                        var quota = ParseCodexRolloutRateLimits(rateLimits, ts);
                        if (IsNewerQuota(quota, latest))
                        {
                            latest = quota;
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return latest;
    }

    private static async Task<ProviderQuotaDto?> ReadLatestClaudeQuotaFromFileAsync(string filePath, CancellationToken ct)
    {
        ProviderQuotaDto? latest = null;
        long fileFallbackMs;
        try
        {
            fileFallbackMs = new DateTimeOffset(File.GetLastWriteTimeUtc(filePath), TimeSpan.Zero).ToUnixTimeMilliseconds();
            await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line) || !line.Contains("rate_limit_event", StringComparison.Ordinal))
                {
                    continue;
                }

                JsonNode? node;
                try
                {
                    node = JsonNode.Parse(line);
                }
                catch (JsonException)
                {
                    continue;
                }

                if (node is not JsonObject obj)
                {
                    continue;
                }

                var ts = ParseTimestampNodeMs(obj) ?? fileFallbackMs;
                var info = obj["rate_limit_info"] ?? obj["rateLimitInfo"];
                var quota = ProviderSignals.FromClaude(info, ts);
                if (IsNewerQuota(quota, latest))
                {
                    latest = quota;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return latest;
    }

    internal static bool TryExtractCodexRateLimitsElement(JsonElement root, out JsonElement rateLimits)
    {
        var type = ReadStr(root, "type");
        if (string.Equals(type, "event_msg", StringComparison.Ordinal)
            && root.TryGetProperty("payload", out var payload)
            && payload.ValueKind == JsonValueKind.Object
            && string.Equals(ReadStr(payload, "type"), "token_count", StringComparison.Ordinal))
        {
            if (TryGetObj(payload, "rate_limits", out rateLimits)
                || TryGetObj(payload, "rateLimits", out rateLimits))
            {
                return true;
            }

            if (TryGetObj(payload, "info", out var info)
                && (TryGetObj(info, "rate_limits", out rateLimits) || TryGetObj(info, "rateLimits", out rateLimits)))
            {
                return true;
            }
        }
        else if (string.Equals(type, "token_count", StringComparison.Ordinal))
        {
            var container = TryGetObj(root, "payload", out var p) ? p : root;
            if (TryGetObj(container, "rate_limits", out rateLimits)
                || TryGetObj(container, "rateLimits", out rateLimits))
            {
                return true;
            }
        }

        rateLimits = default;
        return false;
    }

    internal static ProviderQuotaDto? ParseCodexRolloutRateLimits(JsonElement rateLimits, long observedAtMs)
    {
        if (rateLimits.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var windows = new List<QuotaWindowDto>();
        foreach (var key in new[] { "primary", "secondary" })
        {
            if (!TryGetObj(rateLimits, key, out var windowObj))
            {
                continue;
            }

            var used = ReadDouble(windowObj, "used_percent") ?? ReadDouble(windowObj, "usedPercent");
            if (used is null)
            {
                continue;
            }

            var minutes = ReadDouble(windowObj, "window_minutes")
                ?? ReadDouble(windowObj, "window_duration_mins")
                ?? ReadDouble(windowObj, "windowDurationMins");
            var resetsAt = NormalizeEpochMs(ReadDouble(windowObj, "resets_at") ?? ReadDouble(windowObj, "resetsAt"));
            var name = minutes is { } m && m > 0 ? FormatWindowDuration(m) : key;
            var rounded = Math.Round(Math.Clamp(used.Value, 0, 100), 1);
            windows.Add(new QuotaWindowDto(name, rounded, resetsAt, rounded >= 100));
        }

        if (windows.Count == 0)
        {
            return null;
        }

        var reached = HasNonNullValue(rateLimits, "rate_limit_reached_type") || HasNonNullValue(rateLimits, "rateLimitReachedType");
        var spendControl = ReadBool(rateLimits, "spend_control_reached") == true || ReadBool(rateLimits, "spendControlReached") == true;
        var limited = reached || spendControl || windows.Any(w => w.Limited);
        long? resets = limited
            ? windows.Where(w => w.Limited).Select(w => w.ResetsAt).Max()
              ?? windows.Select(w => w.ResetsAt).Min()
            : null;
        var plan = ReadStr(rateLimits, "plan_type") ?? ReadStr(rateLimits, "planType");
        return new ProviderQuotaDto(windows, limited, resets, false, plan, observedAtMs);
    }

    private async Task SaveQuotaUpsertAsync(ProviderKind kind, ProviderQuotaDto quota, ProviderQuotaDto? previous, CancellationToken ct)
    {
        var visible = !LooksSame(previous, quota);

        await db.WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO providers(kind, quota_json) VALUES (@kind, @quota)
                ON CONFLICT(kind) DO UPDATE SET quota_json = excluded.quota_json
                """,
                new
                {
                    kind = ProviderCatalog.Db(kind),
                    quota = JsonSerializer.Serialize(quota, Json),
                },
                tx,
                cancellationToken: ct)).ConfigureAwait(false);

            if (visible)
            {
                await EventStore.AppendAsync(c, tx, EventEnvelope.Create(ProviderEvents.Changed, new
                {
                    kind = ProviderCatalog.Db(kind),
                }, at: time.GetUtcNow()), ct).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);

        if (visible)
        {
            outbox.Notify();
        }
    }

    /// <summary>True when both show the same limit state and whole percentages.</summary>
    private static bool LooksSame(ProviderQuotaDto? a, ProviderQuotaDto? b)
    {
        if (a is null || b is null)
        {
            return a is null && b is null;
        }

        return a.Limited == b.Limited
            && a.UsingOverage == b.UsingOverage
            && a.Windows.Select(w => (w.Name, Math.Round(w.UsedPercent))).SequenceEqual(b.Windows.Select(w => (w.Name, Math.Round(w.UsedPercent))));
    }

    private static ProviderQuotaDto? DeserializeQuota(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ProviderQuotaDto>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsNewerQuota(ProviderQuotaDto? candidate, ProviderQuotaDto? current) =>
        candidate is not null && candidate.Windows.Count > 0 && (current is null || candidate.UpdatedAt > current.UpdatedAt);

    private static string FormatWindowDuration(double minutes) => minutes switch
    {
        >= 1440 when minutes % 1440 == 0 => (minutes / 1440).ToString(CultureInfo.InvariantCulture) + "d",
        >= 60 when minutes % 60 == 0 => (minutes / 60).ToString(CultureInfo.InvariantCulture) + "h",
        _ => minutes.ToString(CultureInfo.InvariantCulture) + "m",
    };

    private static long? NormalizeEpochMs(double? raw)
    {
        if (raw is not { } value || !double.IsFinite(value) || value <= 0)
        {
            return null;
        }

        return value > 10_000_000_000d ? (long)value : (long)(value * 1000d);
    }

    private static long? ParseTimestampMs(JsonElement root)
    {
        if (!root.TryGetProperty("timestamp", out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var numeric))
        {
            return numeric > 10_000_000_000L ? numeric : numeric * 1000L;
        }

        if (prop.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(prop.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
        {
            return dto.ToUnixTimeMilliseconds();
        }

        return null;
    }

    private static long? ParseTimestampNodeMs(JsonObject obj)
    {
        var node = obj["timestamp"];
        if (node is JsonValue v)
        {
            if (v.TryGetValue<long>(out var numeric))
            {
                return numeric > 10_000_000_000L ? numeric : numeric * 1000L;
            }

            if (v.TryGetValue<string>(out var raw)
                && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
            {
                return dto.ToUnixTimeMilliseconds();
            }
        }

        return null;
    }

    private static bool TryGetObj(JsonElement parent, string name, out JsonElement value)
    {
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        value = default;
        return false;
    }

    private static string? ReadStr(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static double? ReadDouble(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;

    private static bool? ReadBool(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop)
            ? prop.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            }
            : null;

    private static bool HasNonNullValue(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
}
