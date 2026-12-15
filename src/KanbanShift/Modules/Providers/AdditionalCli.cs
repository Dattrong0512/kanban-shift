using System.Text.RegularExpressions;
using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Infrastructure.Processes;

namespace KanbanShift.Modules.Providers;

internal sealed record CliReadiness(string Name, bool Installed, string? Version, bool JsonEvents, bool PlanMode, string BlockedReason);

/// <summary>Keep experimental CLIs outside the session registry until a Windows run can enforce tool and workspace boundaries.</summary>
internal sealed partial class AdditionalCli(ProcessLauncher launcher)
{
    [GeneratedRegex(@"(?m)^\s*v?(\d+\.\d+\.\d+(?:-[\w.-]+)?)\s*$")]
    private static partial Regex VersionPattern();

    internal static CliReadiness Evaluate(string command, string? version, string help, bool found)
    {
        var gemini = command == "gemini";
        var name = gemini ? "Gemini CLI" : "OpenCode";
        var parsed = VersionPattern().Match(version ?? "") is { Success: true } match ? match.Groups[1].Value : null;
        bool Has(string flag) => help.Contains(flag, StringComparison.Ordinal);
        var events = gemini ? Has("--prompt") && Has("--output-format") && Has("stream-json")
            : Has("--format") && Has("json") && Has("--agent");
        var plan = gemini && Has("--approval-mode") && Has("plan") && Has("read-only");
        var reason = !found ? "CLI missing from PATH." : parsed is null ? "Version check failed." :
            !events ? "JSON streaming flags unavailable." : !plan ? "Cannot enforce read-only tool permissions." :
            "Plan mode detected. Workspace isolation and exclusive MCP access are unverified.";
        return new CliReadiness(name, found, parsed, events, plan, reason);
    }

    public async Task<CliReadiness[]> CheckAsync(CancellationToken ct) =>
        await Task.WhenAll(CheckOneAsync("gemini", ct), CheckOneAsync("opencode", ct)).ConfigureAwait(false);

    private async Task<CliReadiness> CheckOneAsync(string command, CancellationToken ct)
    {
        var exe = CommandProbe.Find(command);
        if (exe is null)
        {
            return Evaluate(command, null, "", false);
        }

        var cwd = Directory.CreateTempSubdirectory("ks-probe-");
        try
        {
            async Task<string> RunAsync(string[] flags)
            {
                var spec = new ProcessSpec(exe, flags, cwd.FullName, "probe");
                var output = await launcher.RunToEndAsync(spec, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                return output.ExitCode == 0 ? output.Stdout + "\n" + output.Stderr : "";
            }

            var version = await RunAsync(["--version"]).ConfigureAwait(false);
            var help = await RunAsync(command == "gemini" ? ["--help"] : ["run", "--help"]).ConfigureAwait(false);
            return Evaluate(command, version, help, true);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            return Evaluate(command, null, "", true);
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
