using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Windows;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

public class AppUpdaterTests
{
    private static readonly string Asset090 = AppInfo.ReleaseAsset("0.9.0");
    private static readonly string PortableExe = Path.Combine(Path.GetTempPath(), "Portable", AppInfo.ExecutableName);
    private const string HelperModeEnv = "KS_TEST_BREAKAWAY_MODE";
    private const string HelperOutFileEnv = "KS_TEST_BREAKAWAY_OUTFILE";

    [Fact]
    public async Task Check_reports_available_and_up_to_date_using_semver()
    {
        var payload = ReleaseJson("v0.9.0");
        using var handler = new DelegateHttpHandler(_ => JsonResponse(payload));

        await using var f = await HostFixture.StartAsync(s => s.AddSingleton(new AppUpdaterOptions
        {
            CurrentVersionOverride = "0.8.1",
            ProcessPathOverride = PortableExe,
            HttpHandler = handler,
        }));

        var (cookie, _) = await f.LoginAsync();
        var body = await GetUpdateAsync(f, cookie, "/api/system/update");
        Assert.Equal("available", body.GetProperty("state").GetString());
        Assert.Equal("0.8.1", body.GetProperty("currentVersion").GetString());
        Assert.Equal("0.9.0", body.GetProperty("latestVersion").GetString());
        Assert.True(body.GetProperty("updateAvailable").GetBoolean());
        Assert.True(body.GetProperty("canApply").GetBoolean());
        Assert.Equal("https://github.com/Dattrong0512/kanban-shift/releases/tag/v0.9.0", body.GetProperty("releaseUrl").GetString());
        Assert.True(body.GetProperty("checkedAt").GetInt64() > 0);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("error").ValueKind);

        payload = ReleaseJson("v0.8.1");
        var same = await GetUpdateAsync(f, cookie, "/api/system/update?refresh=1");
        Assert.Equal("upToDate", same.GetProperty("state").GetString());
        Assert.False(same.GetProperty("updateAvailable").GetBoolean());
        Assert.Equal("0.8.1", same.GetProperty("latestVersion").GetString());

