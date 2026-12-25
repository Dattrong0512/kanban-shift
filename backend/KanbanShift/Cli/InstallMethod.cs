using KanbanShift.Infrastructure.Hosting;

namespace KanbanShift.Cli;

public enum InstallKind
{
    Npx,
    Portable
}

public static class InstallMethod
{
    /// <summary>The npm launcher sets KANBANSHIFT_LAUNCHER=npm; anything else is the portable exe.</summary>
    public static InstallKind Detect(Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        if (string.Equals(env("KANBANSHIFT_LAUNCHER"), "npm", StringComparison.OrdinalIgnoreCase))
        {
            return InstallKind.Npx;
        }

        return InstallKind.Portable;
    }

    public static string UpdateInstructions(InstallKind kind, string latest) => kind switch
    {
        InstallKind.Npx => $"Run: npx kanban-shift@latest   (npx fetches {latest} automatically; `kanban-shift stop` first if it is running)",
        _ => $"Download {AppInfo.ReleaseAsset(latest)} from https://github.com/Dattrong0512/kanban-shift/releases/latest, "
             + $"run `kanban-shift stop`, then replace your {AppInfo.ExecutableName}.",
    };
}
