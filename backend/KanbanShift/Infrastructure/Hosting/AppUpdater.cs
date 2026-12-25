using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using KanbanShift.Cli;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Realtime;
using KanbanShift.Infrastructure.Windows;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Infrastructure.Hosting;

public enum AppUpdateState
{
    Idle,
    Checking,
    UpToDate,
    Available,
    Downloading,
    Verifying,
    Restarting,
    Error,
}

public sealed record AppUpdateStatus(
    AppUpdateState State,
    string CurrentVersion,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? LatestVersion,
    bool UpdateAvailable,
    bool CanApply,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ReleaseUrl,
    long DownloadedBytes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? TotalBytes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? ProgressPercent,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? CheckedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Error);

public sealed record AppUpdateApplyResult(bool Supported, AppUpdateStatus Status);

internal sealed class AppUpdaterOptions
{
    public bool NoBrowser { get; init; }

    public string? CurrentVersionOverride { get; init; }

    public string? ProcessPathOverride { get; init; }

    public int? ProcessIdOverride { get; init; }

    public bool? CanApplyOverride { get; init; }

    public Uri? ReleasesApiUriOverride { get; init; }

    public bool AllowLoopback { get; init; }

    public HttpMessageHandler? HttpHandler { get; init; }

    public bool? RespectEnvironmentOptOut { get; init; }

    public Func<string, string?>? EnvironmentReader { get; init; }

    public Func<string, IReadOnlyList<string>, string?, int>? StartDetachedOverride { get; init; }

    public Action? StopApplicationOverride { get; init; }

    public TimeSpan RestartFlushDelay { get; init; } = TimeSpan.FromMilliseconds(350);
}

/// <summary>
/// Checks GitHub Releases for newer builds of this platform, verifies SHA-256 checksums, stages updates under
/// <c>%LOCALAPPDATA%\KanbanShift\bin\&lt;version&gt;\kanban-shift.exe</c>, and performs a detached restart handoff.
/// </summary>
public sealed class AppUpdater : IDisposable
{
    public const string OfficialReleasesApiUrl = "https://api.github.com/repos/Dattrong0512/kanban-shift/releases/latest";

    private const int MaxRedirects = 5;
    private const int MaxChecksumFileBytes = 64 * 1024;
    private const long MaxBinaryBytes = 300L * 1024 * 1024;
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ProgressThrottleInterval = TimeSpan.FromMilliseconds(250);

