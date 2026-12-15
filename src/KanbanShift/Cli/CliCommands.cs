using System.Net.Http.Headers;
using System.Text.Json;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Onboarding;
using KanbanShift.Modules.Onboarding.Contracts;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Cli;

/// <summary>Commands that do not start the server. Output is plain text for terminals; exit codes are stable.</summary>
public static class CliCommands
{
    public const int ExitOk = 0, ExitProblem = 1, ExitUsage = 2, ExitNotRunning = 3;
    public const string ReleasesApi = "https://api.github.com/repos/Dattrong0512/kanban-shift/releases/latest";

    public static async Task<int> DoctorAsync(TextWriter o, InstanceIdentity identity)
    {
        o.WriteLine($"KanbanShift {AppInfo.Version} — environment check");
        o.WriteLine();
        var report = await new EnvironmentChecker(new GitFacade(), new ProvidersFacade()).CheckAsync().ConfigureAwait(false);
        foreach (var c in report.Checks)
        {
            var mark = c.State switch
            {
                CheckState.Ok => "[ok]  ",
                CheckState.Warning => "[warn]",
                CheckState.Missing => "[miss]",
                _ => "[FAIL]"
            };
            o.WriteLine($"  {mark} {c.Label,-14} {c.Summary}{(c.Detail is null ? "" : $"  ({c.Detail})")}");
            if (c.Fix is not null && c.State != CheckState.Ok)
            {
                o.WriteLine($"         fix: {c.Fix}");
            }
        }
        o.WriteLine();
        var vectors = Modules.Memory.MemoryModule.CheckVectorExtension(Infrastructure.AppPaths.Default());
        o.WriteLine(vectors ? "  [ok]   sqlite-vec     Verified and loaded" : "  [FAIL] sqlite-vec     Check the extracted vec0.dll. Keyword search remains available.");
        using var status = await InstancePipeClient.SendAsync(identity, new
        {
            command = "status"
        }, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        o.WriteLine(InstancePipeClient.IsOk(status)
            ? $"  Server: running at {status!.RootElement.GetProperty("url").GetString()}"
            : "  Server: not running");
        o.WriteLine($"  Data:   {Infrastructure.AppPaths.Default().Root}");
        o.WriteLine();
        o.WriteLine(report.Healthy && !vectors ? "Vector search unavailable. Check the extracted extension." : report.Healthy ? "Ready. Git and at least one agent CLI are needed to work on tickets." : "KanbanShift cannot run on this machine.");
        return report.Healthy && vectors ? ExitOk : ExitProblem;
    }

    public static async Task<int> StatusAsync(TextWriter o, InstanceIdentity identity)
    {
        using var doc = await InstancePipeClient.SendAsync(identity, new
        {
            command = "status"
        }, TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        if (!InstancePipeClient.IsOk(doc))
        {
            o.WriteLine("KanbanShift is not running.");
            return ExitNotRunning;
        }
        var r = doc!.RootElement;
        var started = DateTimeOffset.FromUnixTimeMilliseconds(r.GetProperty("startedAt").GetInt64()).ToLocalTime();
        o.WriteLine($"KanbanShift {r.GetProperty("version").GetString()} is running");
        o.WriteLine($"  URL:     {r.GetProperty("url").GetString()}");
        o.WriteLine($"  PID:     {r.GetProperty("pid").GetInt32()}");
        o.WriteLine($"  Started: {started:yyyy-MM-dd HH:mm:ss}");
        o.WriteLine($"  Memory:  {r.GetProperty("workingSetMb").GetDouble():0} MB");
        o.WriteLine($"  Data:    {r.GetProperty("dataRoot").GetString()}");
        return ExitOk;
    }

    public static async Task<int> StopAsync(TextWriter o, InstanceIdentity identity)
    {
        using var doc = await InstancePipeClient.SendAsync(identity, new
        {
            command = "stop"
        }, TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        if (!InstancePipeClient.IsOk(doc))
        {
            o.WriteLine("KanbanShift is not running.");
            return ExitNotRunning;
        }
        // The server releases its single-instance mutex as it exits; wait for that.
        for (var i = 0; i < 100; i++)
        {
            await Task.Delay(100).ConfigureAwait(false);
            var free = await Task.Factory.StartNew(() => { using var probe = SingleInstance.Acquire(identity); return probe.IsPrimary; },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
            if (free)
            {
                o.WriteLine("KanbanShift stopped.");
                return ExitOk;
            }
        }
        o.WriteLine("Stop requested, but the server is still shutting down.");
        return ExitProblem;
    }

    public static async Task<int> UpdateAsync(TextWriter o, HttpMessageHandler? handler = null, string? exePath = null)
    {
        o.WriteLine($"Current version: {AppInfo.Version}");
        string? latestTag;
        try
        {
            using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
            http.Timeout = TimeSpan.FromSeconds(10);
            http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("kanban-shift-cli", AppInfo.Version));
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var res = await http.GetAsync(new Uri(ReleasesApi)).ConfigureAwait(false);
            if (res.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                o.WriteLine("No release has been published yet.");
                return ExitOk;
            }
            res.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync().ConfigureAwait(false));
            latestTag = doc.RootElement.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            o.WriteLine($"Could not reach GitHub Releases ({ex.GetType().Name}). Check your connection and try again.");
            return ExitProblem;
        }

        if (!SemVer.TryParse(latestTag, out var latest) || !SemVer.TryParse(AppInfo.Version, out var current))
        {
            o.WriteLine($"Latest release: {latestTag ?? "unknown"} (could not compare versions).");
            return ExitProblem;
        }
        o.WriteLine($"Latest release:  {latest}");
        if (current >= latest)
        {
            o.WriteLine("You are up to date.");
            return ExitOk;
        }
        o.WriteLine();
        o.WriteLine(InstallMethod.UpdateInstructions(InstallMethod.Detect(exePath ?? Environment.ProcessPath), latest.ToString()));
        return ExitOk;
    }
}