        payload = ReleaseJson("v0.8.0");
        var older = await GetUpdateAsync(f, cookie, "/api/system/update?refresh=1");
        Assert.Equal("upToDate", older.GetProperty("state").GetString());
        Assert.False(older.GetProperty("updateAvailable").GetBoolean());
    }

    [Fact]
    public async Task Check_handles_no_releases_offline_and_rate_limit_gracefully_with_200_ok()
    {
        var mode = "notfound";
        using var handler = new DelegateHttpHandler(_ => mode switch
        {
            "notfound" => new HttpResponseMessage(HttpStatusCode.NotFound),
            "offline" => throw new HttpRequestException("Network is unreachable"),
            "ratelimit" => new HttpResponseMessage(HttpStatusCode.Forbidden),
            _ => throw new InvalidOperationException(),
        });

        await using var f = await HostFixture.StartAsync(s => s.AddSingleton(new AppUpdaterOptions
        {
            CurrentVersionOverride = "0.8.1",
            ProcessPathOverride = PortableExe,
            HttpHandler = handler,
        }));

        var (cookie, _) = await f.LoginAsync();

        var notFound = await GetUpdateAsync(f, cookie, "/api/system/update");
        Assert.Equal("upToDate", notFound.GetProperty("state").GetString());
        Assert.False(notFound.GetProperty("updateAvailable").GetBoolean());
        Assert.Equal(JsonValueKind.Null, notFound.GetProperty("latestVersion").ValueKind);
        Assert.Equal(JsonValueKind.Null, notFound.GetProperty("error").ValueKind);

        mode = "offline";
        var offline = await GetUpdateAsync(f, cookie, "/api/system/update?refresh=1");
        Assert.Equal("error", offline.GetProperty("state").GetString());
        Assert.False(offline.GetProperty("updateAvailable").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(offline.GetProperty("error").GetString()));

        mode = "ratelimit";
        var rateLimited = await GetUpdateAsync(f, cookie, "/api/system/update?refresh=1");
        Assert.Equal("error", rateLimited.GetProperty("state").GetString());
        Assert.Contains("rate limit", rateLimited.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Check_caches_for_15_minutes_and_refresh_bypasses_cache()
    {
        var requests = 0;
        using var handler = new DelegateHttpHandler(_ =>
        {
            Interlocked.Increment(ref requests);
            return JsonResponse(ReleaseJson("v0.9.0"));
        });

        await using var f = await HostFixture.StartAsync(s => s.AddSingleton(new AppUpdaterOptions
        {
            CurrentVersionOverride = "0.8.1",
            ProcessPathOverride = PortableExe,
            HttpHandler = handler,
        }));

        var (cookie, _) = await f.LoginAsync();

        await GetUpdateAsync(f, cookie, "/api/system/update");
        Assert.Equal(1, requests);

        await GetUpdateAsync(f, cookie, "/api/system/update");
        Assert.Equal(1, requests);

        await GetUpdateAsync(f, cookie, "/api/system/update?refresh=1");
        Assert.Equal(2, requests);

        await GetUpdateAsync(f, cookie, "/api/system/update?refresh=true");
        Assert.Equal(3, requests);

        f.Time.Advance(TimeSpan.FromMinutes(14));
        await GetUpdateAsync(f, cookie, "/api/system/update");
        Assert.Equal(3, requests);

        f.Time.Advance(TimeSpan.FromMinutes(2));
        await GetUpdateAsync(f, cookie, "/api/system/update");
        Assert.Equal(4, requests);
    }

    [Theory]
    [InlineData("CI", "true")]
    [InlineData("KANBANSHIFT_NO_UPDATE_CHECK", "1")]
    public async Task Check_skips_network_when_ci_or_opt_out_env_is_set_unless_forced(string envKey, string envValue)
    {
        var requests = 0;
        using var handler = new DelegateHttpHandler(_ =>
        {
            Interlocked.Increment(ref requests);
            return JsonResponse(ReleaseJson("v0.9.0"));
        });

        await using var f = await HostFixture.StartAsync(s => s.AddSingleton(new AppUpdaterOptions
        {
            CurrentVersionOverride = "0.8.1",
            ProcessPathOverride = PortableExe,
            HttpHandler = handler,
            RespectEnvironmentOptOut = true,
            EnvironmentReader = key => string.Equals(key, envKey, StringComparison.OrdinalIgnoreCase) ? envValue : null,
        }));

        var (cookie, _) = await f.LoginAsync();

        var idle = await GetUpdateAsync(f, cookie, "/api/system/update");
        Assert.Equal("idle", idle.GetProperty("state").GetString());
        Assert.Equal(0, requests);

        var forced = await GetUpdateAsync(f, cookie, "/api/system/update?refresh=1");
        Assert.Equal("available", forced.GetProperty("state").GetString());
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task Apply_happy_path_verifies_sha256_stages_binary_broadcasts_events_and_triggers_shutdown()
    {
        using var portableDir = new TempDir();
        var portableExe = Path.Combine(portableDir.Path, AppInfo.ExecutableName);
        var fakeExeBytes = CreatePayload(256 * 1024);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(fakeExeBytes));
        var exeAssetName = Asset090;
        var githubExeUrl = $"https://github.com/Dattrong0512/kanban-shift/releases/download/v0.9.0/{exeAssetName}";
        var objectsExeUrl = $"https://objects.githubusercontent.com/github-production-release-asset/{exeAssetName}";
        var sumsUrl = "https://github.com/Dattrong0512/kanban-shift/releases/download/v0.9.0/SHA256SUMS.txt";

        var requestedUris = new List<string>();
        using var handler = new DelegateHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            lock (requestedUris)
            {
                requestedUris.Add(url);
            }

            if (url == AppUpdater.OfficialReleasesApiUrl)
            {
                return JsonResponse(ReleaseJson("v0.9.0", githubExeUrl, sumsUrl));
            }

            if (url == sumsUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{sha256}  {exeAssetName}\n", Encoding.UTF8, "text/plain"),
                };
            }

            if (url == githubExeUrl)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri(objectsExeUrl);
                return redirect;
            }

            if (url == objectsExeUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(fakeExeBytes),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        string? launchedExe = null;
        IReadOnlyList<string>? launchedArgs = null;
        string? launchedCwd = null;
        var stopCalled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var f = await HostFixture.StartAsync(s => s.AddSingleton(new AppUpdaterOptions
        {
            CurrentVersionOverride = "0.8.1",
            ProcessPathOverride = portableExe,
            ProcessIdOverride = 43210,
            HttpHandler = handler,
            RestartFlushDelay = TimeSpan.FromMilliseconds(50),
            StartDetachedOverride = (exe, args, cwd) =>
            {
                launchedExe = exe;
                launchedArgs = args;
                launchedCwd = cwd;
                return 54321;
            },
            StopApplicationOverride = () => stopCalled.TrySetResult(true),
        }));

        var (cookie, csrf) = await f.LoginAsync();
        var observedStates = new List<string>();
        var restartingEvent = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var hub = new HubConnectionBuilder()
            .WithUrl(f.Origin + "/hubs/app", o =>
            {
                o.Headers["Cookie"] = cookie;
                o.Headers["Origin"] = f.Origin;
            })
            .Build();

        hub.On<JsonElement[]>("events", batch =>
        {
            foreach (var evt in batch)
            {
                if (evt.GetProperty("type").GetString() != "AppUpdateChanged")
                {
                    continue;
                }

                var payload = evt.GetProperty("payload");
                var state = payload.GetProperty("state").GetString()!;
                lock (observedStates)
                {
                    observedStates.Add(state);
                }

                if (state == "restarting")
                {
                    restartingEvent.TrySetResult(payload.Clone());
                }
            }
        });

        await hub.StartAsync();

        using var client = f.Client();
        using var applyRes = await client.SendAsync(f.Post("/api/system/update/apply", cookie: cookie, csrf: csrf));
        Assert.Equal(HttpStatusCode.OK, applyRes.StatusCode);

        var immediate = await applyRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(immediate.GetProperty("state").GetString(), new[] { "checking", "downloading", "verifying", "restarting" });

        await stopCalled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var restartPayload = await restartingEvent.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("0.9.0", restartPayload.GetProperty("latestVersion").GetString());
        Assert.Equal(100, restartPayload.GetProperty("progressPercent").GetInt32());
        Assert.Equal(JsonValueKind.Null, restartPayload.GetProperty("error").ValueKind);

        lock (observedStates)
        {
            Assert.Contains("downloading", observedStates);
            Assert.Contains("verifying", observedStates);
            Assert.Contains("restarting", observedStates);
        }

        var paths = f.App.Services.GetRequiredService<AppPaths>();
        var expectedStagedExe = Path.Combine(paths.Bin, "0.9.0", AppInfo.ExecutableName);
        Assert.True(File.Exists(expectedStagedExe));
        Assert.Equal(fakeExeBytes, await File.ReadAllBytesAsync(expectedStagedExe));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(expectedStagedExe)!, "*.download"));

        Assert.Equal(expectedStagedExe, launchedExe);
        Assert.Equal(Path.GetDirectoryName(expectedStagedExe), launchedCwd);
        Assert.Equal(["--wait-pid", "43210", "--replace-exe", Path.GetFullPath(portableExe)], launchedArgs);

        lock (requestedUris)
        {
            Assert.Contains(githubExeUrl, requestedUris);
            Assert.Contains(objectsExeUrl, requestedUris);
        }
    }

    [Fact]
    public async Task Apply_handoff_args_and_can_apply_rules_are_strict()
    {
        Assert.True(AppUpdater.CanApplyForProcessPath(Path.Combine(TestOs.Rooted(@"C:\Tools"), AppInfo.ExecutableName)));
        Assert.True(AppUpdater.CanApplyForProcessPath(Path.Combine(TestOs.Rooted(@"C:\Downloads"), AppInfo.ReleaseAsset("0.8.1"))));
        Assert.False(AppUpdater.CanApplyForProcessPath(TestOs.Rooted(@"C:\Program Files\dotnet\dotnet.exe")));
        Assert.False(AppUpdater.CanApplyForProcessPath(TestOs.Rooted(@"C:\tests\testhost.exe")));
        Assert.False(AppUpdater.CanApplyForProcessPath(TestOs.Rooted(@"C:\tests\KanbanShift.Tests.exe")));
        Assert.False(AppUpdater.CanApplyForProcessPath(null));

        using var dir = new TempDir();
        var paths = dir.AppPaths;

        var portable = Path.Combine(dir.Path, "portable", AppInfo.ExecutableName);
        Assert.Equal(
            ["--wait-pid", "101", "--replace-exe", Path.GetFullPath(portable)],
            AppUpdater.BuildHandoffArguments(101, portable, paths.Bin, noBrowser: false));

        var staged = Path.Combine(paths.Bin, "0.8.1", AppInfo.ExecutableName);
        Assert.Equal(
            ["--wait-pid", "102"],
            AppUpdater.BuildHandoffArguments(102, staged, paths.Bin, noBrowser: false));

        var versionedPortable = Path.Combine(dir.Path, "downloads", AppInfo.ReleaseAsset("0.8.0"));
        Assert.Equal(
            ["--wait-pid", "103", "--no-browser"],
            AppUpdater.BuildHandoffArguments(103, versionedPortable, paths.Bin, noBrowser: true));

        var siblingPrefix = Path.Combine(paths.Root, "bin-custom", AppInfo.ExecutableName);
        Assert.Equal(
            ["--wait-pid", "104", "--replace-exe", Path.GetFullPath(siblingPrefix)],
            AppUpdater.BuildHandoffArguments(104, siblingPrefix, paths.Bin, noBrowser: false));

        var replaceDir = Path.Combine(dir.Path, "existing-portable");
        Directory.CreateDirectory(replaceDir);
        var validReplace = Path.Combine(replaceDir, AppInfo.ExecutableName);
        Assert.True(AppUpdater.IsValidReplaceTarget(validReplace, staged, out _, out _));
        Assert.False(AppUpdater.IsValidReplaceTarget(validReplace, validReplace, out _, out _));
        Assert.False(AppUpdater.IsValidReplaceTarget(Path.Combine(replaceDir, "other.exe"), staged, out _, out _));
        Assert.False(AppUpdater.IsValidReplaceTarget(AppInfo.ExecutableName, staged, out _, out _));
        Assert.False(AppUpdater.IsValidReplaceTarget(Path.Combine(dir.Path, "missing-dir", AppInfo.ExecutableName), staged, out _, out _));

        await using var f = await HostFixture.StartAsync(s => s.AddSingleton(new AppUpdaterOptions
        {
            CurrentVersionOverride = "0.8.1",
            ProcessPathOverride = TestOs.Rooted(@"C:\Program Files\dotnet\dotnet.exe"),
        }));

        var (cookie, csrf) = await f.LoginAsync();
        using var client = f.Client();
        using var res = await client.SendAsync(f.Post("/api/system/update/apply", cookie: cookie, csrf: csrf));
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);

        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("not_supported", body.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task Apply_rejects_tampered_sha256_deletes_temp_file_and_never_restarts()
    {
        var actualBytes = CreatePayload(32 * 1024);
        var wrongHash = new string('a', 64);
        var exeAssetName = Asset090;
        var exeUrl = $"https://github.com/Dattrong0512/kanban-shift/releases/download/v0.9.0/{exeAssetName}";
        var sumsUrl = "https://github.com/Dattrong0512/kanban-shift/releases/download/v0.9.0/SHA256SUMS.txt";

        using var handler = new DelegateHttpHandler(req => req.RequestUri!.ToString() switch
        {
            AppUpdater.OfficialReleasesApiUrl => JsonResponse(ReleaseJson("v0.9.0", exeUrl, sumsUrl)),
            var u when u == sumsUrl => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{wrongHash}  {exeAssetName}\n"),
            },
            var u when u == exeUrl => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(actualBytes),
            },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var startCount = 0;
        var stopCount = 0;

        await using var f = await HostFixture.StartAsync(s => s.AddSingleton(new AppUpdaterOptions
        {
            CurrentVersionOverride = "0.8.1",
            ProcessPathOverride = PortableExe,
            HttpHandler = handler,
            RestartFlushDelay = TimeSpan.Zero,
            StartDetachedOverride = (_, _, _) =>
            {
                Interlocked.Increment(ref startCount);
                return 1;
            },
            StopApplicationOverride = () => Interlocked.Increment(ref stopCount),
        }));

        var (cookie, csrf) = await f.LoginAsync();
        using var client = f.Client();
        using var res = await client.SendAsync(f.Post("/api/system/update/apply", cookie: cookie, csrf: csrf));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var updater = f.App.Services.GetRequiredService<AppUpdater>();
        await updater.ActiveApplyTask!.WaitAsync(TimeSpan.FromSeconds(10));

        var finalStatus = updater.Snapshot();
        Assert.Equal(AppUpdateState.Error, finalStatus.State);
        Assert.Contains("SHA-256", finalStatus.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, startCount);
        Assert.Equal(0, stopCount);

        var paths = f.App.Services.GetRequiredService<AppPaths>();
        var versionDir = Path.Combine(paths.Bin, "0.9.0");
        Assert.False(File.Exists(Path.Combine(versionDir, AppInfo.ExecutableName)));
        if (Directory.Exists(versionDir))
        {
            Assert.Empty(Directory.GetFiles(versionDir, "*.download"));
        }
    }

    [Fact]
    public async Task Apply_rejects_disallowed_redirect_host_without_contacting_it()
    {
        var exeAssetName = Asset090;
        var exeUrl = $"https://github.com/Dattrong0512/kanban-shift/releases/download/v0.9.0/{exeAssetName}";
        var sumsUrl = "https://github.com/Dattrong0512/kanban-shift/releases/download/v0.9.0/SHA256SUMS.txt";
        var evilContacted = false;

        using var handler = new DelegateHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (req.RequestUri.Host.Equals("evil.example", StringComparison.OrdinalIgnoreCase))
            {
                evilContacted = true;
            }

            if (url == AppUpdater.OfficialReleasesApiUrl)
            {
                return JsonResponse(ReleaseJson("v0.9.0", exeUrl, sumsUrl));
            }

            if (url == sumsUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{new string('b', 64)}  {exeAssetName}\n"),
                };
            }

            if (url == exeUrl)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://evil.example/a.exe");
                return redirect;
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var startCount = 0;
        var stopCount = 0;

        await using var f = await HostFixture.StartAsync(s => s.AddSingleton(new AppUpdaterOptions
        {
            CurrentVersionOverride = "0.8.1",
            ProcessPathOverride = PortableExe,
            HttpHandler = handler,
            RestartFlushDelay = TimeSpan.Zero,
            StartDetachedOverride = (_, _, _) =>
            {
                Interlocked.Increment(ref startCount);
                return 1;
            },
            StopApplicationOverride = () => Interlocked.Increment(ref stopCount),
        }));

        var (cookie, csrf) = await f.LoginAsync();
        using var client = f.Client();
        using var res = await client.SendAsync(f.Post("/api/system/update/apply", cookie: cookie, csrf: csrf));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var updater = f.App.Services.GetRequiredService<AppUpdater>();
        await updater.ActiveApplyTask!.WaitAsync(TimeSpan.FromSeconds(10));

        var finalStatus = updater.Snapshot();
        Assert.Equal(AppUpdateState.Error, finalStatus.State);
        Assert.Contains("evil.example", finalStatus.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(evilContacted);
        Assert.Equal(0, startCount);
        Assert.Equal(0, stopCount);
    }

    [Fact]
    public async Task Apply_rejects_missing_sha256sums_asset_without_downloading_exe()
    {
        var exeAssetName = Asset090;
        var exeUrl = $"https://github.com/Dattrong0512/kanban-shift/releases/download/v0.9.0/{exeAssetName}";
        var exeRequested = false;

        var releaseMissingSums = JsonSerializer.Serialize(new
        {
            tag_name = "v0.9.0",
            html_url = "https://github.com/Dattrong0512/kanban-shift/releases/tag/v0.9.0",
            assets = new[]
            {
                new
                {
                    name = exeAssetName,
                    browser_download_url = exeUrl,
                },
            },
        });

        using var handler = new DelegateHttpHandler(req =>
        {
            if (req.RequestUri!.ToString() == exeUrl)
            {
                exeRequested = true;
            }

            if (req.RequestUri.ToString() == AppUpdater.OfficialReleasesApiUrl)
            {
                return JsonResponse(releaseMissingSums);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var startCount = 0;
        var stopCount = 0;

        await using var f = await HostFixture.StartAsync(s => s.AddSingleton(new AppUpdaterOptions
        {
            CurrentVersionOverride = "0.8.1",
            ProcessPathOverride = PortableExe,
            HttpHandler = handler,
            RestartFlushDelay = TimeSpan.Zero,
            StartDetachedOverride = (_, _, _) =>
            {
                Interlocked.Increment(ref startCount);
                return 1;
            },
            StopApplicationOverride = () => Interlocked.Increment(ref stopCount),
        }));

        var (cookie, csrf) = await f.LoginAsync();
        using var client = f.Client();
        using var res = await client.SendAsync(f.Post("/api/system/update/apply", cookie: cookie, csrf: csrf));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var updater = f.App.Services.GetRequiredService<AppUpdater>();
        await updater.ActiveApplyTask!.WaitAsync(TimeSpan.FromSeconds(10));

        var finalStatus = updater.Snapshot();
        Assert.Equal(AppUpdateState.Error, finalStatus.State);
        Assert.Contains("SHA256SUMS.txt", finalStatus.Error, StringComparison.Ordinal);
        Assert.False(exeRequested);
        Assert.Equal(0, startCount);
        Assert.Equal(0, stopCount);
    }

    [Fact]
    public async Task Apply_reuses_existing_verified_cached_binary_without_redownloading()
    {
        var cachedBytes = CreatePayload(16 * 1024);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(cachedBytes));
        var exeAssetName = Asset090;
        var exeUrl = $"https://github.com/Dattrong0512/kanban-shift/releases/download/v0.9.0/{exeAssetName}";
        var sumsUrl = "https://github.com/Dattrong0512/kanban-shift/releases/download/v0.9.0/SHA256SUMS.txt";
        var exeRequests = 0;

        using var handler = new DelegateHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url == AppUpdater.OfficialReleasesApiUrl)
            {
                return JsonResponse(ReleaseJson("v0.9.0", exeUrl, sumsUrl));
            }

            if (url == sumsUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{sha256}  {exeAssetName}\n"),
                };
            }

            if (url == exeUrl)
            {
                Interlocked.Increment(ref exeRequests);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(cachedBytes),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var startCount = 0;
        var stopCount = 0;

        await using var f = await HostFixture.StartAsync(s => s.AddSingleton(new AppUpdaterOptions
        {
            CurrentVersionOverride = "0.8.1",
            ProcessPathOverride = PortableExe,
            HttpHandler = handler,
            RestartFlushDelay = TimeSpan.Zero,
            StartDetachedOverride = (_, _, _) =>
            {
                Interlocked.Increment(ref startCount);
                return 999;
            },
            StopApplicationOverride = () => Interlocked.Increment(ref stopCount),
        }));

        var paths = f.App.Services.GetRequiredService<AppPaths>();
        var versionDir = Path.Combine(paths.Bin, "0.9.0");
        Directory.CreateDirectory(versionDir);
        await File.WriteAllBytesAsync(Path.Combine(versionDir, AppInfo.ExecutableName), cachedBytes);

        var (cookie, csrf) = await f.LoginAsync();
        using var client = f.Client();
        using var res = await client.SendAsync(f.Post("/api/system/update/apply", cookie: cookie, csrf: csrf));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var updater = f.App.Services.GetRequiredService<AppUpdater>();
        await updater.ActiveApplyTask!.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, exeRequests);
        Assert.Equal(1, startCount);
        Assert.Equal(1, stopCount);
        Assert.Equal(AppUpdateState.Restarting, updater.Snapshot().State);
    }

    [Fact]
    public async Task Apply_is_idempotent_under_concurrent_requests()
    {
        var payload = CreatePayload(16 * 1024);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(payload));
        var exeAssetName = Asset090;
        var exeUrl = $"https://github.com/Dattrong0512/kanban-shift/releases/download/v0.9.0/{exeAssetName}";
        var sumsUrl = "https://github.com/Dattrong0512/kanban-shift/releases/download/v0.9.0/SHA256SUMS.txt";

        var downloadStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDownload = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exeRequests = 0;

        using var handler = new AsyncDelegateHttpHandler(async (req, ct) =>
        {
            var url = req.RequestUri!.ToString();
            if (url == AppUpdater.OfficialReleasesApiUrl)
            {
                return JsonResponse(ReleaseJson("v0.9.0", exeUrl, sumsUrl));
            }

            if (url == sumsUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{sha256}  {exeAssetName}\n"),
                };
            }

            if (url == exeUrl)
            {
                Interlocked.Increment(ref exeRequests);
                downloadStarted.TrySetResult(true);
                await allowDownload.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(payload),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var startCount = 0;
        var stopCount = 0;

        await using var f = await HostFixture.StartAsync(s => s.AddSingleton(new AppUpdaterOptions
        {
            CurrentVersionOverride = "0.8.1",
            ProcessPathOverride = PortableExe,
            HttpHandler = handler,
            RestartFlushDelay = TimeSpan.Zero,
            StartDetachedOverride = (_, _, _) =>
            {
                Interlocked.Increment(ref startCount);
                return 1001;
            },
            StopApplicationOverride = () => Interlocked.Increment(ref stopCount),
        }));

        var (cookie, csrf) = await f.LoginAsync();
        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
        {
            using var client = f.Client();
            using var res = await client.SendAsync(f.Post("/api/system/update/apply", cookie: cookie, csrf: csrf));
            return res.StatusCode;
        }));

        Assert.All(responses, code => Assert.Equal(HttpStatusCode.OK, code));

        await downloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        using (var client = f.Client())
        {
            using var extra = await client.SendAsync(f.Post("/api/system/update/apply", cookie: cookie, csrf: csrf));
            Assert.Equal(HttpStatusCode.OK, extra.StatusCode);
        }

        allowDownload.TrySetResult(true);
        var updater = f.App.Services.GetRequiredService<AppUpdater>();
        await updater.ActiveApplyTask!.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, exeRequests);
        Assert.Equal(1, startCount);
        Assert.Equal(1, stopCount);
    }

    [Fact]
    public async Task Update_endpoints_enforce_d12_authentication_origin_and_csrf()
    {
        await using var f = await HostFixture.StartAsync();
        using var client = f.Client();

        using (var unauthGet = new HttpRequestMessage(HttpMethod.Get, "/api/system/update"))
        {
            using var res = await client.SendAsync(unauthGet);
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        }

        using (var unauthPost = f.Post("/api/system/update/apply"))
        {
            using var res = await client.SendAsync(unauthPost);
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        }

        var (cookie, csrf) = await f.LoginAsync();

        using (var noCsrf = f.Post("/api/system/update/apply", cookie: cookie))
        {
            using var res = await client.SendAsync(noCsrf);
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        }

        using (var badOrigin = f.Post("/api/system/update/apply", origin: "http://evil.example", cookie: cookie, csrf: csrf))
        {
            using var res = await client.SendAsync(badOrigin);
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        }
    }

    [Fact]
    public void Url_allowlist_and_checksum_parser_reject_malicious_inputs()
    {
        AppUpdater.ValidateUrl(new Uri("https://api.github.com/repos/Dattrong0512/kanban-shift/releases/latest"), allowLoopback: false);
        AppUpdater.ValidateUrl(new Uri("https://github.com/Dattrong0512/kanban-shift/releases/download/v0.9.0/a.exe"), allowLoopback: false);
        AppUpdater.ValidateUrl(new Uri("https://objects.githubusercontent.com/asset/1"), allowLoopback: false);
        AppUpdater.ValidateUrl(new Uri("https://release-assets.githubusercontent.com/asset/1"), allowLoopback: false);

        Assert.Throws<InvalidOperationException>(() => AppUpdater.ValidateUrl(new Uri("http://github.com/a.exe"), allowLoopback: false));
        Assert.Throws<InvalidOperationException>(() => AppUpdater.ValidateUrl(new Uri("https://evil.example/a.exe"), allowLoopback: false));
        Assert.Throws<InvalidOperationException>(() => AppUpdater.ValidateUrl(new Uri("https://github.com:8443/a.exe"), allowLoopback: false));
        Assert.Throws<InvalidOperationException>(() => AppUpdater.ValidateUrl(new Uri("https://user:pass@github.com/a.exe"), allowLoopback: false));
        Assert.Throws<InvalidOperationException>(() => AppUpdater.ValidateUrl(new Uri("http://127.0.0.1:5000/a.exe"), allowLoopback: false));
        AppUpdater.ValidateUrl(new Uri("http://127.0.0.1:5000/a.exe"), allowLoopback: true);

        var validHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        Assert.True(AppUpdater.TryParseChecksumForAsset($"{validHash.ToUpperInvariant()}  {Asset090}\n", Asset090, out var parsed));
        Assert.Equal(validHash, parsed);

        Assert.True(AppUpdater.TryParseChecksumForAsset($"{validHash} *./{Asset090}\n", Asset090, out parsed));
        Assert.Equal(validHash, parsed);

        // Short hash, missing entry, or conflicting duplicate hashes must fail.
        Assert.False(AppUpdater.TryParseChecksumForAsset($"deadbeef  {Asset090}\n", Asset090, out _));
        Assert.False(AppUpdater.TryParseChecksumForAsset($"{validHash}  other.exe\n", Asset090, out _));
        var otherHash = new string('f', 64);
        Assert.False(AppUpdater.TryParseChecksumForAsset(
            $"{validHash}  {Asset090}\n{otherHash}  {Asset090}\n",
            Asset090,
            out _));
    }

    [Fact]
    public void DetachedProcessLauncher_quotes_windows_arguments_and_builds_command_line()
    {
        Assert.Equal("\"\"", DetachedProcessLauncher.QuoteArgument(""));
        Assert.Equal("--wait-pid", DetachedProcessLauncher.QuoteArgument("--wait-pid"));
        Assert.Equal("\"C:\\Program Files\\KanbanShift\\kanban-shift.exe\"", DetachedProcessLauncher.QuoteArgument(@"C:\Program Files\KanbanShift\kanban-shift.exe"));
        Assert.Equal("\"C:\\Program Files\\\\\"", DetachedProcessLauncher.QuoteArgument(@"C:\Program Files\"));
        Assert.Equal("\"C:\\a b\\\\\\\\\"", DetachedProcessLauncher.QuoteArgument(@"C:\a b\\"));
        Assert.Equal("\"say \\\"hello\\\"\"", DetachedProcessLauncher.QuoteArgument("say \"hello\""));
        Assert.Equal("\"a\\\\\\\"b\"", DetachedProcessLauncher.QuoteArgument("a\\\"b"));

        var cmdLine = DetachedProcessLauncher.BuildCommandLine(
            @"C:\Program Files\KanbanShift\kanban-shift.exe",
            ["--wait-pid", "1234", "--replace-exe", @"C:\My Apps\kanban-shift.exe"]);
        Assert.Equal(
            "\"C:\\Program Files\\KanbanShift\\kanban-shift.exe\" --wait-pid 1234 --replace-exe \"C:\\My Apps\\kanban-shift.exe\"",
            cmdLine);
    }

    [Fact(Skip = "macOS only", SkipUnless = nameof(TestOs.IsMac), SkipType = typeof(TestOs))]
    public async Task Detached_process_outlives_the_program_that_started_it()
    {
        using var dir = new TempDir();
        var file = Path.Combine(dir.Path, "allow.txt");
        using var job = new JobObject(allowBreakaway: true);
        using var parent = StartHelperInJob(Path.Combine(AppContext.BaseDirectory, "KanbanShift.Tests"), job, "allow", file);
        var line = await WaitForOutputFileAsync(file, parent, TimeSpan.FromSeconds(20));
        var detached = int.Parse(line["SURVIVED:".Length..], System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            parent.Kill();
            Assert.True(parent.WaitForExit(5000));
            await Task.Delay(250, TestContext.Current.CancellationToken);
            job.Dispose();
            Assert.True(ProcessInfo.IsAlive(detached), "The detached program must survive the end of its parent.");
        }
        finally
        {
            KillProcessQuietly(detached);
        }
    }

    [Fact(Skip = "Windows only", SkipUnless = nameof(TestOs.IsWindows), SkipType = typeof(TestOs))]
    public async Task Detached_process_breaks_away_from_allowBreakaway_job_while_default_job_traps_children()
    {
        using var dir = new TempDir();
        var testHostExe = Path.Combine(AppContext.BaseDirectory, TestOs.Exe("KanbanShift.Tests"));
        Assert.True(File.Exists(testHostExe), $"Expected test host executable at '{testHostExe}'.");

        // Part 1: Child inside JobObject(allowBreakaway: true) spawns grandchild via DetachedProcessLauncher.StartDetached.
        // Closing allowJob MUST kill the child while the detached grandchild SURVIVES.
        var allowOutFile = Path.Combine(dir.Path, "allow.txt");
        int? survivedPid = null;
        try
        {
            using var allowJob = new JobObject(allowBreakaway: true);
            using var child = StartHelperInJob(testHostExe, allowJob, "allow", allowOutFile);

            var line = await WaitForOutputFileAsync(allowOutFile, child, TimeSpan.FromSeconds(20));
            Assert.StartsWith("SURVIVED:", line, StringComparison.Ordinal);
            survivedPid = int.Parse(line["SURVIVED:".Length..], System.Globalization.CultureInfo.InvariantCulture);

            Assert.True(allowJob.Contains(child.Id), "Child helper should be inside allowJob.");
            Assert.False(allowJob.Contains(survivedPid.Value), "Detached grandchild must break away from allowJob.");
            Assert.True(ProcessInfo.IsAlive(survivedPid.Value), "Detached grandchild should be running.");

            // Close allowJob (KILL_ON_JOB_CLOSE): child must die, detached grandchild must survive.
            allowJob.Dispose();

            Assert.True(child.WaitForExit(5000), "Child inside allowJob should exit when allowJob closes.");
            await Task.Delay(250);
            Assert.True(ProcessInfo.IsAlive(survivedPid.Value), "Detached grandchild must survive allowJob closure.");
        }
        finally
        {
            if (survivedPid is { } pid)
            {
                KillProcessQuietly(pid);
            }
        }

        // Part 2: Child inside default JobObject() (allowBreakaway: false) MUST be denied CREATE_BREAKAWAY_FROM_JOB
        // (ERROR_ACCESS_DENIED = 5), and normal children MUST stay trapped and die when lockedJob closes.
        var lockedOutFile = Path.Combine(dir.Path, "locked.txt");
        int? trappedPid = null;
        try
        {
            using var lockedJob = new JobObject();
            using var child = StartHelperInJob(testHostExe, lockedJob, "locked", lockedOutFile);

            var line = await WaitForOutputFileAsync(lockedOutFile, child, TimeSpan.FromSeconds(20));
            Assert.StartsWith("DENIED:5;TRAPPED:", line, StringComparison.Ordinal);
            trappedPid = int.Parse(line["DENIED:5;TRAPPED:".Length..], System.Globalization.CultureInfo.InvariantCulture);

            Assert.True(lockedJob.Contains(child.Id), "Child helper should be inside lockedJob.");
            Assert.True(lockedJob.Contains(trappedPid.Value), "Grandchild in default JobObject must remain trapped.");

            lockedJob.Dispose();

            Assert.True(child.WaitForExit(5000), "Child inside lockedJob should exit when lockedJob closes.");
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (ProcessInfo.IsAlive(trappedPid.Value) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50);
            }

            Assert.False(ProcessInfo.IsAlive(trappedPid.Value), "Trapped grandchild must die when default JobObject closes.");
        }
        finally
        {
            if (trappedPid is { } pid)
            {
                KillProcessQuietly(pid);
            }
        }
    }

    [Fact]
    public async Task Breakaway_child_helper()
    {
        var mode = Environment.GetEnvironmentVariable(HelperModeEnv);
        var outFile = Environment.GetEnvironmentVariable(HelperOutFileEnv);
        if (string.IsNullOrEmpty(mode) || string.IsNullOrEmpty(outFile))
        {
            return;
        }

        if (mode == "allow")
        {
            var detachedPid = DetachedProcessLauncher.StartDetached(TestOs.Shell, TestOs.ShellArguments(TestOs.WaitInChild));
            await WriteAtomicallyAsync(outFile, $"SURVIVED:{detachedPid}");
            await Task.Delay(TimeSpan.FromSeconds(30));
            return;
        }

        if (mode == "locked")
        {
            var win32Error = 0;
            try
            {
                var unexpectedPid = DetachedProcessLauncher.StartDetached(TestOs.Shell, TestOs.ShellArguments("exit 0"));
                KillProcessQuietly(unexpectedPid);
            }
            catch (Win32Exception ex)
            {
                win32Error = ex.NativeErrorCode;
            }

            using var trapped = TestOs.StartShell(TestOs.WaitInChild);
            await WriteAtomicallyAsync(outFile, $"DENIED:{win32Error};TRAPPED:{trapped.Id}");
            await Task.Delay(TimeSpan.FromSeconds(30));
        }
    }

    private static Process StartHelperInJob(string testHostExe, JobObject job, string mode, string outFile)
    {
        var psi = new ProcessStartInfo(testHostExe)
        {
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            StartSuspended = true,
        };
        psi.ArgumentList.Add("-method");
        psi.ArgumentList.Add("KanbanShift.Tests.AppUpdaterTests.Breakaway_child_helper");
        psi.ArgumentList.Add("-reporter");
        psi.ArgumentList.Add("silent");
        psi.Environment[HelperModeEnv] = mode;
        psi.Environment[HelperOutFileEnv] = outFile;

        var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start breakaway child helper.");
        try
        {
            job.Assign(process.SafeHandle);
            process.SafeHandle.Resume();
            return process;
        }
        catch
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
            }

            process.Dispose();
            throw;
        }
    }

    private static async Task<string> WaitForOutputFileAsync(string outFile, Process child, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(outFile))
            {
                try
                {
                    return (await File.ReadAllTextAsync(outFile)).Trim();
                }
                catch (IOException)
                {
                    // The helper created the file and is still writing it.
                    await Task.Delay(50);
                    continue;
                }
            }

            if (child.HasExited)
            {
                throw new InvalidOperationException($"Breakaway helper exited early with code {child.ExitCode} before writing output.");
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Timed out waiting for breakaway helper output at '{outFile}'.");
    }

    private static async Task WriteAtomicallyAsync(string targetPath, string content)
    {
        var tmp = targetPath + ".tmp";
        await File.WriteAllTextAsync(tmp, content);
        File.Move(tmp, targetPath, overwrite: true);
    }

    private static void KillProcessQuietly(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(3000);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
        }
    }

    private static async Task<JsonElement> GetUpdateAsync(HostFixture f, string cookie, string path)
    {
        using var client = f.Client();
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Add("Cookie", cookie);
        using var res = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string ReleaseJson(string tag, string? exeUrl = null, string? sumsUrl = null)
    {
        var cleanVersion = tag.TrimStart('v', 'V');
        var assetName = AppInfo.ReleaseAsset(cleanVersion);
        exeUrl ??= $"https://github.com/Dattrong0512/kanban-shift/releases/download/{tag}/{assetName}";
        sumsUrl ??= $"https://github.com/Dattrong0512/kanban-shift/releases/download/{tag}/SHA256SUMS.txt";

        return JsonSerializer.Serialize(new
        {
            tag_name = tag,
            html_url = $"https://github.com/Dattrong0512/kanban-shift/releases/tag/{tag}",
            assets = new[]
            {
                new
                {
                    name = assetName,
                    browser_download_url = exeUrl,
                },
                new
                {
                    name = "SHA256SUMS.txt",
                    browser_download_url = sumsUrl,
                },
            },
        });
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private static byte[] CreatePayload(int size)
    {
        var data = new byte[size];
        for (var i = 0; i < data.Length; i++)
        {
            data[i] = unchecked((byte)((i * 31) + 7));
        }

        return data;
    }

    private sealed class DelegateHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class AsyncDelegateHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }
}