    private static readonly HashSet<string> AllowedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "api.github.com",
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
    };

    private readonly AppPaths _paths;
    private readonly TimeProvider _time;
    private readonly RealtimeBatcher _batcher;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<AppUpdater> _logger;
    private readonly AppUpdaterOptions _options;
    private readonly HttpClient _http;
    private readonly Uri _releasesApiUri;
    private readonly string _currentVersion;
    private readonly string? _currentProcessPath;
    private readonly bool _canApply;
    private readonly bool _allowLoopback;
    private readonly bool _respectEnvOptOut;
    private readonly Func<string, string?> _envReader;
    private readonly Func<string, IReadOnlyList<string>, string?, int> _startDetached;
    private readonly Action _stopApplication;
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _checkLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();

    private AppUpdateStatus _status;
    private DateTimeOffset? _lastCheckedAt;
    private bool _applyInProgress;
    private Task? _applyTask;
    private int _disposed;

    internal AppUpdater(
        AppPaths paths,
        TimeProvider time,
        RealtimeBatcher batcher,
        IHostApplicationLifetime lifetime,
        ILogger<AppUpdater> logger,
        AppUpdaterOptions? options = null)
    {
        _paths = paths;
        _time = time;
        _batcher = batcher;
        _lifetime = lifetime;
        _logger = logger;
        _options = options ?? new AppUpdaterOptions();

        _currentVersion = string.IsNullOrWhiteSpace(_options.CurrentVersionOverride)
            ? AppInfo.Version
            : _options.CurrentVersionOverride;
        _currentProcessPath = _options.ProcessPathOverride ?? Environment.ProcessPath;
        _canApply = _options.CanApplyOverride ?? CanApplyForProcessPath(_currentProcessPath);
        _allowLoopback = _options.AllowLoopback;
        _releasesApiUri = _options.ReleasesApiUriOverride ?? new Uri(OfficialReleasesApiUrl);
        _respectEnvOptOut = _options.RespectEnvironmentOptOut ?? (_options.HttpHandler is null);
        _envReader = _options.EnvironmentReader ?? Environment.GetEnvironmentVariable;
        _startDetached = _options.StartDetachedOverride ?? DetachedProcessLauncher.StartDetached;
        _stopApplication = _options.StopApplicationOverride ?? (() => _lifetime.StopApplication());

        if (_options.HttpHandler is not null)
        {
            _http = new HttpClient(_options.HttpHandler, disposeHandler: false)
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
            };
            _http = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
        }

        _status = new AppUpdateStatus(
            State: AppUpdateState.Idle,
            CurrentVersion: _currentVersion,
            LatestVersion: null,
            UpdateAvailable: false,
            CanApply: _canApply,
            ReleaseUrl: null,
            DownloadedBytes: 0,
            TotalBytes: null,
            ProgressPercent: null,
            CheckedAt: null,
            Error: null);
    }

    internal Task? ActiveApplyTask
    {
        get
        {
            lock (_lock)
            {
                return _applyTask;
            }
        }
    }

    public AppUpdateStatus Snapshot()
    {
        lock (_lock)
        {
            return _status;
        }
    }

    public async Task<AppUpdateStatus> CheckAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_applyInProgress)
            {
                return _status;
            }

            if (!forceRefresh)
            {
                if (_respectEnvOptOut && IsUpdateCheckDisabled(_envReader))
                {
                    return _status;
                }

                if (_lastCheckedAt is { } checkedAt && (_time.GetUtcNow() - checkedAt) < CacheDuration)
                {
                    return _status;
                }
            }
        }

        await _checkLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_lock)
            {
                if (_applyInProgress)
                {
                    return _status;
                }

                if (!forceRefresh)
                {
                    if (_respectEnvOptOut && IsUpdateCheckDisabled(_envReader))
                    {
                        return _status;
                    }

                    if (_lastCheckedAt is { } checkedAt && (_time.GetUtcNow() - checkedAt) < CacheDuration)
                    {
                        return _status;
                    }
                }
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
            try
            {
                var release = await FetchReleaseMetadataAsync(linked.Token).ConfigureAwait(false);
                var now = _time.GetUtcNow();
                var nowMs = now.ToUnixTimeMilliseconds();

                if (release is null)
                {
                    return UpdateCheckStatus(
                        AppUpdateState.UpToDate,
                        latestVersion: null,
                        updateAvailable: false,
                        releaseUrl: null,
                        checkedAt: now,
                        checkedAtMs: nowMs,
                        error: null);
                }

                if (!SemVer.TryParse(_currentVersion, out var current))
                {
                    return UpdateCheckStatus(
                        AppUpdateState.Error,
                        latestVersion: release.LatestVersion.ToString(),
                        updateAvailable: false,
                        releaseUrl: release.ReleaseUrl,
                        checkedAt: now,
                        checkedAtMs: nowMs,
                        error: $"Current version '{_currentVersion}' could not be parsed.");
                }

                var updateAvailable = release.LatestVersion > current;
                return UpdateCheckStatus(
                    updateAvailable ? AppUpdateState.Available : AppUpdateState.UpToDate,
                    latestVersion: release.LatestVersion.ToString(),
                    updateAvailable: updateAvailable,
                    releaseUrl: release.ReleaseUrl,
                    checkedAt: now,
                    checkedAtMs: nowMs,
                    error: null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Update check could not complete.");
                var now = _time.GetUtcNow();
                var message = DescribeCheckError(ex);
                return UpdateCheckStatus(
                    AppUpdateState.Error,
                    latestVersion: null,
                    updateAvailable: false,
                    releaseUrl: null,
                    checkedAt: now,
                    checkedAtMs: now.ToUnixTimeMilliseconds(),
                    error: message);
            }
        }
        finally
        {
            _checkLock.Release();
        }
    }

    public Task<AppUpdateApplyResult> StartApplyAsync()
    {
        AppUpdateStatus snapshot;
        var shouldStart = false;

        lock (_lock)
        {
            if (!_canApply)
            {
                return Task.FromResult(new AppUpdateApplyResult(Supported: false, _status));
            }

            if (_applyInProgress
                || _status.State is AppUpdateState.Downloading or AppUpdateState.Verifying or AppUpdateState.Restarting)
            {
                return Task.FromResult(new AppUpdateApplyResult(Supported: true, _status));
            }

            _applyInProgress = true;
            _status = _status with
            {
                State = AppUpdateState.Checking,
                DownloadedBytes = 0,
                TotalBytes = null,
                ProgressPercent = null,
                Error = null,
            };
            snapshot = _status;
            shouldStart = true;
        }

        if (shouldStart)
        {
            Broadcast(snapshot);
            var task = Task.Run(() => RunApplyBackgroundAsync(_disposeCts.Token));
            lock (_lock)
            {
                _applyTask = task;
            }
        }

        return Task.FromResult(new AppUpdateApplyResult(Supported: true, snapshot));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _disposeCts.Cancel();
        _disposeCts.Dispose();
        _http.Dispose();
        _checkLock.Dispose();
    }

    internal static bool CanApplyForProcessPath(string? processPath)
    {
        if (string.IsNullOrWhiteSpace(processPath))
        {
            return false;
        }

        var fileName = Path.GetFileName(processPath);
        return fileName.StartsWith("kanban-shift", StringComparison.OrdinalIgnoreCase)
               && fileName.EndsWith(OperatingSystem.IsWindows() ? ".exe" : "", StringComparison.OrdinalIgnoreCase);
    }

    internal static IReadOnlyList<string> BuildHandoffArguments(
        int currentPid,
        string? currentProcessPath,
        string binRoot,
        bool noBrowser)
    {
        var args = new List<string>(5)
        {
            "--wait-pid",
            currentPid.ToString(CultureInfo.InvariantCulture),
        };

        if (noBrowser)
        {
            args.Add("--no-browser");
        }

        if (ShouldReplaceCurrentExecutable(currentProcessPath, binRoot, out var fullCurrentPath))
        {
            args.Add("--replace-exe");
            args.Add(fullCurrentPath);
        }

        return args;
    }

    internal static bool ShouldReplaceCurrentExecutable(string? currentProcessPath, string binRoot, out string fullCurrentPath)
    {
        fullCurrentPath = string.Empty;
        if (string.IsNullOrWhiteSpace(currentProcessPath) || !Path.IsPathFullyQualified(currentProcessPath))
        {
            return false;
        }

        var fullExe = Path.GetFullPath(currentProcessPath);
        if (!string.Equals(Path.GetFileName(fullExe), AppInfo.ExecutableName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (IsInsideDirectory(fullExe, binRoot))
        {
            return false;
        }

        fullCurrentPath = fullExe;
        return true;
    }

    internal static bool IsValidReplaceTarget(string? replaceTarget, string? currentProcessPath, out string fullTarget, out string parentDir)
    {
        fullTarget = string.Empty;
        parentDir = string.Empty;

        if (string.IsNullOrWhiteSpace(replaceTarget)
            || string.IsNullOrWhiteSpace(currentProcessPath)
            || !Path.IsPathFullyQualified(replaceTarget)
            || !Path.IsPathFullyQualified(currentProcessPath))
        {
            return false;
        }

        string resolvedTarget;
        string resolvedCurrent;
        try
        {
            resolvedTarget = Path.GetFullPath(replaceTarget);
            resolvedCurrent = Path.GetFullPath(currentProcessPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (!string.Equals(Path.GetFileName(resolvedTarget), AppInfo.ExecutableName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(resolvedTarget, resolvedCurrent, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var dir = Path.GetDirectoryName(resolvedTarget);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return false;
        }

        fullTarget = resolvedTarget;
        parentDir = dir;
        return true;
    }

    internal static void ValidateUrl(Uri uri, bool allowLoopback)
    {
        if (!uri.IsAbsoluteUri)
        {
            throw new InvalidOperationException("Update URL must be an absolute URI.");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new InvalidOperationException($"Refusing update URL with embedded credentials for host '{uri.Host}'.");
        }

        if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && uri.IsDefaultPort
            && AllowedHosts.Contains(uri.Host))
        {
            return;
        }

        if (allowLoopback
            && (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            && uri.IsLoopback)
        {
            return;
        }

        throw new InvalidOperationException($"Refusing to contact disallowed update host '{uri.Scheme}://{uri.Host}'.");
    }

    internal static bool TryParseChecksumForAsset(string sumsContent, string assetName, out string sha256)
    {
        sha256 = string.Empty;
        string? found = null;

        using var reader = new StringReader(sumsContent);
        while (reader.ReadLine() is { } rawLine)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var separator = line.IndexOfAny([' ', '\t']);
            if (separator != 64)
            {
                continue;
            }

            var hashCandidate = line[..64];
            if (!IsHex64(hashCandidate))
            {
                continue;
            }

            var namePart = line[separator..].TrimStart(' ', '\t');
            if (namePart.StartsWith('*'))
            {
                namePart = namePart[1..];
            }

            if (namePart.StartsWith("./", StringComparison.Ordinal))
            {
                namePart = namePart[2..];
            }

            if (!string.Equals(namePart, assetName, StringComparison.Ordinal))
            {
                continue;
            }

            var normalized = hashCandidate.ToLowerInvariant();
            if (found is not null && !string.Equals(found, normalized, StringComparison.Ordinal))
            {
                return false;
            }

            found = normalized;
        }

        if (found is null)
        {
            return false;
        }

        sha256 = found;
        return true;
    }

    private async Task RunApplyBackgroundAsync(CancellationToken ct)
    {
        try
        {
            if (!SemVer.TryParse(_currentVersion, out var current))
            {
                throw new InvalidOperationException($"Current version '{_currentVersion}' could not be parsed.");
            }

            var release = await FetchReleaseMetadataAsync(ct).ConfigureAwait(false);
            var now = _time.GetUtcNow();
            var nowMs = now.ToUnixTimeMilliseconds();

            if (release is null)
            {
                SetApplyStatusAndBroadcast(
                    AppUpdateState.UpToDate,
                    latestVersion: null,
                    updateAvailable: false,
                    releaseUrl: null,
                    downloadedBytes: 0,
                    totalBytes: null,
                    progressPercent: null,
                    checkedAt: now,
                    checkedAtMs: nowMs,
                    error: null);
                return;
            }

            if (current >= release.LatestVersion)
            {
                SetApplyStatusAndBroadcast(
                    AppUpdateState.UpToDate,
                    latestVersion: release.LatestVersion.ToString(),
                    updateAvailable: false,
                    releaseUrl: release.ReleaseUrl,
                    downloadedBytes: 0,
                    totalBytes: null,
                    progressPercent: null,
                    checkedAt: now,
                    checkedAtMs: nowMs,
                    error: null);
                return;
            }

            var latestString = release.LatestVersion.ToString();
            if (release.ExeAssetUrl is null)
            {
                throw new InvalidOperationException($"Release v{latestString} is missing required asset '{release.ExpectedExeAssetName}'.");
            }

            if (release.ChecksumsAssetUrl is null)
            {
                throw new InvalidOperationException($"Release v{latestString} is missing required asset 'SHA256SUMS.txt'.");
            }

            ValidateUrl(release.ExeAssetUrl, _allowLoopback);
            ValidateUrl(release.ChecksumsAssetUrl, _allowLoopback);

            SetApplyStatusAndBroadcast(
                AppUpdateState.Downloading,
                latestVersion: latestString,
                updateAvailable: true,
                releaseUrl: release.ReleaseUrl,
                downloadedBytes: 0,
                totalBytes: null,
                progressPercent: 0,
                checkedAt: now,
                checkedAtMs: nowMs,
                error: null);

            var expectedSha256 = await FetchExpectedChecksumAsync(release.ChecksumsAssetUrl, release.ExpectedExeAssetName, ct).ConfigureAwait(false);

            var versionDir = Path.Combine(_paths.Bin, latestString);
            Directory.CreateDirectory(versionDir);
            var targetExe = Path.Combine(versionDir, AppInfo.ExecutableName);

            long finalBytes = 0;
            var reusedCache = false;
            if (File.Exists(targetExe))
            {
                var existingLength = new FileInfo(targetExe).Length;
                SetApplyStatusAndBroadcast(
                    AppUpdateState.Verifying,
                    latestVersion: latestString,
                    updateAvailable: true,
                    releaseUrl: release.ReleaseUrl,
                    downloadedBytes: existingLength,
                    totalBytes: existingLength,
                    progressPercent: 100,
                    checkedAt: now,
                    checkedAtMs: nowMs,
                    error: null);

                var existingHash = await ComputeFileSha256Async(targetExe, ct).ConfigureAwait(false);
                if (string.Equals(existingHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    finalBytes = existingLength;
                    reusedCache = true;
                }
            }

            if (!reusedCache)
            {
                var tempPath = $"{targetExe}.{Environment.ProcessId}.{Guid.NewGuid():N}.download";
                try
                {
                    var (downloadedBytes, totalBytes, actualHash) = await DownloadAndHashAsync(
                        release.ExeAssetUrl,
                        tempPath,
                        latestString,
                        release.ReleaseUrl,
                        now,
                        nowMs,
                        ct).ConfigureAwait(false);

                    SetApplyStatusAndBroadcast(
                        AppUpdateState.Verifying,
                        latestVersion: latestString,
                        updateAvailable: true,
                        releaseUrl: release.ReleaseUrl,
                        downloadedBytes: downloadedBytes,
                        totalBytes: totalBytes ?? downloadedBytes,
                        progressPercent: 100,
                        checkedAt: now,
                        checkedAtMs: nowMs,
                        error: null);

                    if (!string.Equals(actualHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException($"SHA-256 verification failed for '{release.ExpectedExeAssetName}'.");
                    }

                    File.Move(tempPath, targetExe, overwrite: true);
                    finalBytes = downloadedBytes;
                }
                catch
                {
                    TryDeleteFile(tempPath);
                    throw;
                }
            }

            var currentPid = _options.ProcessIdOverride ?? Environment.ProcessId;
            var handoffArgs = BuildHandoffArguments(currentPid, _currentProcessPath, _paths.Bin, _options.NoBrowser);
            _startDetached(targetExe, handoffArgs, versionDir);

            SetApplyStatusAndBroadcast(
                AppUpdateState.Restarting,
                latestVersion: latestString,
                updateAvailable: true,
                releaseUrl: release.ReleaseUrl,
                downloadedBytes: finalBytes,
                totalBytes: finalBytes,
                progressPercent: 100,
                checkedAt: now,
                checkedAtMs: nowMs,
                error: null);

            if (_options.RestartFlushDelay > TimeSpan.Zero)
            {
                await Task.Delay(_options.RestartFlushDelay, ct).ConfigureAwait(false);
            }

            _stopApplication();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Host is shutting down.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "In-app self-update failed.");
            AppUpdateStatus errorSnapshot;
            lock (_lock)
            {
                _status = _status with
                {
                    State = AppUpdateState.Error,
                    Error = DescribeApplyError(ex),
                };
                errorSnapshot = _status;
            }

            Broadcast(errorSnapshot);
        }
        finally
        {
            lock (_lock)
            {
                if (_status.State != AppUpdateState.Restarting)
                {
                    _applyInProgress = false;
                }
            }
        }
    }

    private async Task<ReleaseMetadata?> FetchReleaseMetadataAsync(CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(MetadataTimeout);

        using var response = await SendWithValidatedRedirectsAsync(
            _releasesApiUri,
            isGithubApi: true,
            HttpCompletionOption.ResponseContentRead,
            timeoutCts.Token).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            throw new HttpRequestException(
                "GitHub Releases API rate limit exceeded.",
                inner: null,
                statusCode: response.StatusCode);
        }

        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        var tagName = root.TryGetProperty("tag_name", out var tagProp) && tagProp.ValueKind == JsonValueKind.String
            ? tagProp.GetString()
            : null;
        if (!SemVer.TryParse(tagName, out var latest))
        {
            throw new InvalidOperationException($"Release tag '{tagName ?? "missing"}' is not a valid SemVer version.");
        }

        var releaseUrl = ResolveSafeReleaseUrl(
            root.TryGetProperty("html_url", out var htmlProp) && htmlProp.ValueKind == JsonValueKind.String
                ? htmlProp.GetString()
                : null,
            tagName!,
            _allowLoopback);

        var expectedExeAssetName = AppInfo.ReleaseAsset(latest.ToString());
        Uri? exeAssetUrl = null;
        Uri? checksumsAssetUrl = null;

        if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsProp.EnumerateArray())
            {
                if (!asset.TryGetProperty("name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                if (!asset.TryGetProperty("browser_download_url", out var urlProp) || urlProp.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var assetName = nameProp.GetString();
                var rawUrl = urlProp.GetString();
                if (string.IsNullOrWhiteSpace(assetName) || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var assetUri))
                {
                    continue;
                }

                if (string.Equals(assetName, expectedExeAssetName, StringComparison.Ordinal))
                {
                    exeAssetUrl = assetUri;
                }
                else if (string.Equals(assetName, "SHA256SUMS.txt", StringComparison.Ordinal))
                {
                    checksumsAssetUrl = assetUri;
                }
            }
        }

        return new ReleaseMetadata(latest, expectedExeAssetName, releaseUrl, exeAssetUrl, checksumsAssetUrl);
    }

    private async Task<string> FetchExpectedChecksumAsync(Uri checksumsUrl, string expectedExeAssetName, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(MetadataTimeout);

        using var response = await SendWithValidatedRedirectsAsync(
            checksumsUrl,
            isGithubApi: false,
            HttpCompletionOption.ResponseHeadersRead,
            timeoutCts.Token).ConfigureAwait(false);

        response.EnsureSuccessStatusCode();

        if (response.Content.Headers.ContentLength is > MaxChecksumFileBytes)
        {
            throw new InvalidOperationException("SHA256SUMS.txt exceeds the 64 KiB safety limit.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = new byte[4096];
        var totalRead = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, timeoutCts.Token).ConfigureAwait(false)) > 0)
        {
            totalRead += read;
            if (totalRead > MaxChecksumFileBytes)
            {
                throw new InvalidOperationException("SHA256SUMS.txt exceeds the 64 KiB safety limit.");
            }

            memory.Write(buffer, 0, read);
        }

        var text = Encoding.UTF8.GetString(memory.ToArray());
        if (!TryParseChecksumForAsset(text, expectedExeAssetName, out var sha256))
        {
            throw new InvalidOperationException($"SHA256SUMS.txt does not contain a valid SHA-256 entry for '{expectedExeAssetName}'.");
        }

        return sha256;
    }

    private async Task<(long DownloadedBytes, long? TotalBytes, string Sha256)> DownloadAndHashAsync(
        Uri exeUrl,
        string tempPath,
        string latestVersion,
        string releaseUrl,
        DateTimeOffset checkedAt,
        long checkedAtMs,
        CancellationToken ct)
    {
        using var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        downloadCts.CancelAfter(DownloadTimeout);

        using var response = await SendWithValidatedRedirectsAsync(
            exeUrl,
            isGithubApi: false,
            HttpCompletionOption.ResponseHeadersRead,
            downloadCts.Token).ConfigureAwait(false);

        response.EnsureSuccessStatusCode();

        var totalBytes = response.Content.Headers.ContentLength;
        if (totalBytes is > MaxBinaryBytes)
        {
            throw new InvalidOperationException("Update binary exceeds the 300 MB safety limit.");
        }

        await using var contentStream = await response.Content.ReadAsStreamAsync(downloadCts.Token).ConfigureAwait(false);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        long downloadedBytes = 0;
        var lastEmitPercent = -1;
        var lastEmitAt = DateTimeOffset.MinValue;

        await using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true))
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await contentStream.ReadAsync(buffer, downloadCts.Token).ConfigureAwait(false)) > 0)
            {
                downloadedBytes += read;
                if (downloadedBytes > MaxBinaryBytes)
                {
                    throw new InvalidOperationException("Update binary exceeds the 300 MB safety limit.");
                }

                hash.AppendData(buffer.AsSpan(0, read));
                await fileStream.WriteAsync(buffer.AsMemory(0, read), downloadCts.Token).ConfigureAwait(false);

                int? percent = totalBytes is > 0
                    ? (int)Math.Clamp(downloadedBytes * 100L / totalBytes.Value, 0, 100)
                    : null;

                var now = _time.GetUtcNow();
                var percentStep = percent.HasValue
                                  && (lastEmitPercent < 0 || percent.Value - lastEmitPercent >= 2 || percent.Value == 100);
                var timeStep = (now - lastEmitAt) >= ProgressThrottleInterval;

                if (percentStep || timeStep)
                {
                    if (percent.HasValue)
                    {
                        lastEmitPercent = percent.Value;
                    }

                    lastEmitAt = now;
                    SetApplyStatusAndBroadcast(
                        AppUpdateState.Downloading,
                        latestVersion: latestVersion,
                        updateAvailable: true,
                        releaseUrl: releaseUrl,
                        downloadedBytes: downloadedBytes,
                        totalBytes: totalBytes,
                        progressPercent: percent,
                        checkedAt: checkedAt,
                        checkedAtMs: checkedAtMs,
                        error: null);
                }
            }

            await fileStream.FlushAsync(downloadCts.Token).ConfigureAwait(false);
        }

        if (downloadedBytes == 0)
        {
            throw new InvalidOperationException("Downloaded update binary is empty.");
        }

        var actualHash = Convert.ToHexStringLower(hash.GetHashAndReset());
        return (downloadedBytes, totalBytes, actualHash);
    }

    private async Task<HttpResponseMessage> SendWithValidatedRedirectsAsync(
        Uri initialUri,
        bool isGithubApi,
        HttpCompletionOption completionOption,
        CancellationToken ct)
    {
        var currentUri = initialUri;
        ValidateUrl(currentUri, _allowLoopback);

        var agentVersion = SanitizeUserAgentVersion(_currentVersion);
        for (var redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("kanban-shift", agentVersion));
            if (isGithubApi && redirects == 0)
            {
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
            }

            var response = await _http.SendAsync(request, completionOption, ct).ConfigureAwait(false);
            if (!IsRedirectStatus(response.StatusCode))
            {
                return response;
            }

            var location = response.Headers.Location;
            response.Dispose();

            if (location is null)
            {
                throw new InvalidOperationException("Update server returned a redirect without a Location header.");
            }

            if (redirects >= MaxRedirects)
            {
                throw new InvalidOperationException("Too many redirects while contacting update server.");
            }

            var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
            ValidateUrl(nextUri, _allowLoopback);
            currentUri = nextUri;
        }
    }

    private AppUpdateStatus UpdateCheckStatus(
        AppUpdateState state,
        string? latestVersion,
        bool updateAvailable,
        string? releaseUrl,
        DateTimeOffset checkedAt,
        long checkedAtMs,
        string? error)
    {
        lock (_lock)
        {
            if (_applyInProgress)
            {
                return _status;
            }

            _lastCheckedAt = checkedAt;
            _status = new AppUpdateStatus(
                State: state,
                CurrentVersion: _currentVersion,
                LatestVersion: latestVersion,
                UpdateAvailable: updateAvailable,
                CanApply: _canApply,
                ReleaseUrl: releaseUrl,
                DownloadedBytes: 0,
                TotalBytes: null,
                ProgressPercent: null,
                CheckedAt: checkedAtMs,
                Error: error);
            return _status;
        }
    }

    private void SetApplyStatusAndBroadcast(
        AppUpdateState state,
        string? latestVersion,
        bool updateAvailable,
        string? releaseUrl,
        long downloadedBytes,
        long? totalBytes,
        int? progressPercent,
        DateTimeOffset checkedAt,
        long checkedAtMs,
        string? error)
    {
        AppUpdateStatus snapshot;
        lock (_lock)
        {
            _lastCheckedAt = checkedAt;
            _status = new AppUpdateStatus(
                State: state,
                CurrentVersion: _currentVersion,
                LatestVersion: latestVersion,
                UpdateAvailable: updateAvailable,
                CanApply: _canApply,
                ReleaseUrl: releaseUrl,
                DownloadedBytes: downloadedBytes,
                TotalBytes: totalBytes,
                ProgressPercent: progressPercent,
                CheckedAt: checkedAtMs,
                Error: error);
            snapshot = _status;
        }

        Broadcast(snapshot);
    }

    private void Broadcast(AppUpdateStatus status)
    {
        _batcher.Enqueue(EventEnvelope.Create("AppUpdateChanged", status, at: _time.GetUtcNow()));
    }

    private static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken ct)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);
        var digest = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(digest);
    }

    private static bool IsRedirectStatus(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static bool IsUpdateCheckDisabled(Func<string, string?> envReader) =>
        IsTruthy(envReader("CI")) || IsTruthy(envReader("KANBANSHIFT_NO_UPDATE_CHECK"));

    private static bool IsTruthy(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        return !string.Equals(trimmed, "0", StringComparison.OrdinalIgnoreCase)
               && !string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsInsideDirectory(string filePath, string directoryPath)
    {
        var fullFile = Path.GetFullPath(filePath);
        var fullDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath)) + Path.DirectorySeparatorChar;
        return fullFile.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHex64(ReadOnlySpan<char> value)
    {
        if (value.Length != 64)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    private static string ResolveSafeReleaseUrl(string? rawHtmlUrl, string tagName, bool allowLoopback)
    {
        if (!string.IsNullOrWhiteSpace(rawHtmlUrl) && Uri.TryCreate(rawHtmlUrl, UriKind.Absolute, out var parsed))
        {
            if (string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                && parsed.IsDefaultPort
                && string.Equals(parsed.Host, "github.com", StringComparison.OrdinalIgnoreCase))
            {
                return parsed.ToString();
            }

            if (allowLoopback && parsed.IsLoopback)
            {
                return parsed.ToString();
            }
        }

        return $"https://github.com/Dattrong0512/kanban-shift/releases/tag/{Uri.EscapeDataString(tagName)}";
    }

    private static string SanitizeUserAgentVersion(string version)
    {
        var sb = new StringBuilder(version.Length);
        foreach (var c in version)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
            {
                sb.Append(c);
            }
        }

        return sb.Length > 0 ? sb.ToString() : "0.0.0";
    }

    private static string DescribeCheckError(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests } =>
            "GitHub Releases rate limit reached. Try again later.",
        OperationCanceledException =>
            "Update check timed out. Check your connection and try again.",
        HttpRequestException =>
            "Could not reach GitHub Releases. Check your connection and try again.",
        JsonException =>
            "Received invalid release metadata from GitHub Releases.",
        _ => ex.Message,
    };

    private static string DescribeApplyError(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests } =>
            "GitHub Releases rate limit reached. Try again later.",
        OperationCanceledException =>
            "Update download timed out. Try again.",
        HttpRequestException =>
            "Could not download the update from GitHub Releases. Check your connection and try again.",
        _ => ex.Message,
    };

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of temp file.
        }
    }

    private sealed record ReleaseMetadata(
        SemVer LatestVersion,
        string ExpectedExeAssetName,
        string ReleaseUrl,
        Uri? ExeAssetUrl,
        Uri? ChecksumsAssetUrl);
}
