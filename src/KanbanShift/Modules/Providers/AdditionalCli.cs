using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Providers.Agents;
using KanbanShift.Modules.Providers.Contracts;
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
    bool SupportsAdminPolicy = false);

/// <summary>
/// Capability-based registry and launcher for Gemini CLI (M11 / D15).
/// Probes the installed CLI version and flags: when <c>--acp</c> and <c>--policy</c> are present, enables full Ask,
/// Write (three approval levels), and workflow support; older CLIs without <c>--acp</c> remain restricted to read-only Ask.
/// </summary>
internal sealed partial class AdditionalCli(
    ProcessLauncher launcher,
    SecretRedactor redactor,
    EventStore events,
    TimeProvider time,
    ILoggerFactory logs,
    ProviderOptions? options = null) : IDisposable
{
    public const string UncheckedReason = "Run Check additional CLIs in Settings → Providers to verify flags.";

    private readonly ConcurrentDictionary<ProviderKind, CliReadiness> _state = new();
    private readonly ConcurrentDictionary<ProviderKind, string> _overrides = new();
    private readonly SemaphoreSlim _probeLock = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _startupProbeSync = new();
    private CancellationTokenSource? _startupProbeCts;
    private int _explicitWaiters;

    [GeneratedRegex(@"(?m)^\s*v?(\d+\.\d+\.\d+(?:-[\w.-]+)?)\s*$")]
    private static partial Regex VersionPattern();

    internal static CliReadiness Evaluate(
        string command,
        string? version,
        string help,
        bool found,
        string? executablePath = null,
        bool pathOverridden = false)
    {
        if (!string.Equals(command, "gemini", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentOutOfRangeException(nameof(command), command, "Unsupported additional CLI.");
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
            adminPolicy);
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

    public async Task<CliReadiness[]> ListAsync(CancellationToken ct = default)
    {
        if (_state.TryGetValue(ProviderKind.GeminiCli, out var gemini))
        {
            return [gemini];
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
                    return [existing];
                }

                var result = await CheckOneAsync(ProviderKind.GeminiCli, linked.Token).ConfigureAwait(false);
                _state[result.Kind] = result;

                if (publish)
                {
                    await PublishChangedAsync(result.Kind, linked.Token).ConfigureAwait(false);
                }

                return [result];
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

    public async Task<CliReadiness> SetPathAsync(ProviderKind kind, string? path, CancellationToken ct = default)
    {
        if (kind != ProviderKind.GeminiCli)
        {
            throw new ProviderException("not_found", "Unsupported additional CLI.");
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            _overrides.TryRemove(kind, out _);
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
                throw new ProviderException("invalid_path", "That is not a valid Windows path.");
            }

            var ext = Path.GetExtension(normalized);
            var supported = ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)
                            || ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
                            || ext.Equals(".bat", StringComparison.OrdinalIgnoreCase);
            if (!File.Exists(normalized) || !supported)
            {
                throw new ProviderException("invalid_path", "Choose the provider's .exe or .cmd file.");
            }

            _overrides[kind] = normalized;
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

    public async Task<IAgentSession> StartAsync(AgentSessionSpec spec, AppPaths paths, CancellationToken ct)
    {
        var caps = CapabilitiesOf(spec.Profile.Kind);
        var privateDir = Path.Combine(paths.Runtime, "mcp");
        var home = spec.Profile.ProviderHome ?? ProviderHome(spec.Profile.Kind, paths);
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
            async Task<string> RunAsync(string[] flags)
            {
                var spec = new ProcessSpec(exe, flags, cwd.FullName, "probe");
                var output = await launcher.RunToEndAsync(spec, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                return output.ExitCode == 0 ? output.Stdout + "\n" + output.Stderr : string.Empty;
            }

            var version = await RunAsync(["--version"]).ConfigureAwait(false);
            var help = await RunAsync(["--help"]).ConfigureAwait(false);
            return Evaluate(command, version, help, found: true, exe, overridden);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            return Evaluate(command, null, string.Empty, found: true, exe, overridden);
        }
        finally
        {
            try
            {
                cwd.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A CLI may have created its own files. Never recursively delete provider data.
            }
        }
    }
}
