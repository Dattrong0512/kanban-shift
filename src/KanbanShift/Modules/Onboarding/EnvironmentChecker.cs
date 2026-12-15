using System.Runtime.InteropServices;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Onboarding.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using Microsoft.Win32;

namespace KanbanShift.Modules.Onboarding;

/// <summary>Shared by the onboarding screen and `kanban-shift doctor`.</summary>
public sealed class EnvironmentChecker(GitFacade git, ProvidersFacade providers)
{
    public async Task<EnvironmentReport> CheckAsync(CancellationToken ct = default)
    {
        var gitTask = git.DetectAsync(ct);
        var providersTask = providers.DetectAsync(ct);
        var checks = new List<EnvironmentCheck> { Platform(), Sqlite(), LongPaths() };

        var g = await gitTask.ConfigureAwait(false);
        checks.Add(g.Installed
            ? new EnvironmentCheck("git", "Git", CheckState.Ok, "Detected", g.Version)
            : new EnvironmentCheck("git", "Git", CheckState.Missing, "Not installed", null, "winget install Git.Git"));

        foreach (var p in await providersTask.ConfigureAwait(false))
        {
            var id = p.Kind == ProviderKind.ClaudeCode ? "claude" : "codex";
            checks.Add(p.Installed
                ? new EnvironmentCheck(id, p.DisplayName, CheckState.Ok, "Detected", p.Version)
                : new EnvironmentCheck(id, p.DisplayName, CheckState.Missing, "Not installed", null, p.InstallHint));
        }
        return new EnvironmentReport(checks);
    }

    private static EnvironmentCheck Platform()
    {
        var ok = OperatingSystem.IsWindows() && RuntimeInformation.OSArchitecture == Architecture.X64;
        var detail = $"{RuntimeInformation.OSDescription.Trim()} ({RuntimeInformation.OSArchitecture})";
        return ok
            ? new EnvironmentCheck("platform", "Windows x64", CheckState.Ok, "Supported", detail)
            : new EnvironmentCheck("platform", "Windows x64", CheckState.Error, "Unsupported", detail, "KanbanShift currently supports Windows x64 only.");
    }

    private static EnvironmentCheck Sqlite()
    {
        var probe = SqliteProbe.Run();
        if (!probe.Ok)
        {
            return new EnvironmentCheck("sqlite", "SQLite", CheckState.Error, "Native library failed to load", probe.Error,
                "Check that %TEMP% is writable and antivirus did not quarantine e_sqlite3.dll, or set DOTNET_BUNDLE_EXTRACT_BASE_DIR to a writable folder.");
        }

        return probe.Fts5
            ? new EnvironmentCheck("sqlite", "SQLite", CheckState.Ok, "Loaded, FTS5 available", probe.Version)
            : new EnvironmentCheck("sqlite", "SQLite", CheckState.Error, "FTS5 unavailable", probe.Version, "This build of KanbanShift is broken; download it again.");
    }

    private static EnvironmentCheck LongPaths()
    {
        int? value = null;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                value = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\FileSystem", "LongPathsEnabled", null) as int?;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException)
            {
            }
        }
        return value == 1
            ? new EnvironmentCheck("longpaths", "Long paths", CheckState.Ok, "Enabled")
            : new EnvironmentCheck("longpaths", "Long paths", CheckState.Warning, "Disabled",
                "Deep worktree paths may fail on Windows without long path support (D29).",
                "Enable \"Win32 long paths\" (admin): reg add HKLM\\SYSTEM\\CurrentControlSet\\Control\\FileSystem /v LongPathsEnabled /t REG_DWORD /d 1 /f");
    }
}
