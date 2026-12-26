namespace KanbanShift.Infrastructure.Hosting;

/// <summary>
/// What the user asked for on the command line (`kanban-shift .` / `kanban-shift C:\repo`), from the first launch or
/// forwarded by a second launch over the instance pipe. The UI offers to add it as a project.
/// </summary>
public sealed class LaunchContext
{
    private string? _pendingProjectPath;
    private string? _desktopExe;

    /// <summary>The program of KanbanShift Desktop that uses this server, so the tray can open its window. Null in Browser Mode.</summary>
    public string? DesktopExe => Volatile.Read(ref _desktopExe) is { } path && File.Exists(path) ? path : null;

    public void UseDesktop(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path))
        {
            Volatile.Write(ref _desktopExe, path);
        }
    }

    public string? PendingProjectPath => Volatile.Read(ref _pendingProjectPath);

    public void SuggestProject(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            Volatile.Write(ref _pendingProjectPath, Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
        }
    }

    public void ClearSuggestion(string? path = null)
    {
        if (path is null || string.Equals(path, PendingProjectPath, StringComparison.OrdinalIgnoreCase))
        {
            Volatile.Write(ref _pendingProjectPath, null);
        }
    }
}
