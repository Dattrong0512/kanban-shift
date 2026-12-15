namespace KanbanShift.Cli;

public enum InstallKind
{
    Npx, WinGet, Portable
}

public static class InstallMethod
{
    /// <summary>The npm launcher sets KANBANSHIFT_LAUNCHER=npm; WinGet portable installs live under ...\WinGet\Packages\.</summary>
    public static InstallKind Detect(string? exePath, Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        if (string.Equals(env("KANBANSHIFT_LAUNCHER"), "npm", StringComparison.OrdinalIgnoreCase))
        {
            return InstallKind.Npx;
        }

        if (exePath is not null && (exePath.Contains(@"\WinGet\Packages\", StringComparison.OrdinalIgnoreCase)
                                    || exePath.Contains(@"\WinGet\Links\", StringComparison.OrdinalIgnoreCase)))
        {
            return InstallKind.WinGet;
        }

        return InstallKind.Portable;
    }

    public static string UpdateInstructions(InstallKind kind, string latest) => kind switch
    {
        InstallKind.Npx => $"Run: npx kanban-shift@latest   (npx fetches {latest} automatically; `kanban-shift stop` first if it is running)",
        InstallKind.WinGet => "Run: kanban-shift stop; winget upgrade Dattrong0512.KanbanShift",
        _ => $"Download kanban-shift-{latest}-win-x64.exe from https://github.com/Dattrong0512/kanban-shift/releases/latest, "
             + "run `kanban-shift stop`, then replace your kanban-shift.exe.",
    };
}
