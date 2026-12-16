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
    ApprovalMode[]? SupportedApprovalModes = null);

/// <summary>
/// Capability-based registry and launcher for Gemini CLI and OpenCode (M11).
/// A CLI stays blocked until its version and safety flags are verified by probing; write mode always stays blocked
/// while headless stdio lacks host approval requests.
/// </summary>
internal sealed partial class AdditionalCli(
    ProcessLauncher launcher,
    SecretRedactor redactor,
    EventStore events,
    TimeProvider time,
    ILoggerFactory logs) : IDisposable
{
    public const string UncheckedReason = "Run Check additional CLIs in Settings → Providers to verify flags.";

    private readonly ConcurrentDictionary<ProviderKind, CliReadiness> _state = new();
    private readonly ConcurrentDictionary<ProviderKind, string> _overrides = new();
    private readonly SemaphoreSlim _probeLock = new(1, 1);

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
        var gemini = string.Equals(command, "gemini", StringComparison.OrdinalIgnoreCase);
        var kind = gemini ? ProviderKind.GeminiCli : ProviderKind.OpenCode;
        var name = gemini ? "Gemini CLI" : "OpenCode";
        var verified = gemini ? GeminiCliAgent.VerifiedVersion : OpenCodeAgent.VerifiedVersion;
        var parsed = VersionPattern().Match(version ?? string.Empty) is { Success: true } match ? match.Groups[1].Value : null;
        bool Has(string flag) => help.Contains(flag, StringComparison.Ordinal);

        var events = gemini
            ? Has("--prompt") && Has("--output-format") && Has("stream-json")
            : Has("--format") && Has("json") && Has("--agent");
        var plan = gemini
            ? Has("--approval-mode") && Has("plan")
            : Has("--agent") && Has("--pure");
        var resume = gemini ? Has("--resume") : Has("--session");
        var strictMcp = gemini
            ? Has("--allowed-mcp-server-names")
            : Has("--pure") && Has("--agent");

        var ready = found && parsed is not null && events && plan && strictMcp;
        string? blockedReason = null;
        if (!ready)
        {
            blockedReason = !found
                ? "CLI missing from PATH."
                : parsed is null
                    ? "Version check failed."
                    : !events
                        ? "JSON streaming flags unavailable."
                        : !plan
                            ? "Cannot enforce read-only tool permissions."
                            : "Cannot enforce exclusive MCP proxy configuration.";
        }

        var writeBlockedReason = ready ? AgentCapabilities.NoHostApproval : blockedReason;
        var capabilities = new CliCapabilitiesDto(
            Streaming: ready,
            Resume: ready && resume,
            LiveSteering: "none",
            Interrupt: ready,
            ReadOnly: ready,
            ApprovalRequests: false,
            StrictMcp: ready && strictMcp,
            NativeStructuredOutput: false);

        return new CliReadiness(
            kind,
            name,
            found,
            parsed,
            verified,
            parsed == verified,
            events,
            plan,
            ready,
            ready ? ["ask"] : [],
            blockedReason,
            writeBlockedReason,
            capabilities,
            executablePath,
            pathOverridden,
            [ApprovalMode.ReadOnly]);
    }

    public static bool TryParseKind(string value, out ProviderKind kind)
    {
        if (string.Equals(value, "gemini", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "geminiCli", StringComparison.OrdinalIgnoreCase))
        {
            kind = ProviderKind.GeminiCli;
            return true;
        }

        if (string.Equals(value, "opencode", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "openCode", StringComparison.OrdinalIgnoreCase))
        {
            kind = ProviderKind.OpenCode;
            return true;
        }

        kind = default;
        return false;
    }

    public async Task<CliReadiness[]> ListAsync(CancellationToken ct = default)
    {
        if (_state.TryGetValue(ProviderKind.GeminiCli, out var gemini) && _state.TryGetValue(ProviderKind.OpenCode, out var openCode))
        {
            return [gemini, openCode];
        }

        return await CheckInternalAsync(publish: false, ct).ConfigureAwait(false);
    }

    public Task<CliReadiness[]> CheckAsync(CancellationToken ct = default) => CheckInternalAsync(publish: true, ct);

    private async Task<CliReadiness[]> CheckInternalAsync(bool publish, CancellationToken ct)
    {
        await _probeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var results = await Task.WhenAll(
                CheckOneAsync(ProviderKind.GeminiCli, ct),
                CheckOneAsync(ProviderKind.OpenCode, ct)).ConfigureAwait(false);
            foreach (var item in results)
            {
                _state[item.Kind] = item;
            }

            if (publish)
            {
                foreach (var item in results)
                {
                    await PublishChangedAsync(item.Kind, ct).ConfigureAwait(false);
                }
            }

            return results;
        }
        finally
        {
            _probeLock.Release();
        }
    }

    public async Task<CliReadiness> SetPathAsync(ProviderKind kind, string? path, CancellationToken ct = default)
    {
        if (kind is not (ProviderKind.GeminiCli or ProviderKind.OpenCode))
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
        if (!_state.TryGetValue(kind, out var readiness))
        {
            return kind == ProviderKind.GeminiCli
                ? GeminiCliAgent.CreateCapabilities(ready: false, resume: false, strictMcp: false, UncheckedReason)
                : OpenCodeAgent.CreateCapabilities(ready: false, resume: false, strictMcp: false, UncheckedReason);
        }

        return kind == ProviderKind.GeminiCli
            ? GeminiCliAgent.CreateCapabilities(readiness.ReadyForAsk, readiness.Capabilities.Resume, readiness.Capabilities.StrictMcp,
                readiness.BlockedReason)
            : OpenCodeAgent.CreateCapabilities(readiness.ReadyForAsk, readiness.Capabilities.Resume, readiness.Capabilities.StrictMcp,
                readiness.BlockedReason);
    }

    public ResolvedProfile Resolve(ProviderKind kind, string? profileId)
    {
        if (kind is not (ProviderKind.GeminiCli or ProviderKind.OpenCode))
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
                ct).ConfigureAwait(false),
            ProviderKind.OpenCode => await OpenCodeAgent.StartAsync(
                launcher,
                spec,
                caps,
                home,
                privateDir,
                redactor,
                logs.CreateLogger<OpenCodeAgent>(),
                ct).ConfigureAwait(false),
            _ => throw new AgentStartException("provider_blocked", "Unsupported provider."),
        };
    }

    public void Dispose() => _probeLock.Dispose();

    private Task PublishChangedAsync(ProviderKind kind, CancellationToken ct) =>
        events.PublishAsync(EventEnvelope.Create(ProviderEvents.Changed, new
        {
            kind = WireKind(kind),
        }, at: time.GetUtcNow()), ct);

    private static string WireKind(ProviderKind kind) => kind == ProviderKind.GeminiCli ? "geminiCli" : "openCode";

    private static string CommandOf(ProviderKind kind) => kind == ProviderKind.GeminiCli ? "gemini" : "opencode";

    private async Task<CliReadiness> CheckOneAsync(ProviderKind kind, CancellationToken ct)
    {
        var command = CommandOf(kind);
        var overridden = _overrides.TryGetValue(kind, out var customPath);
        var exe = overridden ? (File.Exists(customPath) ? customPath : null) : CommandProbe.Find(command);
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
            var help = await RunAsync(kind == ProviderKind.GeminiCli ? ["--help"] : ["run", "--help"]).ConfigureAwait(false);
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
