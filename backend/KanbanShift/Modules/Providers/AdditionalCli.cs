using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Providers.Agents;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Providers.Gemini;
using KanbanShift.Modules.Sessions.Contracts;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Providers;

internal sealed record CliCapabilitiesDto(
    bool Streaming,
    bool Resume,
    string LiveSteering,
    bool Interrupt,
    bool ReadOnly,
    bool ApprovalRequests,
    bool StrictMcp,
    bool NativeStructuredOutput);

internal sealed record CliReadiness(
    ProviderKind Kind,
    string Name,
    bool Installed,
    string? Version,
    string VerifiedVersion,
    bool VersionVerified,
    bool JsonEvents,
    bool PlanMode,
    bool ReadyForAsk,
    string[] AllowedModes,
    string? BlockedReason,
    string? WriteBlockedReason,
    CliCapabilitiesDto Capabilities,
    string? ExecutablePath = null,
    bool PathOverridden = false,
    ApprovalMode[]? SupportedApprovalModes = null,
    bool SupportsAdminPolicy = false,
    IReadOnlyList<ModelDto>? Models = null,
    string? ModelsUnavailableReason = null);

/// <summary>
/// Registry and launcher for Gemini, through Antigravity CLI or Gemini CLI (M11 / D15).
/// Probes the installed CLI version and flags: when <c>--acp</c> and <c>--policy</c> are present, enables full Ask,
/// Write (three approval levels), and workflow support; older CLIs without <c>--acp</c> remain restricted to read-only Ask.
/// </summary>
internal sealed partial class AdditionalCli(
    ProcessLauncher launcher,
    SecretRedactor redactor,
    EventStore events,
    TimeProvider time,
    ILoggerFactory logs,
    ProviderOptions? options = null,
    IAppSettings? appSettings = null) : IDisposable
{
    public const string UncheckedReason = "Choose Check again in Settings → Providers.";
    internal const string GeminiPathSettingKey = "providers.geminiCli.path_override";
    private const string CacheSettingKey = "providers.geminiCli.probe_v2";
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(45);
    private sealed record ProbeCache(long Size, long MtimeMs, long CheckedAt, CliReadiness Result);

    private readonly ConcurrentDictionary<ProviderKind, CliReadiness> _state = new();
    private readonly ConcurrentDictionary<ProviderKind, string> _overrides = new();
    private readonly SemaphoreSlim _probeLock = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _startupProbeSync = new();
    private CancellationTokenSource? _startupProbeCts;
    private int _explicitWaiters;
    private volatile bool _pathLoaded;
    private volatile ProbeCache? _cached;
    private int _refreshing;

    [GeneratedRegex(@"(?m)^\s*v?(\d+\.\d+\.\d+(?:-[\w.-]+)?)\s*$")]
    private static partial Regex VersionPattern();

    internal static CliReadiness Evaluate(
        string command,
        string? version,
        string help,
        bool found,
        string? executablePath = null,
        bool pathOverridden = false,
        IReadOnlyList<ModelDto>? models = null,
        string? modelsUnavailableReason = null)
    {
        if (!string.Equals(command, "gemini", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentOutOfRangeException(nameof(command), command, "Unsupported additional CLI.");
        }

        if (Antigravity.Is(executablePath))
        {
            return EvaluateAntigravity(version, help, executablePath, pathOverridden, models, modelsUnavailableReason);
        }

        var verified = GeminiCliAgent.VerifiedVersion;
        var parsed = VersionPattern().Match(version ?? string.Empty) is { Success: true } match ? match.Groups[1].Value : null;
        bool Has(string flag) => help.Contains(flag, StringComparison.Ordinal);

        var streamEvents = Has("--prompt") && Has("--output-format") && Has("stream-json");
        var plan = Has("--approval-mode") && Has("plan");
        var acp = Has("--acp") && plan && Has("auto_edit") && Has("yolo") && Has("--policy");
        var adminPolicy = Has("--admin-policy");
        var resume = acp || Has("--resume");
        var strictMcp = Has("--allowed-mcp-server-names");

        var events = acp || streamEvents;
        var ready = found && parsed is not null && events && plan && strictMcp;
        var readyForWrite = ready && acp;
        string? blockedReason = null;
        if (!ready)
        {
            blockedReason = !found
                ? "CLI missing from PATH."
                : parsed is null
                    ? "Version check failed."
                    : !events
                        ? "JSON streaming or ACP flags unavailable."
                        : !plan
                            ? "Cannot enforce read-only tool permissions."
                            : "Cannot enforce exclusive MCP proxy configuration.";
        }

        var writeBlockedReason = readyForWrite ? null : ready ? AgentCapabilities.NoHostApproval : blockedReason;
        var capabilities = new CliCapabilitiesDto(
            Streaming: ready,
            Resume: ready && resume,
            LiveSteering: "none",
            Interrupt: ready,
            ReadOnly: ready,
            ApprovalRequests: readyForWrite,
            StrictMcp: ready && strictMcp,
            NativeStructuredOutput: false);

        return new CliReadiness(
            ProviderKind.GeminiCli,
            "Gemini CLI",
            found,
            parsed,
            verified,
            parsed == verified,
            events,
            plan,
            ready,
            readyForWrite ? ["ask", "write"] : ready ? ["ask"] : [],
            blockedReason,
            writeBlockedReason,
            capabilities,
            executablePath,
            pathOverridden,
            readyForWrite ? [ApprovalMode.Ask, ApprovalMode.AutoEdits, ApprovalMode.FullAccess] : [ApprovalMode.ReadOnly],
            adminPolicy,
            models ?? [],
            modelsUnavailableReason);
    }

    /// <summary>The probe asked for the help of <c>agy acp</c>. The flags are what keeps its data folder and rules apart from the user's.</summary>
    private static CliReadiness EvaluateAntigravity(string? version, string help, string? executablePath, bool pathOverridden,
        IReadOnlyList<ModelDto>? models, string? modelsUnavailableReason)
    {
        var parsed = VersionPattern().Match(version ?? string.Empty) is { Success: true } match ? match.Groups[1].Value : null;
        var ready = parsed is not null && help.Contains("--gemini-dir", StringComparison.Ordinal)
            && help.Contains("--include-default-customizations", StringComparison.Ordinal);
        var blocked = ready
            ? null
            : parsed is null ? "Version check failed." : "This version has no ACP server with its own data folder. Run `agy update`.";
        return new CliReadiness(
            ProviderKind.GeminiCli,
            Antigravity.Name,
            true,
            parsed,
            Antigravity.VerifiedVersion,
            parsed == Antigravity.VerifiedVersion,
            ready,
            ready,
            ready,
            ready ? ["ask", "write"] : [],
            blocked,
            blocked,
            new CliCapabilitiesDto(ready, ready, "none", ready, ready, ready, ready, false),
            executablePath,
            pathOverridden,
            ready ? [ApprovalMode.Ask, ApprovalMode.AutoEdits, ApprovalMode.FullAccess] : [ApprovalMode.ReadOnly],
            false,
            models ?? [],
            modelsUnavailableReason);
    }

    internal static (IReadOnlyList<ModelDto> Models, string? UnavailableReason) ParseGeminiModels(CommandOutput output)
    {
        if (output.TimedOut)
        {
            return ([], "Gemini CLI model discovery timed out.");
        }

        if (output.ExitCode != 0)
        {
            return ([], "Installed Gemini CLI did not support `gemini models list -o json`.");
        }

        return ParseGeminiModelsJson(output.Stdout);
    }

    /// <summary>
    /// Parses <c>gemini models list -o json</c> output into <see cref="ModelDto"/> entries.
    /// Never falls back to a hardcoded model list: returns an empty list with a reason on invalid or empty output.
    /// Gemini CLI manages thinking via <c>modelConfigs.customOverrides</c> (<c>thinkingBudget</c> for 2.5 / <c>thinkingLevel</c> for 3.x),
    /// not an <c>--effort</c> flag, so returned models always report an empty efforts list.
    /// </summary>
    internal static (IReadOnlyList<ModelDto> Models, string? UnavailableReason) ParseGeminiModelsJson(string? stdout)
    {
        var raw = (stdout ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            return ([], "Gemini CLI returned no model list.");
        }

        JsonNode? root = null;
        try
        {
            root = JsonNode.Parse(raw);
        }
        catch (JsonException)
        {
            // Some CLI builds print a preamble line before the JSON payload; try from the first JSON container token.
            var start = raw.IndexOfAny(['[', '{']);
            if (start > 0)
            {
                try
                {
                    root = JsonNode.Parse(raw[start..]);
                }
                catch (JsonException)
                {
                    root = null;
                }
            }
        }

        JsonArray? array = root as JsonArray;
        if (array is null && root is JsonObject obj)
        {
            array = obj["models"] as JsonArray ?? obj["data"] as JsonArray ?? obj["items"] as JsonArray;
        }

        if (array is null)
        {
            return ([], "Could not parse `gemini models list -o json` output.");
        }

        var models = new List<ModelDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in array)
        {
            if (node is not JsonObject item)
            {
                continue;
            }

            var rawId = ReadString(item, "id", "model", "name");
            if (string.IsNullOrWhiteSpace(rawId))
            {
                continue;
            }

            var id = rawId.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
                ? rawId["models/".Length..].Trim()
                : rawId.Trim();
            if (id.Length == 0 || string.Equals(id, "default", StringComparison.OrdinalIgnoreCase) || !seen.Add(id))
            {
                continue;
            }

            var displayName = ReadString(item, "displayName", "display_name", "title") ?? id;
            var description = ReadString(item, "description");
            var isDefault = ReadBool(item, "isDefault", "is_default", "default") == true;
            models.Add(new ModelDto(id, displayName, isDefault, [], null, description));
        }

        if (models.Count == 0)
        {
            return ([], "Gemini CLI returned no models.");
        }

        if (!models.Any(m => m.IsDefault))
        {
            models[0] = models[0] with
            {
                IsDefault = true,
            };
        }

        return (models, null);
    }

    private static string? ReadString(JsonObject obj, params string[] keys)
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

    private static bool? ReadBool(JsonObject obj, params string[] keys)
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

    public static bool TryParseKind(string value, out ProviderKind kind)
    {
        if (string.Equals(value, "gemini", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "geminiCli", StringComparison.OrdinalIgnoreCase))
        {
            kind = ProviderKind.GeminiCli;
            return true;
        }

        kind = default;
        return false;
    }

    internal string? GetPathOverride(ProviderKind kind) => _overrides.TryGetValue(kind, out var path) ? path : null;

    internal async Task<string?> GetPathOverrideAsync(ProviderKind kind, CancellationToken ct = default)
    {
        await EnsurePersistedPathLoadedAsync(ct).ConfigureAwait(false);
        return GetPathOverride(kind);
    }

    private async Task EnsurePersistedPathLoadedAsync(CancellationToken ct)
    {
        if (_pathLoaded || appSettings is null)
        {
            return;
        }

        try
        {
            var stored = await appSettings.GetValueAsync(GeminiPathSettingKey, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(stored))
            {
                _overrides.TryAdd(ProviderKind.GeminiCli, stored.Trim());
            }

            _pathLoaded = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Table may not be migrated yet in early startup or minimal unit tests.
        }
    }

    internal void CancelPendingProbes()
    {
        try
        {
            _shutdown.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    internal async Task DetectOnStartupAsync(CancellationToken ct)
    {
        if (_state.ContainsKey(ProviderKind.GeminiCli))
        {
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        lock (_startupProbeSync)
        {
            _startupProbeCts = linked;
        }

        try
        {
            await CheckInternalAsync(publish: false, isStartup: true, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !_shutdown.IsCancellationRequested)
        {
            // Superseded by an explicit path override.
        }
        finally
        {
            lock (_startupProbeSync)
            {
                if (ReferenceEquals(_startupProbeCts, linked))
                {
                    _startupProbeCts = null;
                }
            }
        }
    }

    private volatile bool _signInRequired;

    internal async Task SetSignInRequiredAsync(bool required)
    {
        if (_signInRequired == required)
        {
            return;
        }

        _signInRequired = required;
        await PublishChangedAsync(ProviderKind.GeminiCli, _shutdown.Token).ConfigureAwait(false);
    }

    private CliReadiness DisplayState(CliReadiness result) =>
        _signInRequired && result.ReadyForAsk
            ? result with { ReadyForAsk = false, BlockedReason = $"Sign in to {result.Name} again." }
            : result;

    public async Task<CliReadiness[]> ListAsync(CancellationToken ct = default)
    {
        if (_state.TryGetValue(ProviderKind.GeminiCli, out var gemini))
        {
            RefreshIfStale(gemini);
            return [DisplayState(gemini)];
        }

        return await CheckInternalAsync(publish: false, isStartup: false, ct).ConfigureAwait(false);
    }

    public Task<CliReadiness[]> CheckAsync(CancellationToken ct = default) => CheckInternalAsync(publish: true, isStartup: false, ct);

    private async Task<CliReadiness[]> CheckInternalAsync(bool publish, bool isStartup, CancellationToken ct)
    {
        if (!isStartup)
        {
            Interlocked.Increment(ref _explicitWaiters);
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
            await _probeLock.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                if (!publish && _state.TryGetValue(ProviderKind.GeminiCli, out var existing))
                {
                    return [DisplayState(existing)];
                }

                if (!publish && await ReadCacheAsync(linked.Token).ConfigureAwait(false) is { } cache)
                {
                    var cached = cache.Result;
                    _cached = cache;
                    _state[cached.Kind] = cached;
                    RefreshIfStale(cached);
                    return [DisplayState(cached)];
                }

                var result = await CheckOneAsync(ProviderKind.GeminiCli, linked.Token).ConfigureAwait(false);
                if (isStartup && result.ReadyForAsk && result.Models is { Count: 0 } && _cached is { } previous
                    && string.Equals(previous.Result.ExecutablePath, result.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                {
                    // A transient discovery failure must not empty a populated model picker.
                    result = result with { Models = previous.Result.Models };
                }

                _state[result.Kind] = result;

                if (publish)
                {
                    await PublishChangedAsync(result.Kind, linked.Token).ConfigureAwait(false);
                }

                return [DisplayState(result)];
            }
            finally
            {
                _probeLock.Release();
            }
        }
        finally
        {
            if (!isStartup)
            {
                Interlocked.Decrement(ref _explicitWaiters);
            }
        }
    }

    private async Task<ProbeCache?> ReadCacheAsync(CancellationToken ct)
    {
        if (appSettings is null || await appSettings.GetValueAsync(CacheSettingKey, ct).ConfigureAwait(false) is not { } json)
        {
            return null;
        }

        await EnsurePersistedPathLoadedAsync(ct).ConfigureAwait(false);
        var custom = GetPathOverride(ProviderKind.GeminiCli);
        var exe = ProviderLocator.Find(ProviderKind.GeminiCli, custom, options);
        try
        {
            var cache = JsonSerializer.Deserialize<ProbeCache>(json);
            return exe is not null && cache?.Result is { Kind: ProviderKind.GeminiCli, Models.Count: > 0, Capabilities: not null } result
                && string.Equals(result.ExecutablePath, exe, StringComparison.OrdinalIgnoreCase)
                && result.PathOverridden == (custom is not null) ? cache : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void RefreshIfStale(CliReadiness result)
    {
        var cache = _cached;
        if (cache is null || !ReferenceEquals(cache.Result, result))
        {
            return;
        }

        var stamp = ProviderService.StatExecutable(result.ExecutablePath);
        var age = time.GetUtcNow().ToUnixTimeMilliseconds() - cache.CheckedAt;
        if ((stamp != (cache.Size, cache.MtimeMs) || age >= ProviderService.CacheMaxAge.TotalMilliseconds)
            && Interlocked.CompareExchange(ref _refreshing, 1, 0) == 0)
        {
            _ = RefreshCacheAsync();
        }
    }

    private async Task RefreshCacheAsync()
    {
        try
        {
            await CheckInternalAsync(publish: true, isStartup: true, _shutdown.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // Application shutdown.
        }
        catch (Exception ex)
        {
            logs.CreateLogger<AdditionalCli>().LogDebug(ex, "Gemini cache refresh did not complete.");
        }
        finally
        {
            Volatile.Write(ref _refreshing, 0);
        }
    }

    public async Task<CliReadiness> SetPathAsync(ProviderKind kind, string? path, CancellationToken ct = default)
    {
        if (kind != ProviderKind.GeminiCli)
        {
            throw new ProviderException("not_found", "Unsupported additional CLI.");
        }

        string? persistedPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            _overrides.TryRemove(kind, out _);
            persistedPath = string.Empty;
        }
        else
        {
            string normalized;
            try
            {
                normalized = Path.GetFullPath(path.Trim().Trim('"'));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new ProviderException("invalid_path", "That is not a valid path.");
            }

            var ext = Path.GetExtension(normalized);
            var supported = ExecutableFile.IsProgram(normalized)
                            || ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
                            || ext.Equals(".bat", StringComparison.OrdinalIgnoreCase);
            if (!File.Exists(normalized) || !supported)
            {
                throw new ProviderException("invalid_path", OperatingSystem.IsWindows() ? "Choose the provider's .exe or .cmd file." : "Choose the provider's program file.");
            }

            _overrides[kind] = normalized;
            persistedPath = normalized;
        }

        _pathLoaded = true;
        if (appSettings is not null)
        {
            await appSettings.SetValueAsync(GeminiPathSettingKey, persistedPath, ct).ConfigureAwait(false);
        }

        lock (_startupProbeSync)
        {
            if (Volatile.Read(ref _explicitWaiters) == 0 && _startupProbeCts is { } startupCts)
            {
                try
                {
                    startupCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        await _probeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var checkedState = await CheckOneAsync(kind, ct).ConfigureAwait(false);
            _state[kind] = checkedState;
            await PublishChangedAsync(kind, ct).ConfigureAwait(false);
            return checkedState;
        }
        finally
        {
            _probeLock.Release();
        }
    }

    public AgentCapabilities CapabilitiesOf(ProviderKind kind)
    {
        if (kind != ProviderKind.GeminiCli)
        {
            return new AgentCapabilities(
                Streaming: false,
                Resume: false,
                LiveSteering: SteeringMode.None,
                Interrupt: false,
                ReadOnly: false,
                ApprovalRequests: false,
                StrictMcp: false,
                NativeStructuredOutput: false,
                BlockedReason: "This CLI is not supported.");
        }

        if (!_state.TryGetValue(kind, out var readiness))
        {
            return GeminiCliAgent.CreateCapabilities(ready: false, resume: false, strictMcp: false, UncheckedReason);
        }

        readiness = DisplayState(readiness);
        return GeminiCliAgent.CreateCapabilities(
            readiness.ReadyForAsk,
            readiness.Capabilities.Resume,
            readiness.Capabilities.StrictMcp,
            readiness.BlockedReason,
            acp: readiness.Capabilities.ApprovalRequests);
    }

    public ResolvedProfile Resolve(ProviderKind kind, string? profileId)
    {
        if (kind != ProviderKind.GeminiCli)
        {
            throw new ProviderException("provider_blocked", "This CLI is not supported.");
        }

        if (!_state.TryGetValue(kind, out var readiness))
        {
            throw new ProviderException("provider_blocked", UncheckedReason);
        }

        readiness = DisplayState(readiness);
        if (!readiness.ReadyForAsk || readiness.BlockedReason is not null)
        {
            throw new ProviderException("provider_blocked", readiness.BlockedReason ?? "CLI is blocked.");
        }

        if (string.IsNullOrWhiteSpace(readiness.ExecutablePath) || !File.Exists(readiness.ExecutablePath))
        {
            throw new ProviderException("not_installed", $"{readiness.Name} executable was not found.");
        }

        var expectedProfile = CommandOf(kind) + "-subscription";
        if (!string.IsNullOrWhiteSpace(profileId) && !string.Equals(profileId, expectedProfile, StringComparison.Ordinal))
        {
            throw new ProviderException("unknown_profile", $"{readiness.Name} only uses its own CLI subscription sign-in.");
        }

        return new ResolvedProfile(kind, readiness.ExecutablePath, expectedProfile, ProfileAuthMode.Subscription, null, null, null);
    }

    public static string ProviderHome(ProviderKind kind, AppPaths paths) => Path.Combine(paths.Providers, CommandOf(kind));

    /// <summary>The console command that signs in, or null when the CLI is missing.</summary>
    internal async Task<(string Executable, string[] Arguments, IReadOnlyDictionary<string, string>? Environment)?> LoginAsync(AppPaths paths, CancellationToken ct)
    {
        await EnsurePersistedPathLoadedAsync(ct).ConfigureAwait(false);
        if (ProviderLocator.Find(ProviderKind.GeminiCli, GetPathOverride(ProviderKind.GeminiCli), options) is not { } exe)
        {
            return null;
        }

        return Antigravity.Is(exe)
            ? (exe, ["login"], null)
            : (exe, [], new Dictionary<string, string>
            {
                ["GEMINI_CLI_HOME"] = ProviderHome(ProviderKind.GeminiCli, paths),
            });
    }

    public async Task<IAgentSession> StartAsync(AgentSessionSpec spec, AppPaths paths, CancellationToken ct)
    {
        var caps = CapabilitiesOf(spec.Profile.Kind);
        var privateDir = Path.Combine(paths.Runtime, "mcp");
        var home = spec.Profile.ProviderHome
            ?? (Antigravity.Is(spec.Profile.ExecutablePath) ? Path.Combine(paths.Providers, "antigravity") : ProviderHome(spec.Profile.Kind, paths));
        var supportsAdminPolicy = _state.TryGetValue(spec.Profile.Kind, out var readiness) && readiness.SupportsAdminPolicy;
        return spec.Profile.Kind switch
        {
            ProviderKind.GeminiCli => await GeminiCliAgent.StartAsync(
                launcher,
                spec,
                caps,
                home,
                privateDir,
                redactor,
                logs.CreateLogger<GeminiCliAgent>(),
                ct,
                supportsAdminPolicy).ConfigureAwait(false),
            _ => throw new AgentStartException("provider_blocked", "Unsupported provider."),
        };
    }

    public void Dispose()
    {
        CancelPendingProbes();
        _shutdown.Dispose();
        _probeLock.Dispose();
    }

    private Task PublishChangedAsync(ProviderKind kind, CancellationToken ct) =>
        events.PublishAsync(EventEnvelope.Create(ProviderEvents.Changed, new
        {
            kind = WireKind(kind),
        }, at: time.GetUtcNow()), ct);

    private static string WireKind(ProviderKind kind) => kind == ProviderKind.GeminiCli
        ? "geminiCli"
        : throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported additional CLI.");

    private static string CommandOf(ProviderKind kind) => kind == ProviderKind.GeminiCli
        ? "gemini"
        : throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported additional CLI.");

    private async Task<CliReadiness> CheckOneAsync(ProviderKind kind, CancellationToken ct)
    {
        await EnsurePersistedPathLoadedAsync(ct).ConfigureAwait(false);
        var command = CommandOf(kind);
        var overridden = _overrides.TryGetValue(kind, out var customPath);
        var exe = ProviderLocator.Find(kind, overridden ? customPath : null, options);
        if (exe is null)
        {
            return Evaluate(command, null, string.Empty, found: false, null, overridden);
        }

        var cwd = Directory.CreateTempSubdirectory("ks-probe-");
        try
        {
            Task<CommandOutput> RunAsync(string[] flags)
            {
                var spec = new ProcessSpec(exe, flags, cwd.FullName, "probe");
                return RetryTimedOutAsync(() => launcher.RunToEndAsync(spec, ProbeTimeout, ct));
            }

            var antigravity = Antigravity.Is(exe);
            async Task<(IReadOnlyList<ModelDto> Models, string? Reason)> ModelsAsync()
            {
                try
                {
                    if (antigravity)
                    {
                        return Antigravity.ParseModels(await RunAsync(["models"]).ConfigureAwait(false));
                    }

                    return ParseGeminiModels(await RunAsync(["models", "list", "-o", "json"]).ConfigureAwait(false));
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
                {
                    return ([], "Could not query Gemini CLI models.");
                }
            }

            static string Text(CommandOutput output) => output.ExitCode == 0 ? output.Stdout + "\n" + output.Stderr : string.Empty;
            var version = RunAsync(["--version"]);
            var help = RunAsync(antigravity ? ["acp", "--help"] : ["--help"]);
            var models = ModelsAsync();
            await Task.WhenAll(version, help, models).ConfigureAwait(false);
            var (list, reason) = await models.ConfigureAwait(false);
            var result = Evaluate(command, Text(await version.ConfigureAwait(false)), Text(await help.ConfigureAwait(false)),
                found: true, exe, overridden, list, reason);
            if (result.ReadyForAsk && list.Count > 0 && appSettings is not null
                && ProviderService.StatExecutable(exe) is (long size, long mtime))
            {
                var cache = new ProbeCache(size, mtime, time.GetUtcNow().ToUnixTimeMilliseconds(), result);
                await appSettings.SetValueAsync(CacheSettingKey, JsonSerializer.Serialize(cache), ct).ConfigureAwait(false);
                _cached = cache;
            }

            return result;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            return Evaluate(command, null, string.Empty, found: true, exe, overridden);
        }
        finally
        {
            DeleteProbeDirectory(cwd);
        }
    }

    internal static async Task<CommandOutput> RetryTimedOutAsync(Func<Task<CommandOutput>> run)
    {
        for (var attempt = 0; ; attempt++)
        {
            var output = await run().ConfigureAwait(false);
            if (!output.TimedOut || attempt == 2)
            {
                return output;
            }
        }
    }

    internal static void CleanupOldProbes(DirectoryInfo temp, DateTime cutoffUtc)
    {
        try
        {
            foreach (var dir in temp.EnumerateDirectories("ks-probe-????????.???"))
            {
                if (dir.Name.Length == "ks-probe-xxxxxxxx.xxx".Length && dir.LastWriteTimeUtc < cutoffUtc)
                {
                    DeleteProbeDirectory(dir);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Temp may not be readable during startup.
        }
    }

    private static void DeleteProbeDirectory(DirectoryInfo directory)
    {
        try
        {
            // Windows Directory.Delete removes nested junctions themselves, without traversing their targets.
            if ((directory.Attributes & FileAttributes.ReparsePoint) == 0)
            {
                directory.Delete(recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A provider may still have a file open. Retry old probe directories on startup.
        }
    }
}
