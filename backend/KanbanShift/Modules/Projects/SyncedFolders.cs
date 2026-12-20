namespace KanbanShift.Modules.Projects;

/// <summary>D29: repositories inside OneDrive/Dropbox/Google Drive get a warning (sync conflicts, locked files, slow git).</summary>
public static class SyncedFoldersProbe
{
    private static readonly string[] EnvRoots = ["OneDrive", "OneDriveConsumer", "OneDriveCommercial"];
    private static readonly string[] Markers = [@"\OneDrive\", @"\OneDrive - ", @"\Dropbox\", @"\Google Drive\", @"\My Drive\", @"\iCloudDrive\"];

    public static bool IsSynced(string path, Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        var full = Path.GetFullPath(path).TrimEnd('\\') + "\\";
        foreach (var name in EnvRoots)
        {
            var root = env(name);
            if (!string.IsNullOrWhiteSpace(root) && full.StartsWith(Path.GetFullPath(root).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return Markers.Any(m => full.Contains(m, StringComparison.OrdinalIgnoreCase));
    }
}
