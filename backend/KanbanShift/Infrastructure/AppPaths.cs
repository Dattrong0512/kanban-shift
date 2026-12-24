namespace KanbanShift.Infrastructure;

/// <summary>Application data layout (D29): %LOCALAPPDATA%\KanbanShift\ — not roamed, not synced by OneDrive.</summary>
public sealed class AppPaths
{
    public AppPaths(string root)
    {
        Root = Path.GetFullPath(root);
    }

    public string Root { get; }
    public string Bin => Path.Combine(Root, "bin");
    public string Data => Path.Combine(Root, "data");
    public string Database => Path.Combine(Data, "kanban-shift.db");
    public string Extensions => Path.Combine(Root, "extensions");
    public string Models => Path.Combine(Root, "models");
    public string Providers => Path.Combine(Root, "providers");
    /// <summary>Command line tools that KanbanShift installed for itself. Safe to delete: they are installed again when needed.</summary>
    public string Tools => Path.Combine(Root, "tools");
    public string Runtime => Path.Combine(Root, "runtime");
    public string Worktrees => Path.Combine(Root, "wt");
    public string Sessions => Path.Combine(Root, "sessions");
    public string Artifacts => Path.Combine(Root, "artifacts");
    public string Logs => Path.Combine(Root, "logs");
    public string ConfigFile => Path.Combine(Root, "config.json");

    /// <summary>Default root, overridable with KANBANSHIFT_HOME (dev/test isolation).</summary>
    public static AppPaths Default()
    {
        var overridden = Environment.GetEnvironmentVariable("KANBANSHIFT_HOME");
        var root = string.IsNullOrWhiteSpace(overridden)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KanbanShift")
            : overridden;
        return new AppPaths(root);
    }

    public void EnsureCreated()
    {
        foreach (var dir in new[] { Root, Data, Extensions, Models, Providers, Runtime, Worktrees, Sessions, Artifacts, Logs })
        {
            Directory.CreateDirectory(dir);
        }
    }
}
