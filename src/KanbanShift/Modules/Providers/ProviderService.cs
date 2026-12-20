using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Credentials;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Providers.Codex;
using KanbanShift.Modules.Providers.Contracts;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Providers;

/// <summary>
/// Detection, login state and profiles (D4, D5). Login state comes from the CLIs' own commands (claude auth status,
/// codex app-server account/read) run with the allowlisted environment; credential files are never read.
/// </summary>
internal sealed partial class ProviderService(
    SqliteDatabase db,
    OutboxSignal outbox,
    ProcessLauncher launcher,
    AdditionalCli additional,
    CredentialStore credentials,
    ITerminalLauncher terminal,
    AppPaths paths,
    ProviderOptions options,
    SecretRedactor redactor,
    TimeProvider time,
    ILogger<ProviderService> log) : IProviderRegistry, IDisposable
{
    public const string ApiKeyKind = "provider-key";
    internal const int CurrentProbeSchemaVersion = 2;
    internal static readonly TimeSpan CacheMaxAge = TimeSpan.FromHours(24);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private const string ProviderColumns = "kind, executable_path, path_override, version, detected_at, auth_state, auth_method, auth_plan, auth_account, auth_detail, auth_checked_at, models_json, sandbox_status, quota_json, cli_file_size, cli_mtime_ms, probe_schema_version";
    private const string ProfileColumns = "id, provider_kind, name, auth_mode, credential_ref, default_model, is_default";

    // One gate per provider: probes of different CLIs run side by side, while a refresh and a path change for the same CLI never overlap.
    private readonly Dictionary<ProviderKind, SemaphoreSlim> _gates = Enum.GetValues<ProviderKind>().ToDictionary(k => k, _ => new SemaphoreSlim(1, 1));
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _probeSync = new();
    private readonly Dictionary<ProviderKind, InFlightProbe> _inFlight = [];
    private readonly HashSet<Task> _loginWatchers = [];

    private sealed class InFlightProbe(CancellationToken shutdownToken)
    {
        public CancellationTokenSource Cts { get; } = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
        public Task Task { get; set; } = Task.CompletedTask;
        public bool Force { get; set; }
        public bool ProbingStarted { get; set; }
        public bool Superseded { get; set; }
        public int ExplicitWaiters { get; set; }
    }

    private sealed record ProviderRow(
        string Kind,
        string? Executable_Path,
        string? Path_Override,
        string? Version,
        long? Detected_At,
        string Auth_State,
        string? Auth_Method,
        string? Auth_Plan,
        string? Auth_Account,
        string? Auth_Detail,
        long? Auth_Checked_At,
        string Models_Json,
        string? Sandbox_Status,
        string? Quota_Json,
        long? Cli_File_Size = null,
        long? Cli_Mtime_Ms = null,
        long Probe_Schema_Version = 0);

    private sealed record ProfileRow(string Id, string Provider_Kind, string Name, string Auth_Mode, string? Credential_Ref, string? Default_Model,
        long Is_Default);

    private sealed record Detection(string? Path, string? Version, AuthState Auth, string? Method, string? Plan, string? Account, string? Detail,
        IReadOnlyList<ModelDto> Models, string? Sandbox);

    // ---------------------------------------------------------------- queries

    public async Task<IReadOnlyList<ProviderStatusDto>> ListAsync(CancellationToken ct = default)
    {
        await EnsureProfilesAsync(ct).ConfigureAwait(false);
        var rows = await ReadAllRowsAsync(ct).ConfigureAwait(false);
        var pending = new List<Task>();
        foreach (var kind in ProviderCatalog.All)
        {
            if (!rows.TryGetValue(ProviderCatalog.Db(kind), out var existing) || existing.Detected_At is null)
            {
                pending.Add(StartOrJoinProbeAsync(kind, force: false, isBackgroundStartup: false, ct));
            }
            else if (IsCacheStale(existing))
            {
                TriggerBackgroundReprobe(kind);
            }
        }

        if (pending.Count > 0)
        {
            await AwaitImplicitProbesAsync(Task.WhenAll(pending), ct).ConfigureAwait(false);
            rows = await ReadAllRowsAsync(ct).ConfigureAwait(false);
        }

        var profiles = await ReadAllProfilesAsync(ct).ConfigureAwait(false);
        return [.. ProviderCatalog.All.Select(k => ToDto(k, rows.GetValueOrDefault(ProviderCatalog.Db(k)), profiles))];
    }

    public async Task<ProviderStatusDto> GetAsync(ProviderKind kind, CancellationToken ct = default)
    {
        await EnsureProfilesAsync(ct).ConfigureAwait(false);
        var row = await ReadRowAsync(kind, ct).ConfigureAwait(false);
        if (row?.Detected_At is null)
        {
            await AwaitImplicitProbesAsync(StartOrJoinProbeAsync(kind, force: false, isBackgroundStartup: false, ct), ct).ConfigureAwait(false);
            row = await ReadRowAsync(kind, ct).ConfigureAwait(false);
        }
        else if (IsCacheStale(row))
        {
            TriggerBackgroundReprobe(kind);
        }

        var profiles = await ReadAllProfilesAsync(ct).ConfigureAwait(false);
        return ToDto(kind, row, profiles);
    }

    /// <summary>
    /// A read never fails because a first-time probe did: the caller gets what is stored, and the next read or Refresh retries
    /// while detectedAt is still null. Detection errors themselves are saved as data by DetectAndSaveCoreAsync.
    /// </summary>
    private async Task AwaitImplicitProbesAsync(Task probes, CancellationToken ct)
    {
        try
        {
            await probes.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log.LogWarning("Provider detection did not complete: {Type}", ex.GetType().Name);
        }
    }

    // ---------------------------------------------------------------- detection

    internal async Task DetectOnStartupAsync(CancellationToken ct)
    {
        await EnsureProfilesAsync(ct).ConfigureAwait(false);
        var rows = await ReadAllRowsAsync(ct).ConfigureAwait(false);
        var pending = new List<Task>();
        foreach (var kind in ProviderCatalog.All)
        {
            ct.ThrowIfCancellationRequested();
            if (!rows.TryGetValue(ProviderCatalog.Db(kind), out var existing) || existing.Detected_At is null)
            {
                pending.Add(StartOrJoinProbeAsync(kind, force: false, isBackgroundStartup: true, ct));
            }
            else if (IsCacheStale(existing))
            {
                pending.Add(StartOrJoinProbeAsync(kind, force: true, isBackgroundStartup: true, ct));
            }
        }

        await Task.WhenAll(pending).ConfigureAwait(false);
    }

    internal static (long? Size, long? MtimeMs) StatExecutable(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return (null, null);
        }

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return (null, null);
            }

            return (info.Length, new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return (null, null);
        }
    }

    private bool IsCacheStale(ProviderRow row)
    {
        if (row.Detected_At is null)
        {
            return true;
        }

        if (row.Probe_Schema_Version < CurrentProbeSchemaVersion)
        {
            return true;
        }

        var ageMs = time.GetUtcNow().ToUnixTimeMilliseconds() - row.Detected_At.Value;
        if (ageMs >= (long)CacheMaxAge.TotalMilliseconds)
        {
            return true;
        }

        if (row.Executable_Path is not null)
        {
            var (size, mtimeMs) = StatExecutable(row.Executable_Path);
            if (size != row.Cli_File_Size || mtimeMs != row.Cli_Mtime_Ms)
            {
                return true;
            }
        }

        return false;
    }

    private void TriggerBackgroundReprobe(ProviderKind kind)
    {
        if (_shutdown.IsCancellationRequested)
        {
            return;
        }

        lock (_probeSync)
        {
            if (_inFlight.TryGetValue(kind, out var existing) && !existing.Superseded && !existing.Task.IsCompleted)
            {
                existing.Force = true;
                return;
            }

            var probe = new InFlightProbe(_shutdown.Token)
            {
                Force = true,
            };
            _inFlight[kind] = probe;
            probe.Task = Task.Run(() => RunProbeExclusiveAsync(kind, probe), CancellationToken.None);
        }
    }

    internal async Task StopPendingProbesAsync()
    {
        Task[] activeTasks;
        lock (_probeSync)
        {
            activeTasks = [.. _inFlight.Values.Select(p => p.Task), .. _loginWatchers];
        }

        try
        {
            await _shutdown.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }

        foreach (var task in activeTasks)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                // Shutdown must not fail because a probe did; its waiters already saw the error.
                log.LogDebug("A provider probe failed while shutting down: {Type}", ex.GetType().Name);
            }
        }
    }

    public async Task<ProviderStatusDto> RefreshAsync(ProviderKind kind, CancellationToken ct = default)
    {
        await StartOrJoinProbeAsync(kind, force: true, isBackgroundStartup: false, ct).ConfigureAwait(false);
        return await GetAsync(kind, ct).ConfigureAwait(false);
    }

    private async Task StartOrJoinProbeAsync(ProviderKind kind, bool force, bool isBackgroundStartup, CancellationToken ct)
    {
        InFlightProbe probe;
        lock (_probeSync)
        {
            if (_inFlight.TryGetValue(kind, out var existing) && !existing.Superseded && !existing.Task.IsCompleted)
            {
                if (force)
                {
                    existing.Force = true;
                }

                probe = existing;
            }
            else
            {
                probe = new InFlightProbe(_shutdown.Token)
                {
                    Force = force,
                };

                // Register first, then run on the thread pool. SQLite calls complete inline, so a probe that finds nothing to run
                // (CLI not installed, or already detected) can finish before this method returns. Started inline, it would unregister
                // itself before being registered, leave a finished probe behind, and every later Refresh would join it and never probe.
                _inFlight[kind] = probe;
                probe.Task = Task.Run(() => RunProbeExclusiveAsync(kind, probe), CancellationToken.None);
            }

            if (!isBackgroundStartup)
            {
                probe.ExplicitWaiters++;
            }
        }

        try
        {
            await probe.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (!isBackgroundStartup)
            {
                lock (_probeSync)
                {
                    probe.ExplicitWaiters--;
                }
            }
        }
    }

    private async Task RunProbeExclusiveAsync(ProviderKind kind, InFlightProbe probe)
    {
        var token = probe.Cts.Token;
        var gate = _gates[kind];
        try
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var current = await ReadRowAsync(kind, token).ConfigureAwait(false);
                lock (_probeSync)
                {
                    if (!probe.Force && current?.Detected_At is not null)
                    {
                        if (_inFlight.TryGetValue(kind, out var registered) && ReferenceEquals(registered, probe))
                        {
                            _inFlight.Remove(kind);
                        }

                        return;
                    }

                    probe.ProbingStarted = true;
                }

                await DetectAndSaveCoreAsync(kind, current?.Path_Override, token).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
        catch (OperationCanceledException) when (probe.Superseded || _shutdown.IsCancellationRequested)
        {
            // Superseded by an explicit path override or cancelled during host shutdown.
        }
        catch (ObjectDisposedException) when (_shutdown.IsCancellationRequested)
        {
            // Expected during rapid test host teardown.
        }
        finally
        {
            lock (_probeSync)
            {
                if (_inFlight.TryGetValue(kind, out var registered) && ReferenceEquals(registered, probe))
                {
                    _inFlight.Remove(kind);
                }
            }

            probe.Cts.Dispose();
        }
    }

    private async Task DetectAndSaveCoreAsync(ProviderKind kind, string? pathOverride, CancellationToken ct)
    {
        var path = ProviderLocator.Find(kind, pathOverride, options);
        Detection detection;
        if (path is null)
        {
            detection = new Detection(null, null, AuthState.Unknown, null, null, null,
                pathOverride is null ? "Not installed." : "The configured executable does not exist.", [], null);
        }
        else
        {
            try
            {
                detection = kind == ProviderKind.ClaudeCode
                    ? await DetectClaudeAsync(path, ct).ConfigureAwait(false)
                    : await DetectCodexAsync(path, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Save the failure as the result so the card shows why, instead of the providers list failing with a 500.
                var reason = redactor.Redact(ex.Message);
                log.LogWarning("{Kind} detection failed: {Reason}", ProviderCatalog.Db(kind), reason);
                detection = new Detection(path, null, AuthState.Unknown, null, null, null, "Detection failed: " + reason, [], null);
            }
        }

        await SaveDetectionAsync(kind, detection, ct).ConfigureAwait(false);
    }

    private async Task<Detection> DetectClaudeAsync(string exe, CancellationToken ct)
    {
        var cwd = Path.GetTempPath();
        var version = await RunAsync(exe, ["--version"], cwd, null, ct).ConfigureAwait(false);
        var ver = ParseVersion(version.Stdout);
        var status = await RunAsync(exe, ["auth", "status"], cwd, null, ct).ConfigureAwait(false);
        AuthState auth;
        string? method = null;
        string? plan = null;
        string? account = null;
        string? detail = null;
        try
        {
            var json = JsonNode.Parse(status.Stdout.Trim()) as JsonObject;
            var loggedIn = json?["loggedIn"]?.GetValue<bool>() == true;
            auth = loggedIn ? AuthState.LoggedIn : AuthState.LoggedOut;
            method = json?["authMethod"]?.GetValue<string>();
            plan = json?["subscriptionType"]?.GetValue<string>();
            account = json?["email"]?.GetValue<string>();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            auth = AuthState.Unknown;
            detail = status.TimedOut ? "claude auth status timed out." : "Could not read claude auth status.";
        }

        var models = await ClaudeModelsAsync(exe, cwd, ct).ConfigureAwait(false);
        return new Detection(exe, ver, auth, method, plan, account, detail, models, null);
    }

    /// <summary>Effort levels as the CLI reports them; only short lowercase words are kept (they become CLI arguments).</summary>
    private static List<string> EffortList(JsonArray? values) =>
        [.. (values ?? []).Select(EffortValue).OfType<string>().Distinct(StringComparer.Ordinal)];

    private static string? EffortValue(JsonNode? value) =>
        value?.GetValueKind() == JsonValueKind.String && value.GetValue<string>() is { } s && s.Trim() is { } trimmed && EffortLevels.IsValid(trimmed)
            ? trimmed
            : null;

    private static string? StringNode(JsonObject obj, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (obj[key] is JsonValue value && value.GetValueKind() == JsonValueKind.String)
            {
                var text = value.GetValue<string>().Trim();
                if (text.Length > 0)
                {
                    return text;
                }
            }
        }

        return null;
    }

    private static bool? BoolNode(JsonObject obj, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (obj[key] is JsonValue value)
            {
                if (value.GetValueKind() == JsonValueKind.True)
                {
                    return true;
                }

                if (value.GetValueKind() == JsonValueKind.False)
                {
                    return false;
                }
            }
        }

        return null;
    }

    private static JsonArray? ArrayNode(JsonObject obj, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (obj[key] is JsonArray array)
            {
                return array;
            }
        }

        return null;
    }

    internal static IReadOnlyList<ModelDto> ClaudeFallbackModels() =>
    [
        new ModelDto("claude-sonnet-4-6", "Claude Sonnet 4.6 (claude-sonnet-4-6)", true, ["low", "medium", "high"], "medium"),
        new ModelDto("claude-opus-4-6", "Claude Opus 4.6 (claude-opus-4-6)", false, ["low", "medium", "high", "max"], "high"),
        new ModelDto("claude-haiku-4-5", "Claude Haiku 4.5 (claude-haiku-4-5)", false, []),
    ];

    internal static List<ModelDto> ParseClaudeModels(JsonArray? rawModels)
    {
        var objects = (rawModels ?? []).OfType<JsonObject>().ToList();
        if (objects.Count == 0)
        {
            return [.. ClaudeFallbackModels()];
        }

        string? defaultHint = null;
        List<string> defaultHintEfforts = [];
        foreach (var m in objects)
        {
            var rawId = StringNode(m, "value", "id", "model") ?? "";
            var rawName = StringNode(m, "displayName", "display_name", "name") ?? "";
            if (!IsClaudeDefaultPseudoModel(rawId, rawName))
            {
                continue;
            }

            defaultHint = StringNode(m, "resolvedModel", "resolved_model", "modelId", "model_id", "description", "displayName", "display_name");
            var hintSupportsEffort = BoolNode(m, "supportsEffort", "supports_effort");
            if (hintSupportsEffort != false)
            {
                defaultHintEfforts = EffortList(ArrayNode(m, "supportedEffortLevels", "supported_effort_levels", "effortLevels"));
            }
        }

        var parsed = new List<(ModelDto Model, string? ResolvedId, string? Description)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in objects)
        {
            var id = StringNode(m, "value", "id", "model") ?? "";
            var rawDisplay = StringNode(m, "displayName", "display_name", "name") ?? "";
            if (id.Length == 0 || IsClaudeDefaultPseudoModel(id, rawDisplay) || !seen.Add(id))
            {
                continue;
            }

            var description = StringNode(m, "description");
            var resolved = StringNode(m, "resolvedModel", "resolved_model", "modelId", "model_id");
            if (string.Equals(resolved, "default", StringComparison.OrdinalIgnoreCase))
            {
                resolved = null;
            }

            var displayName = FormatClaudeDisplayName(id, rawDisplay, resolved, description);
            var supportsEffort = BoolNode(m, "supportsEffort", "supports_effort");
            var efforts = ResolveClaudeEfforts(id, resolved, displayName, supportsEffort,
                ArrayNode(m, "supportedEffortLevels", "supported_effort_levels", "effortLevels"));
            var defaultEffort = EffortValue(m["defaultEffort"] ?? m["default_effort"] ?? m["defaultEffortLevel"]);
            if (defaultEffort is not null && !efforts.Contains(defaultEffort, StringComparer.Ordinal))
            {
                defaultEffort = null;
            }

            var explicitDefault = BoolNode(m, "isDefault", "is_default") == true;
            parsed.Add((new ModelDto(id, displayName, explicitDefault, efforts, defaultEffort, description), resolved, description));
        }

        if (parsed.Count == 0)
        {
            return [.. ClaudeFallbackModels()];
        }

        var defaultIndex = parsed.FindIndex(item => item.Model.IsDefault);
        if (defaultIndex < 0 && !string.IsNullOrWhiteSpace(defaultHint))
        {
            defaultIndex = MatchClaudeDefaultIndex(parsed, defaultHint);
        }

        if (defaultIndex < 0)
        {
            defaultIndex = 0;
        }

        var result = new List<ModelDto>(parsed.Count);
        for (var i = 0; i < parsed.Count; i++)
        {
            var item = parsed[i].Model;
            var efforts = item.Efforts is { Count: > 0 }
                ? item.Efforts
                : i == defaultIndex && defaultHintEfforts.Count > 0
                    ? defaultHintEfforts
                    : item.Efforts;
            result.Add(item with
            {
                IsDefault = i == defaultIndex,
                Efforts = efforts,
            });
        }

        return result;
    }

    internal static List<ModelDto> NormalizeCachedClaudeModels(IReadOnlyList<ModelDto> stored)
    {
        if (stored.Count == 0)
        {
            return [.. ClaudeFallbackModels()];
        }

        var result = new List<ModelDto>(stored.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in stored)
        {
            var id = (model.Id ?? "").Trim();
            var rawDisplay = (model.DisplayName ?? "").Trim();
            if (id.Length == 0 || IsClaudeDefaultPseudoModel(id, rawDisplay) || !seen.Add(id))
            {
                continue;
            }

            var displayName = FormatClaudeDisplayName(id, rawDisplay, null, null);
            var efforts = model.Efforts is { Count: > 0 }
                ? model.Efforts
                : DefaultClaudeEfforts(id, null, displayName);
            var defaultEffort = model.DefaultEffort is { } d && efforts.Contains(d, StringComparer.Ordinal) ? d : null;
            result.Add(new ModelDto(id, displayName, model.IsDefault, efforts, defaultEffort, model.Description));
        }

        if (result.Count == 0)
        {
            return [.. ClaudeFallbackModels()];
        }

        if (!result.Any(m => m.IsDefault))
        {
            result[0] = result[0] with
            {
                IsDefault = true,
            };
        }

        return result;
    }

    private static bool IsClaudeDefaultPseudoModel(string id, string displayName) =>
        string.Equals(id, "default", StringComparison.OrdinalIgnoreCase)
        || displayName.StartsWith("Default", StringComparison.OrdinalIgnoreCase);

    private static string FormatClaudeDisplayName(string id, string rawDisplay, string? resolvedModel, string? description)
    {
        var canonicalId = ResolveClaudeCanonicalId(id, resolvedModel, rawDisplay, description);
        var versionedTitle = BuildClaudeVersionedTitle(canonicalId, rawDisplay, description);
        var contextSuffix = ExtractClaudeContextSuffix(id, rawDisplay, description);
        var label = string.IsNullOrEmpty(contextSuffix) ? versionedTitle : $"{versionedTitle} {contextSuffix}";
        var badgeId = string.Equals(id, canonicalId, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(canonicalId)
            ? id
            : canonicalId;
        if (label.Contains($"({badgeId})", StringComparison.OrdinalIgnoreCase))
        {
            return label;
        }

        if (!string.IsNullOrEmpty(badgeId) && !label.Contains(badgeId, StringComparison.OrdinalIgnoreCase))
        {
            return $"{label} ({badgeId})";
        }

        return label;
    }

    private static string ResolveClaudeCanonicalId(string id, string? resolvedModel, string rawDisplay, string? description)
    {
        if (!string.IsNullOrWhiteSpace(resolvedModel))
        {
            return resolvedModel.Trim();
        }

        if (id.StartsWith("claude-", StringComparison.OrdinalIgnoreCase))
        {
            return id;
        }

        foreach (var text in new[] { rawDisplay, description })
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            var explicitId = ClaudeModelIdRegex().Match(text);
            if (explicitId.Success)
            {
                return explicitId.Value.ToLowerInvariant();
            }

            var familyVersion = ClaudeFamilyVersionRegex().Match(text);
            if (familyVersion.Success)
            {
                var family = familyVersion.Groups[1].Value.ToLowerInvariant();
                var version = familyVersion.Groups[2].Value.Replace('.', '-');
                return $"claude-{family}-{version}";
            }
        }

        var baseAlias = StripBracketSuffix(id).ToLowerInvariant();
        return baseAlias switch
        {
            "opus" => "claude-opus-4-6",
            "sonnet" => "claude-sonnet-4-6",
            "haiku" => "claude-haiku-4-5",
            _ => id,
        };
    }

    private static string BuildClaudeVersionedTitle(string canonicalId, string rawDisplay, string? description)
    {
        var fromId = ClaudeIdVersionRegex().Match(canonicalId);
        if (fromId.Success)
        {
            var family = CapitalizeWord(fromId.Groups[1].Value);
            var version = fromId.Groups[2].Value.Replace('-', '.');
            return $"Claude {family} {version}";
        }

        foreach (var text in new[] { rawDisplay, description })
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            var match = ClaudeFamilyVersionRegex().Match(text);
            if (match.Success)
            {
                return $"Claude {CapitalizeWord(match.Groups[1].Value)} {match.Groups[2].Value}";
            }
        }

        return string.IsNullOrWhiteSpace(rawDisplay) ? canonicalId : rawDisplay;
    }

    private static string? ExtractClaudeContextSuffix(string id, string rawDisplay, string? description)
    {
        if (id.Contains("[1m]", StringComparison.OrdinalIgnoreCase)
            || rawDisplay.Contains("1M", StringComparison.OrdinalIgnoreCase)
            || (description is not null && description.Contains("1M context", StringComparison.OrdinalIgnoreCase)))
        {
            return "1M";
        }

        return null;
    }

    private static List<string> ResolveClaudeEfforts(string id, string? resolvedModel, string displayName, bool? supportsEffort, JsonArray? rawEfforts)
    {
        if (supportsEffort == false)
        {
            return [];
        }

        var parsed = EffortList(rawEfforts);
        if (parsed.Count > 0)
        {
            return parsed;
        }

        return DefaultClaudeEfforts(id, resolvedModel, displayName);
    }

    private static List<string> DefaultClaudeEfforts(string id, string? resolvedModel, string displayName)
    {
        var combined = $"{id} {resolvedModel} {displayName}";
        if (combined.Contains("haiku", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        if (combined.Contains("opus", StringComparison.OrdinalIgnoreCase))
        {
            return ["low", "medium", "high", "max"];
        }

        if (combined.Contains("sonnet", StringComparison.OrdinalIgnoreCase))
        {
            return ["low", "medium", "high"];
        }

        return [];
    }

    private static int MatchClaudeDefaultIndex(List<(ModelDto Model, string? ResolvedId, string? Description)> items, string hint)
    {
        var hintId = ClaudeModelIdRegex().Match(hint);
        if (hintId.Success)
        {
            var matched = items.FindIndex(item =>
                string.Equals(item.Model.Id, hintId.Value, StringComparison.OrdinalIgnoreCase)
                || string.Equals(item.ResolvedId, hintId.Value, StringComparison.OrdinalIgnoreCase)
                || item.Model.DisplayName.Contains(hintId.Value, StringComparison.OrdinalIgnoreCase));
            if (matched >= 0)
            {
                return matched;
            }
        }

        var hintFamily = ClaudeFamilyVersionRegex().Match(hint);
        if (hintFamily.Success)
        {
            var family = hintFamily.Groups[1].Value;
            var version = hintFamily.Groups[2].Value;
            var exact = items.FindIndex(item =>
                item.Model.DisplayName.Contains($"{family} {version}", StringComparison.OrdinalIgnoreCase)
                && !item.Model.Id.Contains('[', StringComparison.Ordinal));
            if (exact >= 0)
            {
                return exact;
            }

            var byFamily = items.FindIndex(item =>
                string.Equals(StripBracketSuffix(item.Model.Id), family, StringComparison.OrdinalIgnoreCase)
                && !item.Model.Id.Contains('[', StringComparison.Ordinal));
            if (byFamily >= 0)
            {
                return byFamily;
            }
        }

        foreach (var family in new[] { "opus", "sonnet", "haiku" })
        {
            if (hint.Contains(family, StringComparison.OrdinalIgnoreCase))
            {
                var idx = items.FindIndex(item =>
                    item.Model.Id.Contains(family, StringComparison.OrdinalIgnoreCase)
                    && !item.Model.Id.Contains('[', StringComparison.Ordinal));
                if (idx >= 0)
                {
                    return idx;
                }
            }
        }

        return -1;
    }

    private static string StripBracketSuffix(string value)
    {
        var idx = value.IndexOf('[');
        return idx > 0 ? value[..idx] : value;
    }

    private static string CapitalizeWord(string value) =>
        value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value[1..].ToLowerInvariant();

    /// <summary>PoC-Claude F5: the initialize control request lists models without calling a model.</summary>
    private async Task<IReadOnlyList<ModelDto>> ClaudeModelsAsync(string exe, string cwd, CancellationToken ct)
    {
        try
        {
            await using var p = await launcher.StartAsync(new ProcessSpec(exe,
                ["-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--setting-sources", ""], cwd, "probe"), ct)
                .ConfigureAwait(false);
            await p.Process.StandardInput.WriteLineAsync("""{"type":"control_request","request_id":"ks-init","request":{"subtype":"initialize"}}""")
                .ConfigureAwait(false);
            await p.Process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(ProbeTimeout);
            while (await p.Process.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false) is { } line)
            {
                if (!line.Contains("\"control_response\"", StringComparison.Ordinal) || !line.Contains("ks-init", StringComparison.Ordinal))
                {
                    continue;
                }

                var root = JsonNode.Parse(line);
                var payload = root?["response"]?["response"] as JsonObject ?? root?["response"] as JsonObject;
                var models = payload?["models"] as JsonArray
                             ?? payload?["supported_models"] as JsonArray
                             ?? payload?["supportedModels"] as JsonArray;
                p.Process.StandardInput.Close();
                return ParseClaudeModels(models);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException or InvalidOperationException
                                       or System.ComponentModel.Win32Exception)
        {
            log.LogInformation("Claude Code initialize probe failed: {Type}", ex.GetType().Name);
        }

        return ClaudeFallbackModels();
    }

    internal static List<ModelDto> ParseCodexModels(IEnumerable<JsonObject> rawModels)
    {
        var list = new List<ModelDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in rawModels)
        {
            var id = StringNode(m, "id", "model") ?? "";
            if (id.Length == 0 || string.Equals(id, "default", StringComparison.OrdinalIgnoreCase) || !seen.Add(id))
            {
                continue;
            }

            var rawDisplay = StringNode(m, "displayName", "display_name", "name") ?? id;
            var displayName = FormatCodexDisplayName(id, rawDisplay);
            var description = StringNode(m, "description");
            var isDefault = BoolNode(m, "isDefault", "is_default") == true;
            var effortNodes = ArrayNode(
                m,
                "supportedReasoningEfforts",
                "supported_reasoning_efforts",
                "reasoningEfforts",
                "reasoning_efforts",
                "supportedEffortLevels",
                "supported_effort_levels",
                "efforts");
            var efforts = ExtractCodexEfforts(effortNodes);
            var defaultEffort = EffortValue(m["defaultReasoningEffort"] ?? m["default_reasoning_effort"] ?? m["defaultEffort"] ?? m["default_effort"]);
            if (defaultEffort is not null && efforts.Count > 0 && !efforts.Contains(defaultEffort, StringComparer.Ordinal))
            {
                defaultEffort = null;
            }

            list.Add(new ModelDto(id, displayName, isDefault, efforts, defaultEffort, description));
        }

        if (list.Count > 0 && !list.Any(m => m.IsDefault))
        {
            list[0] = list[0] with
            {
                IsDefault = true,
            };
        }

        return list;
    }

    private static List<string> ExtractCodexEfforts(JsonArray? values)
    {
        var efforts = new List<string>();
        foreach (var item in values ?? [])
        {
            var value = item?.GetValueKind() == JsonValueKind.String
                ? EffortValue(item)
                : EffortValue(
                    item?["reasoningEffort"]
                    ?? item?["reasoning_effort"]
                    ?? item?["effort"]
                    ?? item?["value"]
                    ?? item?["level"]
                    ?? item?["id"]
                    ?? item?["name"]);
            if (value is not null && !efforts.Contains(value, StringComparer.Ordinal))
            {
                efforts.Add(value);
            }
        }

        return efforts;
    }

    private static string FormatCodexDisplayName(string id, string rawDisplay)
    {
        var trimmed = rawDisplay.Trim();
        if (trimmed.Length == 0 || string.Equals(trimmed, id, StringComparison.Ordinal))
        {
            return id;
        }

        if (trimmed.Contains($"({id})", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        return $"{trimmed} ({id})";
    }

    private static List<ModelDto> NormalizeCachedCodexModels(List<ModelDto> stored)
    {
        var list = new List<ModelDto>(stored.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in stored)
        {
            var id = (model.Id ?? "").Trim();
            if (id.Length == 0 || string.Equals(id, "default", StringComparison.OrdinalIgnoreCase) || !seen.Add(id))
            {
                continue;
            }

            var displayName = FormatCodexDisplayName(id, model.DisplayName ?? id);
            list.Add(model with
            {
                Id = id,
                DisplayName = displayName,
            });
        }

        if (list.Count > 0 && !list.Any(m => m.IsDefault))
        {
            list[0] = list[0] with
            {
                IsDefault = true,
            };
        }

        return list;
    }

    private static async Task<IReadOnlyList<ModelDto>> ReadCodexModelsAsync(CodexRpc rpc, CancellationToken ct)
    {
        var collected = new List<JsonObject>();
        string? cursor = null;
        for (var page = 0; page < 10; page++)
        {
            var parameters = new JsonObject();
            if (!string.IsNullOrEmpty(cursor))
            {
                parameters["cursor"] = cursor;
            }

            var response = await rpc.RequestAsync("model/list", parameters, ProbeTimeout, ct).ConfigureAwait(false);
            var data = response?["data"] as JsonArray ?? response?["models"] as JsonArray;
            if (data is not null)
            {
                collected.AddRange(data.OfType<JsonObject>());
            }

            var nextCursor = response is JsonObject obj ? StringNode(obj, "nextCursor", "next_cursor") : null;
            if (string.IsNullOrWhiteSpace(nextCursor) || string.Equals(nextCursor, cursor, StringComparison.Ordinal))
            {
                break;
            }

            cursor = nextCursor;
        }

        return ParseCodexModels(collected);
    }

    private async Task<Detection> DetectCodexAsync(string exe, CancellationToken ct)
    {
        var home = EnsureCodexHome();
        var cwd = Path.GetTempPath();
        var version = await RunAsync(exe, ["--version"], cwd, new Dictionary<string, string> { ["CODEX_HOME"] = home }, ct).ConfigureAwait(false);
        var ver = ParseVersion(version.Stdout);
        try
        {
            await using var rpc = await CodexRpc.StartAsync(launcher, exe, home, cwd, null, null, ct).ConfigureAwait(false);
            await rpc.InitializeAsync(ct).ConfigureAwait(false);
            var account = await rpc.RequestAsync("account/read", new JsonObject(), ProbeTimeout, ct).ConfigureAwait(false);
            var list = await ReadCodexModelsAsync(rpc, ct).ConfigureAwait(false);
            string? sandbox = null;
            try
            {
                var readiness = await rpc.RequestAsync("windowsSandbox/readiness", new JsonObject(), ProbeTimeout, ct).ConfigureAwait(false);
                sandbox = readiness?["status"]?.GetValue<string>();
            }
            catch (CodexRpcException)
            {
                sandbox = "unknown";
            }

            var acc = account?["account"] as JsonObject;
            return new Detection(exe, ver, acc is null ? AuthState.LoggedOut : AuthState.LoggedIn, acc?["type"]?.GetValue<string>(),
                acc?["planType"]?.GetValue<string>(), acc?["email"]?.GetValue<string>(),
                acc is null ? "Not signed in for KanbanShift's isolated Codex home." : null, list, sandbox);
        }
        catch (Exception ex) when (ex is CodexRpcException or TimeoutException or IOException or InvalidOperationException
                                       or System.ComponentModel.Win32Exception)
        {
            log.LogWarning("Codex app-server probe failed: {Message}", redactor.Redact(ex.Message));
            return new Detection(exe, ver, AuthState.Unknown, null, null, null, "codex app-server did not answer: " + redactor.Redact(ex.Message), [],
                null);
        }
    }

    /// <summary>PoC-Codex F6/F7: notify off and the unelevated Windows sandbox (otherwise sandboxing silently fails open).</summary>
    public string EnsureCodexHome()
    {
        var home = string.IsNullOrWhiteSpace(options.CodexHomeOverride)
            ? ProviderCatalog.CodexHome(paths)
            : options.CodexHomeOverride;
        Directory.CreateDirectory(home);
        var config = Path.Combine(home, "config.toml");
        const string Content = """
            # Generated by KanbanShift — rewritten on every start. Do not edit.
            # KanbanShift runs Codex in this isolated home so your own hooks, skills and MCP servers never reach its sessions.
            notify = []

            [windows]
            sandbox = "unelevated"

            """;
        if (!File.Exists(config) || File.ReadAllText(config) != Content)
        {
            File.WriteAllText(config, Content);
        }

        CodexRules.EnsureRulesFile(home);
        return home;
    }

    private Task<CommandOutput> RunAsync(string exe, string[] args, string cwd, IReadOnlyDictionary<string, string>? env, CancellationToken ct) =>
        launcher.RunToEndAsync(new ProcessSpec(exe, args, cwd, "probe", env), ProbeTimeout, ct);

    private async Task SaveDetectionAsync(ProviderKind kind, Detection d, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var (cliFileSize, cliMtimeMs) = StatExecutable(d.Path);
        await db.WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO providers(kind, executable_path, version, detected_at, auth_state, auth_method, auth_plan, auth_account, auth_detail,
                                      auth_checked_at, models_json, sandbox_status, cli_file_size, cli_mtime_ms, probe_schema_version)
                VALUES (@kind, @path, @version, @at, @state, @method, @plan, @account, @detail, @at, @models, @sandbox, @cliFileSize, @cliMtimeMs, @probeSchemaVersion)
                ON CONFLICT(kind) DO UPDATE SET executable_path = excluded.executable_path, version = excluded.version,
                    detected_at = excluded.detected_at, auth_state = excluded.auth_state, auth_method = excluded.auth_method,
                    auth_plan = excluded.auth_plan, auth_account = excluded.auth_account, auth_detail = excluded.auth_detail,
                    auth_checked_at = excluded.auth_checked_at, models_json = excluded.models_json, sandbox_status = excluded.sandbox_status,
                    cli_file_size = excluded.cli_file_size, cli_mtime_ms = excluded.cli_mtime_ms, probe_schema_version = excluded.probe_schema_version
                """, new
                {
                    kind = ProviderCatalog.Db(kind),
                    path = d.Path,
                    version = d.Version,
                    at = now.ToUnixTimeMilliseconds(),
                    state = StateDb(d.Auth),
                    method = d.Method,
                    plan = d.Plan,
                    account = d.Account,
                    detail = d.Detail,
                    models = JsonSerializer.Serialize(d.Models, Json),
                    sandbox = d.Sandbox,
                    cliFileSize,
                    cliMtimeMs,
                    probeSchemaVersion = CurrentProbeSchemaVersion,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            await EventStore.AppendAsync(c, tx, EventEnvelope.Create(ProviderEvents.Changed, new
            {
                kind = ProviderCatalog.Db(kind),
            }, at: now), ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        outbox.Notify();
    }

    public async Task MarkAuthExpiredAsync(ProviderKind kind, string detail, CancellationToken ct = default)
    {
        if (kind == ProviderKind.GeminiCli)
        {
            // Headless subscriptions have no stored profile. The session records the failure.
            return;
        }

        await db.WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(new CommandDefinition(
                "UPDATE providers SET auth_state = 'expired', auth_detail = @detail, auth_checked_at = @at WHERE kind = @kind", new
                {
                    kind = ProviderCatalog.Db(kind),
                    detail = redactor.Redact(detail),
                    at = time.GetUtcNow().ToUnixTimeMilliseconds(),
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            await EventStore.AppendAsync(c, tx, EventEnvelope.Create(ProviderEvents.Changed, new
            {
                kind = ProviderCatalog.Db(kind),
            }, at: time.GetUtcNow()), ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        outbox.Notify();
    }

    public async Task ReportQuotaAsync(ProviderKind kind, ProviderQuotaDto quota, CancellationToken ct = default)
    {
        if (kind == ProviderKind.GeminiCli)
        {
            return;
        }

        var previous = (await ReadRowAsync(kind, ct).ConfigureAwait(false))?.Quota_Json is { } json
            ? JsonSerializer.Deserialize<ProviderQuotaDto>(json, Json)
            : null;

        // Only tell the UI when something visible changed (limit state or a whole percent), not on every report.
        var visible = previous is null
            || previous.Limited != quota.Limited
            || previous.UsingOverage != quota.UsingOverage
            || !previous.Windows.Select(w => (w.Name, Math.Round(w.UsedPercent))).SequenceEqual(quota.Windows.Select(w => (w.Name, Math.Round(w.UsedPercent))));
        await db.WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(new CommandDefinition("UPDATE providers SET quota_json = @quota WHERE kind = @kind", new
            {
                kind = ProviderCatalog.Db(kind),
                quota = JsonSerializer.Serialize(quota, Json),
            }, tx, cancellationToken: ct)).ConfigureAwait(false);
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

    // ---------------------------------------------------------------- settings & login

    public async Task<ProviderStatusDto> SetPathAsync(ProviderKind kind, string? path, CancellationToken ct = default)
    {
        string? normalized = null;
        if (!string.IsNullOrWhiteSpace(path))
        {
            try
            {
                normalized = Path.GetFullPath(path.Trim().Trim('"'));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new ProviderException("invalid_path", "That is not a valid Windows path.");
            }

            if (!File.Exists(normalized) || !normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                throw new ProviderException("invalid_path", "Choose the provider's .exe file.");
            }
        }

        lock (_probeSync)
        {
            if (_inFlight.TryGetValue(kind, out var active) && active.ExplicitWaiters == 0)
            {
                active.Superseded = true;
                _inFlight.Remove(kind);
                try
                {
                    active.Cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        await _gates[kind].WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await db.WriteAsync(async (c, tx) => await c.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO providers(kind, path_override) VALUES (@kind, @path)
                ON CONFLICT(kind) DO UPDATE SET path_override = excluded.path_override
                """, new
                {
                    kind = ProviderCatalog.Db(kind),
                    path = normalized,
                }, tx, cancellationToken: ct)).ConfigureAwait(false), ct).ConfigureAwait(false);
            await DetectAndSaveCoreAsync(kind, normalized, ct).ConfigureAwait(false);
        }
        finally
        {
            _gates[kind].Release();
        }

        return await GetAsync(kind, ct).ConfigureAwait(false);
    }

    /// <summary>D5: opens a console running the provider's official login command; KanbanShift never sees the credentials.</summary>
    public async Task OpenLoginAsync(ProviderKind kind, CancellationToken ct = default)
    {
        var status = await GetAsync(kind, ct).ConfigureAwait(false);
        if (!status.Installed || status.ExecutablePath is null)
        {
            throw new ProviderException("not_installed", $"{status.DisplayName} is not installed. {status.InstallHint}");
        }

        Task exitTask;
        if (kind == ProviderKind.ClaudeCode)
        {
            exitTask = terminal.Open("Claude Code login", status.ExecutablePath, ["auth", "login"], ct: _shutdown.Token);
        }
        else
        {
            exitTask = terminal.Open(
                "Codex login (KanbanShift)",
                status.ExecutablePath,
                ["login"],
                new Dictionary<string, string>
                {
                    ["CODEX_HOME"] = EnsureCodexHome(),
                },
                _shutdown.Token);
        }

        TrackLoginWatcher(kind, exitTask);
    }

    private void TrackLoginWatcher(ProviderKind kind, Task exitTask)
    {
        var watcher = Task.Run(() => RefreshAfterLoginExitAsync(kind, exitTask), CancellationToken.None);
        lock (_probeSync)
        {
            _loginWatchers.Add(watcher);
        }

        _ = watcher.ContinueWith(t =>
        {
            lock (_probeSync)
            {
                _loginWatchers.Remove(t);
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task RefreshAfterLoginExitAsync(ProviderKind kind, Task exitTask)
    {
        try
        {
            await exitTask.ConfigureAwait(false);
            if (_shutdown.IsCancellationRequested)
            {
                return;
            }

            // Wait for any probe already running before login exited so the follow-up probe sees the new auth state.
            Task? staleProbe = null;
            lock (_probeSync)
            {
                if (_inFlight.TryGetValue(kind, out var existing) && existing.ProbingStarted && !existing.Task.IsCompleted)
                {
                    staleProbe = existing.Task;
                }
            }

            if (staleProbe is not null)
            {
                try
                {
                    await staleProbe.WaitAsync(_shutdown.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                }
            }

            await StartOrJoinProbeAsync(kind, force: true, isBackgroundStartup: true, _shutdown.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            // Expected during host shutdown while a login console is still open.
        }
        catch (ObjectDisposedException) when (_shutdown.IsCancellationRequested)
        {
            // Expected during rapid test host teardown.
        }
        catch (Exception ex)
        {
            log.LogWarning("Provider refresh after login exit did not complete for {Kind}: {Type}", ProviderCatalog.Db(kind), ex.GetType().Name);
        }
    }

    // ---------------------------------------------------------------- profiles

    public async Task<ProfileDto> AddProfileAsync(ProviderKind kind, string? name, ProfileAuthMode mode, string? apiKey, string? defaultModel,
        CancellationToken ct = default)
    {
        name = (name ?? "").Trim();
        if (name.Length is 0 or > 60)
        {
            throw new ProviderException("invalid_name", "Give the profile a name (up to 60 characters).");
        }

        if (mode == ProfileAuthMode.ApiKey)
        {
            if (kind == ProviderKind.Codex)
            {
                // PoC-Codex #2: an API key in the environment does not switch the Codex account.
                throw new ProviderException("unsupported", "Codex uses its own login. Sign in with an API key via `codex login --with-api-key` in KanbanShift's Codex home.");
            }

            apiKey = apiKey?.Trim();
            if (string.IsNullOrEmpty(apiKey) || apiKey.Length > 400 || apiKey.Any(char.IsWhiteSpace))
            {
                throw new ProviderException("invalid_key", "Paste the API key for this profile.");
            }
        }

        await EnsureProfilesAsync(ct).ConfigureAwait(false);
        var id = Ulid.NewUlid(time.GetUtcNow());
        string? reference = null;
        if (mode == ProfileAuthMode.ApiKey)
        {
            redactor.RegisterScope("provider-key:" + id, apiKey);
            credentials.Write(ApiKeyKind, id, apiKey!);
            reference = credentials.Target(ApiKeyKind, id);
        }

        try
        {
            await db.WriteAsync(async (c, tx) => await c.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO provider_profiles(id, provider_kind, name, auth_mode, credential_ref, default_model, is_default, created_at)
                VALUES (@id, @kind, @name, @mode, @reference, @model, 0, @at)
                """, new
                {
                    id,
                    kind = ProviderCatalog.Db(kind),
                    name,
                    mode = mode == ProfileAuthMode.ApiKey ? "apiKey" : "subscription",
                    reference,
                    model = string.IsNullOrWhiteSpace(defaultModel) ? null : defaultModel.Trim(),
                    at = time.GetUtcNow().ToUnixTimeMilliseconds(),
                }, tx, cancellationToken: ct)).ConfigureAwait(false), ct).ConfigureAwait(false);
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            credentials.Delete(ApiKeyKind, id);
            redactor.UnregisterScope("provider-key:" + id);
            throw new ProviderException("duplicate", "A profile with this name already exists.");
        }

        return (await GetAsync(kind, ct).ConfigureAwait(false)).Profiles.Single(p => p.Id == id);
    }

    public async Task<ProfileDto?> UpdateProfileAsync(string id, string? defaultModel, bool? makeDefault, CancellationToken ct = default)
    {
        var row = await ReadProfileAsync(id, ct).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        await db.WriteAsync(async (c, tx) =>
        {
            if (defaultModel is not null)
            {
                await c.ExecuteAsync(new CommandDefinition("UPDATE provider_profiles SET default_model = @model WHERE id = @id", new
                {
                    id,
                    model = defaultModel.Trim().Length == 0 ? null : defaultModel.Trim(),
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            }

            if (makeDefault == true)
            {
                await c.ExecuteAsync(new CommandDefinition("UPDATE provider_profiles SET is_default = 0 WHERE provider_kind = @kind", new
                {
                    kind = row.Provider_Kind,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
                await c.ExecuteAsync(new CommandDefinition("UPDATE provider_profiles SET is_default = 1 WHERE id = @id", new
                {
                    id,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
        return (await GetAsync(ProviderCatalog.FromDb(row.Provider_Kind), ct).ConfigureAwait(false)).Profiles.Single(p => p.Id == id);
    }

    public async Task<bool> DeleteProfileAsync(string id, CancellationToken ct = default)
    {
        var row = await ReadProfileAsync(id, ct).ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }

        if (row.Is_Default == 1)
        {
            throw new ProviderException("default_profile", "Make another profile the default before removing this one.");
        }

        await db.WriteAsync(async (c, tx) => await c.ExecuteAsync(new CommandDefinition("DELETE FROM provider_profiles WHERE id = @id", new
        {
            id,
        }, tx, cancellationToken: ct)).ConfigureAwait(false), ct).ConfigureAwait(false);
        credentials.Delete(ApiKeyKind, id);
        redactor.UnregisterScope("provider-key:" + id);
        return true;
    }

    public async Task<ResolvedProfile> ResolveAsync(ProviderKind kind, string? profileId, CancellationToken ct = default)
    {
        if (kind == ProviderKind.GeminiCli)
        {
            return additional.Resolve(kind, profileId);
        }

        await EnsureProfilesAsync(ct).ConfigureAwait(false);
        var status = await GetAsync(kind, ct).ConfigureAwait(false);
        if (status.ExecutablePath is null)
        {
            status = await RefreshAsync(kind, ct).ConfigureAwait(false);
        }

        if (!status.Installed || status.ExecutablePath is null)
        {
            throw new ProviderException("not_installed", $"{status.DisplayName} is not installed. {status.InstallHint}");
        }

        var profile = profileId is null ? status.Profiles.Single(p => p.IsDefault) : status.Profiles.FirstOrDefault(p => p.Id == profileId)
            ?? throw new ProviderException("unknown_profile", "That provider profile no longer exists.");
        string? key = null;
        if (profile.AuthMode == ProfileAuthMode.ApiKey)
        {
            key = credentials.Read(ApiKeyKind, profile.Id) ?? throw new ProviderException("missing_key", "The API key of this profile is missing. Add it again.");
            redactor.RegisterScope("provider-key:" + profile.Id, key);
        }

        var model = profile.DefaultModel ?? status.Models.FirstOrDefault(m => m.IsDefault)?.Id ?? (status.Models.Count > 0 ? status.Models[0].Id : null);
        return new ResolvedProfile(kind, status.ExecutablePath, profile.Id, profile.AuthMode, key, model,
            kind == ProviderKind.Codex ? EnsureCodexHome() : null);
    }

    public void Dispose()
    {
        try
        {
            _shutdown.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _shutdown.Dispose();
        foreach (var gate in _gates.Values)
        {
            gate.Dispose();
        }
    }

    // ---------------------------------------------------------------- internals

    /// <summary>Every provider always has a default "Subscription" profile (the CLI's own login).</summary>
    private Task EnsureProfilesAsync(CancellationToken ct) =>
        db.WriteAsync(async (c, tx) =>
        {
            foreach (var kind in ProviderCatalog.All)
            {
                var exists = await c.ExecuteScalarAsync<long>(new CommandDefinition(
                    "SELECT COUNT(*) FROM provider_profiles WHERE provider_kind = @kind", new
                    {
                        kind = ProviderCatalog.Db(kind),
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                if (exists == 0)
                {
                    await c.ExecuteAsync(new CommandDefinition(
                        """
                        INSERT INTO provider_profiles(id, provider_kind, name, auth_mode, is_default, created_at)
                        VALUES (@id, @kind, 'Subscription', 'subscription', 1, @at)
                        """, new
                        {
                            id = Ulid.NewUlid(time.GetUtcNow()),
                            kind = ProviderCatalog.Db(kind),
                            at = time.GetUtcNow().ToUnixTimeMilliseconds(),
                        }, tx, cancellationToken: ct)).ConfigureAwait(false);
                }
            }
        }, ct);

    private async Task<Dictionary<string, ProviderRow>> ReadAllRowsAsync(CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return (await c.QueryAsync<ProviderRow>(new CommandDefinition("SELECT " + ProviderColumns + " FROM providers", cancellationToken: ct)).ConfigureAwait(false))
            .ToDictionary(r => r.Kind, StringComparer.Ordinal);
    }

    private async Task<List<ProfileRow>> ReadAllProfilesAsync(CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return [.. await c.QueryAsync<ProfileRow>(new CommandDefinition("SELECT " + ProfileColumns + " FROM provider_profiles ORDER BY created_at", cancellationToken: ct))
            .ConfigureAwait(false)];
    }

    private async Task<ProviderRow?> ReadRowAsync(ProviderKind kind, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.QuerySingleOrDefaultAsync<ProviderRow>(new CommandDefinition("SELECT " + ProviderColumns + " FROM providers WHERE kind = @kind", new
        {
            kind = ProviderCatalog.Db(kind),
        }, cancellationToken: ct)).ConfigureAwait(false);
    }

    private async Task<ProfileRow?> ReadProfileAsync(string id, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.QuerySingleOrDefaultAsync<ProfileRow>(new CommandDefinition("SELECT " + ProfileColumns + " FROM provider_profiles WHERE id = @id", new
        {
            id,
        }, cancellationToken: ct)).ConfigureAwait(false);
    }

    private ProviderStatusDto ToDto(ProviderKind kind, ProviderRow? row, List<ProfileRow> profiles)
    {
        var verified = ProviderCatalog.VerifiedVersion(kind);
        var storedModels = row is null ? [] : JsonSerializer.Deserialize<List<ModelDto>>(row.Models_Json, Json) ?? [];
        IReadOnlyList<ModelDto> models = row?.Executable_Path is null
            ? storedModels
            : kind == ProviderKind.ClaudeCode
                ? NormalizeCachedClaudeModels(storedModels)
                : NormalizeCachedCodexModels(storedModels);
        return new ProviderStatusDto(
            kind,
            ProviderCatalog.DisplayName(kind),
            row?.Executable_Path is not null,
            row?.Executable_Path,
            row?.Path_Override is not null,
            row?.Version,
            verified,
            row?.Version == verified,
            new ProviderAuthDto(StateOf(row?.Auth_State), row?.Auth_Method, row?.Auth_Plan, row?.Auth_Account, row?.Auth_Detail, row?.Auth_Checked_At),
            models,
            [.. profiles.Where(p => p.Provider_Kind == ProviderCatalog.Db(kind)).Select(p => new ProfileDto(
                p.Id,
                kind,
                p.Name,
                p.Auth_Mode == "apiKey" ? ProfileAuthMode.ApiKey : ProfileAuthMode.Subscription,
                p.Credential_Ref is not null,
                p.Default_Model,
                p.Is_Default == 1))],
            ProviderCatalog.LoginCommand(kind, paths),
            ProviderCatalog.InstallHint(kind),
            row?.Sandbox_Status,
            row?.Detected_At,
            row?.Quota_Json is null ? null : JsonSerializer.Deserialize<ProviderQuotaDto>(row.Quota_Json, Json),
            AgentCapabilities.WriteApprovalModes);
    }

    private static AuthState StateOf(string? value) => value switch
    {
        "loggedIn" => AuthState.LoggedIn,
        "loggedOut" => AuthState.LoggedOut,
        "expired" => AuthState.Expired,
        _ => AuthState.Unknown,
    };

    private static string StateDb(AuthState state) => state switch
    {
        AuthState.LoggedIn => "loggedIn",
        AuthState.LoggedOut => "loggedOut",
        AuthState.Expired => "expired",
        _ => "unknown",
    };

    private static string? ParseVersion(string output) => VersionRegex().Match(output) is { Success: true } m ? m.Value : null;

    [GeneratedRegex(@"\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?")]
    private static partial Regex VersionRegex();

    [GeneratedRegex(@"claude-(?:opus|sonnet|haiku)-[0-9]+(?:-[0-9]+)*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClaudeModelIdRegex();

    [GeneratedRegex(@"\b(opus|sonnet|haiku)\s+(\d+(?:\.\d+)?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClaudeFamilyVersionRegex();

    [GeneratedRegex(@"^claude-(opus|sonnet|haiku)-(\d+(?:-\d+)?)(?:-\d{8})?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClaudeIdVersionRegex();
}
