using System.Globalization;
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
    ISignInFiles signInFiles,
    ClaudeSettingsReader claudeSettings,
    ClaudeLongLivedSignIn longLived,
    CredentialStore credentials,
    ITerminalLauncher terminal,
    AppPaths paths,
    ProviderOptions options,
    SecretRedactor redactor,
    TimeProvider time,
    ILogger<ProviderService> log) : IProviderRegistry, IDisposable
{
    public const string ApiKeyKind = "provider-key";
    internal const int CurrentProbeSchemaVersion = 5;
    internal static readonly TimeSpan CacheMaxAge = TimeSpan.FromHours(4);

    /// <summary>A sign-in can end on the provider's side without any local change, so an old check is repeated when the user returns.</summary>
    internal static readonly TimeSpan ReturnCheckAge = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan RuntimeExpiryGuardWindow = TimeSpan.FromMinutes(30);
    internal const string SettingsMethod = "settings";
    internal const string LongLivedMethod = "longLived";
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private const string ProviderColumns = "kind, executable_path, path_override, version, detected_at, auth_state, auth_method, auth_plan, auth_account, auth_detail, auth_checked_at, models_json, sandbox_status, quota_json, cli_file_size, cli_mtime_ms, probe_schema_version, signin_stamp, quota_account, quota_since";
    private const string ProfileColumns = "id, provider_kind, name, auth_mode, credential_ref, default_model, is_default";

    // One gate per provider: probes of different CLIs run side by side, while a refresh and a path change for the same CLI never overlap.
    private readonly Dictionary<ProviderKind, SemaphoreSlim> _gates = Enum.GetValues<ProviderKind>().ToDictionary(k => k, _ => new SemaphoreSlim(1, 1));
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _probeSync = new();
    private readonly Dictionary<ProviderKind, InFlightProbe> _inFlight = [];
    private readonly HashSet<Task> _backgroundTasks = [];

    internal Func<ProviderKind, CancellationToken, Task>? OnBeforeDetectForTest { get; set; }

    private sealed class InFlightProbe(CancellationToken shutdownToken)
    {
        public CancellationTokenSource Cts { get; } = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
        public Task Task { get; set; } = Task.CompletedTask;
        public bool Force { get; set; }
        public bool AllowClearExpired { get; set; }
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
        long Probe_Schema_Version = 0,
        string? Signin_Stamp = null,
        string? Quota_Account = null,
        long? Quota_Since = null);

    private sealed record ProfileRow(string Id, string Provider_Kind, string Name, string Auth_Mode, string? Credential_Ref, string? Default_Model,
        long Is_Default);

    /// <summary><see cref="Models"/> is null when the CLI did not report a list.</summary>
    private sealed record Detection(string? Path, string? Version, AuthProbeResult Auth, IReadOnlyList<ModelDto>? Models, string? Sandbox,
        ProviderQuotaDto? Quota = null, string? SignInStamp = null);

    private sealed record AuthProbeResult(AuthState Auth, string? Method, string? Plan, string? Account, string? Detail)
    {
        public static AuthProbeResult Unknown(string detail) => new(AuthState.Unknown, null, null, null, detail);

        /// <summary>The account a quota belongs to. One email can hold several plans, each with its own limits.</summary>
        public string? QuotaAccount => Auth == AuthState.LoggedIn ? $"{Method}|{Account}|{Plan}" : null;
    }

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
            else if (IsCacheStale(kind, existing))
            {
                TriggerBackgroundReprobe(kind, SignInFileChanged(kind, existing));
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
        else if (IsCacheStale(kind, row))
        {
            TriggerBackgroundReprobe(kind, SignInFileChanged(kind, row));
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
            else if (IsCacheStale(kind, existing, checkInstall: true))
            {
                pending.Add(StartOrJoinProbeAsync(kind, force: true, isBackgroundStartup: true, ct, SignInFileChanged(kind, existing)));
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

    private string? SignInStamp(ProviderKind kind)
    {
        // The account sign-in of the CLI does not matter while a long-lived one is in use.
        if (kind == ProviderKind.ClaudeCode && longLived.SavedAt is { } savedAt)
        {
            return $"{LongLivedMethod} {savedAt.ToUnixTimeMilliseconds()}";
        }

        var files = SignInPaths.For(kind, options, paths);
        if (files.Count == 0)
        {
            return null;
        }

        // Other settings change often. The settings file counts only while it holds the sign-in.
        var stamp = string.Join(' ', files.Select(signInFiles.Stat));
        return kind == ProviderKind.ClaudeCode && claudeSettings.Read() is { } signIn
            ? $"{stamp} {signIn.Endpoint} {signInFiles.Stat(SignInPaths.ClaudeSettings(options)!)}"
            : stamp;
    }

    private bool SignInFileChanged(ProviderKind kind, ProviderRow row) =>
        !string.Equals(SignInStamp(kind), row.Signin_Stamp, StringComparison.Ordinal);

    /// <summary>The CLI's sign-in file changed (D5): ask the CLI again, unless this state of the file was already checked.</summary>
    internal async Task RecheckSignInAsync(ProviderKind kind)
    {
        var row = await ReadRowAsync(kind, _shutdown.Token).ConfigureAwait(false);
        if (row?.Detected_At is null || !SignInFileChanged(kind, row))
        {
            return;
        }

        await StartOrJoinProbeAsync(kind, force: true, isBackgroundStartup: true, _shutdown.Token, allowClearExpired: true).ConfigureAwait(false);
    }

    /// <summary>The user is back at the app: refresh what is out of date, and repeat a sign-in check that is old.</summary>
    internal async Task RecheckOnReturnAsync(CancellationToken ct)
    {
        var rows = await ReadAllRowsAsync(ct).ConfigureAwait(false);
        var oldest = time.GetUtcNow().ToUnixTimeMilliseconds() - (long)ReturnCheckAge.TotalMilliseconds;
        foreach (var kind in ProviderCatalog.All)
        {
            if (!rows.TryGetValue(ProviderCatalog.Db(kind), out var row) || row.Detected_At is null)
            {
                continue;
            }

            if (IsCacheStale(kind, row, checkInstall: true))
            {
                TriggerBackgroundReprobe(kind, SignInFileChanged(kind, row));
            }
            else if (row.Executable_Path is not null && row.Auth_Checked_At <= oldest)
            {
                RunInBackground(kind, () => CheckAuthAsync(kind, _shutdown.Token));
            }
        }
    }

    private bool IsCacheStale(ProviderKind kind, ProviderRow row, bool checkInstall = false)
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

        if (row.Executable_Path is null)
        {
            // Only startup and app focus check for new installs. Event readers must not probe unrelated CLIs.
            return checkInstall && ProviderLocator.Find(kind, row.Path_Override, options) is not null;
        }

        var (size, mtimeMs) = StatExecutable(row.Executable_Path);
        return size != row.Cli_File_Size || mtimeMs != row.Cli_Mtime_Ms || SignInFileChanged(kind, row);
    }

    private void TriggerBackgroundReprobe(ProviderKind kind, bool allowClearExpired = false)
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
                existing.AllowClearExpired |= allowClearExpired && !existing.ProbingStarted;
                return;
            }

            var probe = new InFlightProbe(_shutdown.Token)
            {
                Force = true,
                AllowClearExpired = allowClearExpired,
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
            activeTasks = [.. _inFlight.Values.Select(p => p.Task), .. _backgroundTasks];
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
        // An explicit refresh may clear a runtime 'expired' state, but not while the CLI still has the same sign-in that expired.
        await StartOrJoinProbeAsync(kind, force: true, isBackgroundStartup: false, ct, allowClearExpired: true).ConfigureAwait(false);
        return await GetAsync(kind, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// D5: lightweight auth check that queries only the CLI's own auth status command (skipping heavy model discovery
    /// probes such as <c>claude -p</c> initialize). Never overwrites a recently observed runtime <c>expired</c> state
    /// back to <c>loggedIn</c> in SQLite, while returning the live CLI auth result to the caller. A check that got no answer
    /// changes nothing. Another account starts a full detection, because its models can differ.
    /// </summary>
    public async Task<ProviderStatusDto> CheckAuthAsync(ProviderKind kind, CancellationToken ct = default)
    {
        await EnsureProfilesAsync(ct).ConfigureAwait(false);
        if (kind == ProviderKind.GeminiCli)
        {
            return await GetAsync(kind, ct).ConfigureAwait(false);
        }

        var gate = _gates[kind];
        await gate.WaitAsync(ct).ConfigureAwait(false);
        AuthProbeResult? liveAuth = null;
        var saved = AuthSave.Same;
        long checkedAtMs = time.GetUtcNow().ToUnixTimeMilliseconds();
        try
        {
            var current = await ReadRowAsync(kind, ct).ConfigureAwait(false);
            var path = ProviderLocator.Find(kind, current?.Path_Override, options);
            if (path is not null)
            {
                try
                {
                    liveAuth = kind == ProviderKind.ClaudeCode
                        ? await ProbeClaudeAuthAsync(path, Path.GetTempPath(), ct).ConfigureAwait(false)
                        : await ProbeCodexAuthAsync(path, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var reason = redactor.Redact(ex.Message);
                    log.LogWarning("{Kind} auth check failed: {Reason}", ProviderCatalog.Db(kind), reason);
                    liveAuth = AuthProbeResult.Unknown("Auth check failed: " + reason);
                }

                checkedAtMs = time.GetUtcNow().ToUnixTimeMilliseconds();
                saved = await SaveAuthCheckAsync(kind, liveAuth, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }

        if (saved == AuthSave.NewSignIn)
        {
            TriggerBackgroundReprobe(kind);
        }

        var row = await ReadRowAsync(kind, ct).ConfigureAwait(false);
        var profiles = await ReadAllProfilesAsync(ct).ConfigureAwait(false);
        var dto = ToDto(kind, row, profiles);
        if (liveAuth is not null && saved == AuthSave.Kept)
        {
            return dto with
            {
                Auth = new ProviderAuthDto(
                    liveAuth.Auth,
                    liveAuth.Method ?? dto.Auth.Method,
                    liveAuth.Plan ?? dto.Auth.Plan,
                    liveAuth.Account ?? dto.Auth.Account,
                    liveAuth.Detail ?? dto.Auth.Detail,
                    checkedAtMs),
            };
        }

        return dto;
    }

    private async Task StartOrJoinProbeAsync(ProviderKind kind, bool force, bool isBackgroundStartup, CancellationToken ct,
        bool allowClearExpired = false)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (_shutdown.IsCancellationRequested)
            {
                throw new OperationCanceledException(_shutdown.Token);
            }

            Task? waitBeforeStarting = null;
            InFlightProbe? probe = null;
            lock (_probeSync)
            {
                if (_inFlight.TryGetValue(kind, out var existing) && !existing.Superseded && !existing.Task.IsCompleted)
                {
                    if (allowClearExpired && existing.ProbingStarted)
                    {
                        waitBeforeStarting = existing.Task;
                    }
                    else
                    {
                        if (force)
                        {
                            existing.Force = true;
                        }

                        if (allowClearExpired)
                        {
                            existing.AllowClearExpired = true;
                        }

                        probe = existing;
                    }
                }
                else
                {
                    probe = new InFlightProbe(_shutdown.Token)
                    {
                        Force = force,
                        AllowClearExpired = allowClearExpired,
                    };

                    // Register first, then run on the thread pool. SQLite calls complete inline, so a probe that finds nothing to run
                    // (CLI not installed, or already detected) can finish before this method returns. Started inline, it would unregister
                    // itself before being registered, leave a finished probe behind, and every later Refresh would join it and never probe.
                    _inFlight[kind] = probe;
                    probe.Task = Task.Run(() => RunProbeExclusiveAsync(kind, probe), CancellationToken.None);
                }

                if (probe is not null && !isBackgroundStartup)
                {
                    probe.ExplicitWaiters++;
                }
            }

            if (waitBeforeStarting is not null)
            {
                try
                {
                    await waitBeforeStarting.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    // Stale in-flight probe did not succeed; continue and start a fresh probe.
                }

                continue;
            }

            try
            {
                await probe!.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                if (!isBackgroundStartup)
                {
                    lock (_probeSync)
                    {
                        probe!.ExplicitWaiters--;
                    }
                }
            }

            return;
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

                if (OnBeforeDetectForTest is { } hook)
                {
                    await hook(kind, token).ConfigureAwait(false);
                }

                var detection = await DetectCoreAsync(kind, current?.Path_Override, token).ConfigureAwait(false);
                bool allowClearExpired;
                lock (_probeSync)
                {
                    allowClearExpired = probe.AllowClearExpired;
                }

                await SaveDetectionAsync(kind, detection, token, allowClearExpired).ConfigureAwait(false);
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

    private async Task DetectAndSaveCoreAsync(ProviderKind kind, string? pathOverride, CancellationToken ct, bool allowClearExpired = false)
    {
        var detection = await DetectCoreAsync(kind, pathOverride, ct).ConfigureAwait(false);
        await SaveDetectionAsync(kind, detection, ct, allowClearExpired).ConfigureAwait(false);
    }

    private async Task<Detection> DetectCoreAsync(ProviderKind kind, string? pathOverride, CancellationToken ct)
    {
        var path = ProviderLocator.Find(kind, pathOverride, options);
        if (path is null)
        {
            return new Detection(null, null,
                AuthProbeResult.Unknown(pathOverride is null ? "Not installed." : "The configured executable does not exist."), [], null,
                SignInStamp: SignInStamp(kind));
        }

        // Read before asking the CLI: a sign-in during the detection then still counts as a change.
        var stamp = SignInStamp(kind);
        try
        {
            var detection = kind == ProviderKind.ClaudeCode
                ? await DetectClaudeAsync(path, ct).ConfigureAwait(false)
                : await DetectCodexAsync(path, ct).ConfigureAwait(false);
            return detection with { SignInStamp = stamp };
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
            return new Detection(path, null, AuthProbeResult.Unknown("Detection failed: " + reason), null, null, SignInStamp: stamp);
        }
    }

    private async Task<Detection> DetectClaudeAsync(string exe, CancellationToken ct)
    {
        var cwd = Path.GetTempPath();
        var version = await RunAsync(exe, ["--version"], cwd, null, ct).ConfigureAwait(false);
        var ver = ParseVersion(version.Stdout);
        var auth = await ProbeClaudeAuthAsync(exe, cwd, ct).ConfigureAwait(false);
        var models = await ClaudeModelsAsync(exe, cwd, ct).ConfigureAwait(false);
        return new Detection(exe, ver, auth, models, null);
    }

    private async Task<AuthProbeResult> ProbeClaudeAuthAsync(string exe, string cwd, CancellationToken ct)
    {
        if (longLived.SavedAt is { } savedAt)
        {
            return new AuthProbeResult(AuthState.LoggedIn, LongLivedMethod, null, null,
                string.Create(CultureInfo.InvariantCulture, $"Long-lived sign-in, saved on {savedAt:yyyy-MM-dd}. It lasts one year."));
        }

        // The status command only repeats that the settings hold a token. Whether the endpoint accepts it is known after a real request.
        if (claudeSettings.Read() is { } signIn)
        {
            return new AuthProbeResult(AuthState.LoggedIn, SettingsMethod, null, null, $"Uses the token in your Claude Code settings ({signIn.Endpoint}).");
        }

        // Without the user's settings: a token there would hide that the account itself is signed out.
        var status = await RunAsync(exe, ["--setting-sources", "", "auth", "status"], cwd, null, ct).ConfigureAwait(false);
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

        if (auth == AuthState.LoggedOut && claudeSettings.RejectedEndpoint is { } endpoint)
        {
            return new AuthProbeResult(AuthState.Expired, SettingsMethod, null, null,
                $"{endpoint} refused the token in your Claude Code settings, and no Claude account is signed in. Sign in, or put a new token in the settings.");
        }

        if (auth != AuthState.LoggedIn || method is null or "claude.ai")
        {
            return new AuthProbeResult(auth, method, plan, account, detail);
        }

        return new AuthProbeResult(AuthState.LoggedOut, method, null, null,
            "Claude Code signs in with a setting that KanbanShift does not use. Sign in with your Claude account, or add an API key profile.");
    }

    private async Task<IReadOnlyList<ModelDto>?> ClaudeModelsAsync(string exe, string cwd, CancellationToken ct)
    {
        try
        {
            await using var p = await launcher.StartAsync(new ProcessSpec(exe,
                ["-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--setting-sources", ""], cwd, "probe",
                ClaudeEnvironment()), ct)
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
                return models is null ? null : ProviderModelCatalog.ParseClaudeModels(models);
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

        return null;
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

            var nextCursor = ProviderModelCatalog.NextCodexCursor(response);
            if (string.IsNullOrWhiteSpace(nextCursor) || string.Equals(nextCursor, cursor, StringComparison.Ordinal))
            {
                break;
            }

            cursor = nextCursor;
        }

        return ProviderModelCatalog.ParseCodexModels(collected);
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
            var auth = await ReadCodexAccountAsync(rpc, ct).ConfigureAwait(false);
            var list = await ReadCodexModelsAsync(rpc, ct).ConfigureAwait(false);
            string? sandbox;
            try
            {
                sandbox = await CodexSandbox.StatusAsync(rpc, ProbeTimeout, ct).ConfigureAwait(false);
            }
            catch (CodexRpcException)
            {
                sandbox = "unknown";
            }

            var quota = auth.Auth == AuthState.LoggedIn ? await ReadCodexQuotaAsync(rpc, ct).ConfigureAwait(false) : null;
            return new Detection(exe, ver, auth, list, sandbox, quota);
        }
        catch (Exception ex) when (ex is CodexRpcException or TimeoutException or IOException or InvalidOperationException
                                       or System.ComponentModel.Win32Exception)
        {
            log.LogWarning("Codex app-server probe failed: {Message}", redactor.Redact(ex.Message));
            return new Detection(exe, ver, AuthProbeResult.Unknown("codex app-server did not answer: " + redactor.Redact(ex.Message)), null, null);
        }
    }

    private async Task<AuthProbeResult> ProbeCodexAuthAsync(string exe, CancellationToken ct)
    {
        var home = EnsureCodexHome();
        var cwd = Path.GetTempPath();
        try
        {
            await using var rpc = await CodexRpc.StartAsync(launcher, exe, home, cwd, null, null, ct).ConfigureAwait(false);
            await rpc.InitializeAsync(ct).ConfigureAwait(false);
            var auth = await ReadCodexAccountAsync(rpc, ct).ConfigureAwait(false);
            return auth;
        }
        catch (Exception ex) when (ex is CodexRpcException or TimeoutException or IOException or InvalidOperationException
                                       or System.ComponentModel.Win32Exception)
        {
            log.LogWarning("Codex auth check failed: {Message}", redactor.Redact(ex.Message));
            return AuthProbeResult.Unknown("codex app-server did not answer: " + redactor.Redact(ex.Message));
        }
    }

    /// <summary>Codex answers with an error when OpenAI no longer accepts the saved sign-in. Everything else about the CLI still works.</summary>
    private static async Task<AuthProbeResult> ReadCodexAccountAsync(CodexRpc rpc, CancellationToken ct)
    {
        try
        {
            return ParseCodexAccount(await rpc.RequestAsync("account/read", new JsonObject(), ProbeTimeout, ct).ConfigureAwait(false));
        }
        catch (CodexRpcException ex) when (ex.Message.Contains("sign in again", StringComparison.OrdinalIgnoreCase))
        {
            return new AuthProbeResult(AuthState.Expired, null, null, null,
                "OpenAI no longer accepts the Codex sign-in of KanbanShift. Sign in here again. Your own Codex keeps its sign-in.");
        }
    }

    private static AuthProbeResult ParseCodexAccount(JsonNode? account)
    {
        var acc = account?["account"] as JsonObject;
        return new AuthProbeResult(
            acc is null ? AuthState.LoggedOut : AuthState.LoggedIn,
            acc?["type"]?.GetValue<string>(),
            acc?["planType"]?.GetValue<string>(),
            acc?["email"]?.GetValue<string>(),
            acc is null ? "Not signed in for KanbanShift's isolated Codex home." : null);
    }

    /// <summary>PoC-Codex F6/F7: notify off and the unelevated Windows sandbox (otherwise sandboxing silently fails open).</summary>
    public string EnsureCodexHome()
    {
        var home = ProviderCatalog.CodexHome(paths, options);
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

    /// <summary>
    /// The status commands only say that a sign-in exists, not that the provider still accepts it. So an expiry that a session saw
    /// stays until the CLI writes its sign-in file again, or a session succeeds.
    /// </summary>
    internal static bool ShouldPreserveRuntimeExpiry(string? existingAuthState, long? existingAuthCheckedAtMs, AuthState detectedAuth,
        bool allowClearExpired, long nowMs, bool sameSignIn = false)
    {
        if (detectedAuth != AuthState.LoggedIn || !string.Equals(existingAuthState, "expired", StringComparison.Ordinal))
        {
            return false;
        }

        if (sameSignIn)
        {
            return true;
        }

        if (allowClearExpired)
        {
            return false;
        }

        if (existingAuthCheckedAtMs is not { } checkedAt)
        {
            return true;
        }

        return nowMs - checkedAt < (long)RuntimeExpiryGuardWindow.TotalMilliseconds;
    }

    private enum AuthSave
    {
        Same,

        /// <summary>The stored state stays: a session saw the sign-in expire, or the CLI gave no answer.</summary>
        Kept,

        /// <summary>Signed in again, or with another account.</summary>
        NewSignIn,
    }

    /// <summary>
    /// True when the CLI's sign-in file is unchanged since the last detection. A token from the settings does not expire like an account
    /// sign-in: the endpoint can accept it again without any change here, so it never counts.
    /// </summary>
    private static bool IsSameSignIn(ProviderRow? existing, string? stamp, AuthProbeResult auth) =>
        stamp is not null
        && !string.Equals(stamp, "none", StringComparison.Ordinal)
        && !string.Equals(auth.Method, SettingsMethod, StringComparison.Ordinal)
        && string.Equals(existing?.Signin_Stamp, stamp, StringComparison.Ordinal);

    private static bool IsOtherAccount(ProviderRow? existing, AuthProbeResult auth) =>
        auth.QuotaAccount is { } account && existing?.Quota_Account is { } previous && !string.Equals(previous, account, StringComparison.Ordinal);

    private async Task<AuthSave> SaveAuthCheckAsync(ProviderKind kind, AuthProbeResult auth, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var nowMs = now.ToUnixTimeMilliseconds();
        var kindDb = ProviderCatalog.Db(kind);
        var result = AuthSave.Same;
        var shouldNotify = false;
        var stamp = SignInStamp(kind);

        await db.WriteAsync(async (c, tx) =>
        {
            var existing = await c.QuerySingleOrDefaultAsync<ProviderRow>(new CommandDefinition(
                "SELECT " + ProviderColumns + " FROM providers WHERE kind = @kind", new
                {
                    kind = kindDb,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            if (existing is null)
            {
                return;
            }

            if ((auth.Auth == AuthState.Unknown && existing.Auth_State != "unknown")
                || ShouldPreserveRuntimeExpiry(existing.Auth_State, existing.Auth_Checked_At, auth.Auth, allowClearExpired: false, nowMs,
                    IsSameSignIn(existing, stamp, auth)))
            {
                result = AuthSave.Kept;
                return;
            }

            var nextState = StateDb(auth.Auth);
            var otherAccount = IsOtherAccount(existing, auth);
            if (auth.Auth == AuthState.LoggedIn && (otherAccount || existing.Auth_State != nextState))
            {
                result = AuthSave.NewSignIn;
            }

            await c.ExecuteAsync(new CommandDefinition(
                """
                UPDATE providers SET auth_state = @state, auth_method = @method, auth_plan = @plan,
                    auth_account = @account, auth_detail = @detail, auth_checked_at = @at,
                    quota_account = COALESCE(@quotaAccount, quota_account),
                    quota_since = CASE WHEN @otherAccount THEN @at ELSE quota_since END,
                    quota_json = CASE WHEN @otherAccount THEN NULL ELSE quota_json END
                WHERE kind = @kind
                """, new
                {
                    kind = kindDb,
                    state = nextState,
                    method = auth.Method,
                    plan = auth.Plan,
                    account = auth.Account,
                    detail = auth.Detail,
                    at = nowMs,
                    quotaAccount = auth.QuotaAccount,
                    otherAccount,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);

            if (!SameAuth(existing, nextState, auth))
            {
                await AppendChangedAsync(c, tx, kindDb, now, ct).ConfigureAwait(false);
                shouldNotify = true;
            }
        }, ct).ConfigureAwait(false);

        if (shouldNotify)
        {
            outbox.Notify();
        }

        return result;
    }

    private static bool SameAuth(ProviderRow row, string state, AuthProbeResult auth) =>
        string.Equals(row.Auth_State, state, StringComparison.Ordinal)
        && string.Equals(row.Auth_Method, auth.Method, StringComparison.Ordinal)
        && string.Equals(row.Auth_Plan, auth.Plan, StringComparison.Ordinal)
        && string.Equals(row.Auth_Account, auth.Account, StringComparison.Ordinal)
        && string.Equals(row.Auth_Detail, auth.Detail, StringComparison.Ordinal);

    private static Task AppendChangedAsync(Microsoft.Data.Sqlite.SqliteConnection c, Microsoft.Data.Sqlite.SqliteTransaction tx, string kindDb, DateTimeOffset at,
        CancellationToken ct) =>
        EventStore.AppendAsync(c, tx, EventEnvelope.Create(ProviderEvents.Changed, new
        {
            kind = kindDb,
        }, at: at), ct);

    /// <summary>Stores a detection. Subscribers hear about it only when something they show is different.</summary>
    private async Task SaveDetectionAsync(ProviderKind kind, Detection d, CancellationToken ct, bool allowClearExpired = false)
    {
        var now = time.GetUtcNow();
        var nowMs = now.ToUnixTimeMilliseconds();
        var kindDb = ProviderCatalog.Db(kind);
        var (cliFileSize, cliMtimeMs) = StatExecutable(d.Path);
        var shouldNotify = false;

        await db.WriteAsync(async (c, tx) =>
        {
            var existing = await c.QuerySingleOrDefaultAsync<ProviderRow>(new CommandDefinition(
                "SELECT " + ProviderColumns + " FROM providers WHERE kind = @kind", new
                {
                    kind = kindDb,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);

            var auth = d.Auth;
            var state = StateDb(auth.Auth);
            var checkedAt = nowMs;
            if (ShouldPreserveRuntimeExpiry(existing?.Auth_State, existing?.Auth_Checked_At, auth.Auth, allowClearExpired, nowMs,
                IsSameSignIn(existing, d.SignInStamp, auth)))
            {
                auth = new AuthProbeResult(AuthState.Expired, existing!.Auth_Method ?? auth.Method, existing.Auth_Plan ?? auth.Plan,
                    existing.Auth_Account ?? auth.Account, existing.Auth_Detail);
                state = StateDb(auth.Auth);
                checkedAt = existing.Auth_Checked_At ?? nowMs;
            }

            var otherAccount = IsOtherAccount(existing, d.Auth);
            var modelsJson = ModelsToStore(existing, d, otherAccount);
            var quotaJson = d.Quota is not null ? JsonSerializer.Serialize(d.Quota, Json) : otherAccount ? null : existing?.Quota_Json;

            await c.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO providers(kind, executable_path, version, detected_at, auth_state, auth_method, auth_plan, auth_account, auth_detail,
                                      auth_checked_at, models_json, sandbox_status, cli_file_size, cli_mtime_ms, probe_schema_version, signin_stamp,
                                      quota_json, quota_account, quota_since)
                VALUES (@kind, @path, @version, @at, @state, @method, @plan, @account, @detail, @checkedAt, @models, @sandbox, @cliFileSize, @cliMtimeMs,
                        @probeSchemaVersion, @signInStamp, @quota, @quotaAccount, @quotaSince)
                ON CONFLICT(kind) DO UPDATE SET executable_path = excluded.executable_path, version = excluded.version,
                    detected_at = excluded.detected_at, auth_state = excluded.auth_state, auth_method = excluded.auth_method,
                    auth_plan = excluded.auth_plan, auth_account = excluded.auth_account, auth_detail = excluded.auth_detail,
                    auth_checked_at = excluded.auth_checked_at, models_json = excluded.models_json, sandbox_status = excluded.sandbox_status,
                    cli_file_size = excluded.cli_file_size, cli_mtime_ms = excluded.cli_mtime_ms, probe_schema_version = excluded.probe_schema_version,
                    signin_stamp = excluded.signin_stamp, quota_json = excluded.quota_json, quota_account = excluded.quota_account,
                    quota_since = excluded.quota_since
                """, new
                {
                    kind = kindDb,
                    path = d.Path,
                    version = d.Version,
                    at = nowMs,
                    state,
                    method = auth.Method,
                    plan = auth.Plan,
                    account = auth.Account,
                    detail = auth.Detail,
                    checkedAt,
                    models = modelsJson,
                    sandbox = d.Sandbox,
                    cliFileSize,
                    cliMtimeMs,
                    probeSchemaVersion = CurrentProbeSchemaVersion,
                    signInStamp = d.SignInStamp,
                    quota = quotaJson,
                    quotaAccount = d.Auth.QuotaAccount ?? existing?.Quota_Account,
                    quotaSince = otherAccount ? nowMs : existing?.Quota_Since,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);

            var visibleChange = existing?.Detected_At is null
                || !SameAuth(existing, state, auth)
                || !string.Equals(existing.Executable_Path, d.Path, StringComparison.Ordinal)
                || !string.Equals(existing.Version, d.Version, StringComparison.Ordinal)
                || !string.Equals(existing.Models_Json, modelsJson, StringComparison.Ordinal)
                || !string.Equals(existing.Sandbox_Status, d.Sandbox, StringComparison.Ordinal)
                || !LooksSame(DeserializeQuota(existing.Quota_Json), DeserializeQuota(quotaJson));
            if (visibleChange)
            {
                await AppendChangedAsync(c, tx, kindDb, now, ct).ConfigureAwait(false);
                shouldNotify = true;
            }
        }, ct).ConfigureAwait(false);

        if (shouldNotify)
        {
            outbox.Notify();
        }
    }

    /// <summary>
    /// The reported list, or the last list this same CLI version reported to this account when it did not answer this time.
    /// </summary>
    private static string ModelsToStore(ProviderRow? existing, Detection d, bool otherAccount)
    {
        if (d.Models is not null)
        {
            return JsonSerializer.Serialize(d.Models, Json);
        }

        var stillValid = existing is not null
            && !otherAccount
            && existing.Probe_Schema_Version == CurrentProbeSchemaVersion
            && (d.Version is null || string.Equals(existing.Version, d.Version, StringComparison.Ordinal));
        return stillValid ? existing!.Models_Json : "[]";
    }

    public async Task MarkAuthConfirmedAsync(ProviderKind kind, CancellationToken ct = default)
    {
        if (kind == ProviderKind.GeminiCli)
        {
            await additional.SetSignInRequiredAsync(false).ConfigureAwait(false);
            return;
        }

        var kindDb = ProviderCatalog.Db(kind);
        string? currentState;
        await using (var readConn = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            currentState = await readConn.ExecuteScalarAsync<string?>(new CommandDefinition(
                "SELECT auth_state FROM providers WHERE kind = @kind", new
                {
                    kind = kindDb,
                }, cancellationToken: ct)).ConfigureAwait(false);
        }

        if (!string.Equals(currentState, "expired", StringComparison.Ordinal))
        {
            return;
        }

        var now = time.GetUtcNow();
        var cleared = await db.WriteAsync(async (c, tx) =>
        {
            var updated = await c.ExecuteAsync(new CommandDefinition(
                "UPDATE providers SET auth_state = 'loggedIn', auth_detail = NULL, auth_checked_at = @at WHERE kind = @kind AND auth_state = 'expired'", new
                {
                    kind = kindDb,
                    at = now.ToUnixTimeMilliseconds(),
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            if (updated == 0)
            {
                return false;
            }

            await AppendChangedAsync(c, tx, kindDb, now, ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);

        if (cleared)
        {
            outbox.Notify();
        }
    }

    public async Task MarkAuthExpiredAsync(ProviderKind kind, string detail, CancellationToken ct = default)
    {
        if (kind == ProviderKind.GeminiCli)
        {
            await additional.SetSignInRequiredAsync(true).ConfigureAwait(false);
            return;
        }

        if (kind == ProviderKind.ClaudeCode && longLived.SavedAt is null && claudeSettings.Reject())
        {
            // A refused token says nothing about the account sign-in: ask for that one, so the step can go on with it.
            log.LogInformation("The endpoint in the Claude Code settings refused its token. Using the account sign-in.");
            TriggerBackgroundReprobe(kind, allowClearExpired: true);
        }

        var kindDb = ProviderCatalog.Db(kind);
        var redacted = redactor.Redact(detail);
        var now = time.GetUtcNow();
        var newlyExpired = await db.WriteAsync(async (c, tx) =>
        {
            var previous = await c.ExecuteScalarAsync<string?>(new CommandDefinition("SELECT auth_state FROM providers WHERE kind = @kind", new
            {
                kind = kindDb,
            }, tx, cancellationToken: ct)).ConfigureAwait(false);
            await c.ExecuteAsync(new CommandDefinition(
                "UPDATE providers SET auth_state = 'expired', auth_detail = @redacted, auth_checked_at = @at WHERE kind = @kind", new
                {
                    kind = kindDb,
                    redacted,
                    at = now.ToUnixTimeMilliseconds(),
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            if (previous is null or "expired")
            {
                return false;
            }

            await AppendChangedAsync(c, tx, kindDb, now, ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);

        if (newlyExpired)
        {
            outbox.Notify();

            // The CLI may know more: signed out, or already another account.
            RunInBackground(kind, () => CheckAuthAsync(kind, _shutdown.Token));
        }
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

        // Also adds the row: the first report can come before the first look at the CLI.
        await SaveQuotaUpsertAsync(kind, quota, previous, ct).ConfigureAwait(false);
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
                throw new ProviderException("invalid_path", "That is not a valid path.");
            }

            if (!File.Exists(normalized) || !ExecutableFile.IsProgram(normalized))
            {
                throw new ProviderException("invalid_path", OperatingSystem.IsWindows() ? "Choose the provider's .exe file." : "Choose the provider's program file.");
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

    /// <summary>Only for a missing CLI. The client cannot supply an executable, package, version or command.</summary>
    public async Task OpenInstallAsync(ProviderKind kind, CancellationToken ct)
    {
        if (ProviderLocator.Find(kind) is not null || (kind != ProviderKind.GeminiCli && (await GetAsync(kind, ct).ConfigureAwait(false)).Installed))
        {
            throw new ProviderException("already_installed", "This agent is already installed.");
        }

        var npm = Infrastructure.Diagnostics.CommandProbe.Find("npm")
            ?? throw new ProviderException("missing_npm", "Install Node.js with npm and try again.");
        var version = kind == ProviderKind.GeminiCli ? Agents.GeminiCliAgent.VerifiedVersion : ProviderCatalog.VerifiedVersion(kind);
        var package = ProviderCatalog.NpmPackage(kind) + "@" + version;
        var closed = terminal.Open("Install " + ProviderCatalog.DisplayName(kind), npm,
            ["install", "--global", "--registry=https://registry.npmjs.org/", package], ct: _shutdown.Token);
        RunInBackground(kind, async () =>
        {
            await closed.ConfigureAwait(false);
            if (kind == ProviderKind.GeminiCli)
            {
                await additional.CheckAsync(_shutdown.Token).ConfigureAwait(false);
            }
            else
            {
                await RefreshAsync(kind, _shutdown.Token).ConfigureAwait(false);
            }
        });
    }

    /// <summary>D5: opens a console running the provider's official login command; KanbanShift never sees the credentials.</summary>
    public async Task OpenLoginAsync(ProviderKind kind, CancellationToken ct = default)
    {
        if (kind == ProviderKind.GeminiCli)
        {
            var login = await additional.LoginAsync(paths, ct).ConfigureAwait(false)
                ?? throw new ProviderException("not_installed", "Neither Antigravity CLI nor Gemini CLI is installed.");
            var closed = terminal.Open("Gemini login", login.Executable, login.Arguments, login.Environment, _shutdown.Token);
            RunInBackground(kind, async () =>
            {
                await closed.ConfigureAwait(false);
                await additional.SetSignInRequiredAsync(false).ConfigureAwait(false);
                await additional.CheckAsync(_shutdown.Token).ConfigureAwait(false);
            });
            return;
        }

        var status = await GetAsync(kind, ct).ConfigureAwait(false);
        if (!status.Installed || status.ExecutablePath is null)
        {
            throw new ProviderException("not_installed", $"{status.DisplayName} is not installed. {status.InstallHint}");
        }

        Task exitTask;
        if (kind == ProviderKind.ClaudeCode)
        {
            // The app offers this only when the current sign-in does not work. A long-lived one would hide the new account.
            longLived.Remove();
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

        RunInBackground(kind, async () =>
        {
            await exitTask.ConfigureAwait(false);

            // StartOrJoinProbeAsync with allowClearExpired: true awaits any probe that already began probing
            // before launching a fresh probe, ensuring the post-login check observes the updated credentials.
            await StartOrJoinProbeAsync(kind, force: true, isBackgroundStartup: true, _shutdown.Token, allowClearExpired: true).ConfigureAwait(false);
        });
    }

    /// <summary>D5: opens a console with <c>claude setup-token</c>. The user copies the token that it prints into the app.</summary>
    public async Task OpenLongLivedLoginAsync(CancellationToken ct = default)
    {
        var status = await GetAsync(ProviderKind.ClaudeCode, ct).ConfigureAwait(false);
        if (!status.Installed || status.ExecutablePath is null)
        {
            throw new ProviderException("not_installed", $"{status.DisplayName} is not installed. {status.InstallHint}");
        }

        var closed = terminal.Open("Claude Code long-lived sign-in", status.ExecutablePath, ["setup-token"], ct: _shutdown.Token);
        RunInBackground(ProviderKind.ClaudeCode, () => closed);
    }

    public async Task<ProviderStatusDto> SaveLongLivedAsync(string? token, CancellationToken ct = default)
    {
        longLived.Save(token);
        return await RefreshAsync(ProviderKind.ClaudeCode, ct).ConfigureAwait(false);
    }

    public async Task<ProviderStatusDto> RemoveLongLivedAsync(CancellationToken ct = default)
    {
        longLived.Remove();
        return await RefreshAsync(ProviderKind.ClaudeCode, ct).ConfigureAwait(false);
    }

    /// <summary>The sign-in that sessions get as variables. Null means that the CLI uses its own account sign-in.</summary>
    private IReadOnlyDictionary<string, string>? ClaudeEnvironment() => longLived.Environment ?? claudeSettings.Read()?.Environment;

    private void RunInBackground(ProviderKind kind, Func<Task> action)
    {
        var task = Task.Run(async () =>
        {
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException && _shutdown.IsCancellationRequested)
            {
                // Expected during host shutdown, also while a login console is still open.
            }
            catch (Exception ex)
            {
                log.LogWarning("Background check of {Kind} did not complete: {Type}", ProviderWireNames.ToWireName(kind), ex.GetType().Name);
            }
        }, CancellationToken.None);
        lock (_probeSync)
        {
            _backgroundTasks.Add(task);
        }

        _ = task.ContinueWith(t =>
        {
            lock (_probeSync)
            {
                _backgroundTasks.Remove(t);
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    // ---------------------------------------------------------------- CLI update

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

    public async Task<AgentModelsDto> ModelsAsync(ProviderKind kind, CancellationToken ct = default)
    {
        if (kind == ProviderKind.GeminiCli)
        {
            var gemini = (await additional.ListAsync(ct).ConfigureAwait(false)).First(c => c.Kind == kind);
            return new AgentModelsDto(kind, gemini.Name, gemini.Models ?? []);
        }

        var status = await GetAsync(kind, ct).ConfigureAwait(false);
        return new AgentModelsDto(kind, status.DisplayName, status.Models);
    }

    public async Task<ResolvedProfile> ResolveAsync(ProviderKind kind, string? profileId, CancellationToken ct = default)
    {
        if (kind == ProviderKind.GeminiCli)
        {
            return additional.Resolve(kind, profileId);
        }

        await EnsureProfilesAsync(ct).ConfigureAwait(false);
        var status = await GetAsync(kind, ct).ConfigureAwait(false);
        if (!File.Exists(status.ExecutablePath))
        {
            await StartOrJoinProbeAsync(kind, force: true, isBackgroundStartup: false, ct, allowClearExpired: false).ConfigureAwait(false);
            status = await GetAsync(kind, ct).ConfigureAwait(false);
        }

        if (status.ExecutablePath is not { } executable || !File.Exists(executable))
        {
            var detail = status.PathOverridden
                ? $"The configured {status.DisplayName} executable was not found. Update or clear its path in Settings > Providers."
                : $"{status.DisplayName} executable was not found. Check Settings > Providers or run {status.InstallHint}.";
            throw new ProviderException("not_installed", detail);
        }

        var profile = profileId is null ? status.Profiles.Single(p => p.IsDefault) : status.Profiles.FirstOrDefault(p => p.Id == profileId)
            ?? throw new ProviderException("unknown_profile", "That provider profile no longer exists.");
        string? key = null;
        if (profile.AuthMode == ProfileAuthMode.ApiKey)
        {
            key = credentials.Read(ApiKeyKind, profile.Id) ?? throw new ProviderException("missing_key", "The API key of this profile is missing. Add it again.");
            redactor.RegisterScope("provider-key:" + profile.Id, key);
        }

        var model = profile.DefaultModel ?? status.Models.FirstOrDefault(m => m.IsDefault)?.Id;
        return new ResolvedProfile(kind, executable, profile.Id, profile.AuthMode, key, model,
            kind == ProviderKind.Codex ? EnsureCodexHome() : null)
        {
            SignInEnvironment = kind == ProviderKind.ClaudeCode && profile.AuthMode == ProfileAuthMode.Subscription
                ? ClaudeEnvironment()
                : null,
        };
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
        IReadOnlyList<ModelDto> models = row is null ? [] : JsonSerializer.Deserialize<List<ModelDto>>(row.Models_Json, Json) ?? [];
        if (kind == ProviderKind.ClaudeCode && models.Count == 0 && row?.Executable_Path is not null)
        {
            models = ProviderModelCatalog.ClaudeAliases();
        }
        else if (kind == ProviderKind.ClaudeCode)
        {
            models = ModelReleases.WithAdditionalClaudeModels(row?.Version, models);
        }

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
            AgentCapabilities.WriteApprovalModes)
        {
            ModelNotice = ModelReleases.UpdateNotice(kind, row?.Version, models),
        };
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
}
