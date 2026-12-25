namespace KanbanShift.Modules.Git;

/// <summary>
/// Deletes a folder with everything in it, but never what a junction or a symbolic link points to. <c>git worktree remove</c> of some versions
/// follows junctions, so it would empty a shared <c>node_modules</c>.
/// </summary>
internal static class FolderDeletion
{
    private static readonly EnumerationOptions Everything = new() { AttributesToSkip = 0, IgnoreInaccessible = false };

    /// <summary>Tries again until the deadline. False when a program still uses something in the folder.</summary>
    public static async Task<bool> TryDeleteAsync(string folder, long deadline)
    {
        while (true)
        {
            try
            {
                var root = new DirectoryInfo(folder);
                if (root.Exists)
                {
                    DeleteFolder(root);
                }

                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (Environment.TickCount64 >= deadline)
                {
                    return false;
                }

                await Task.Delay(200).ConfigureAwait(false);
            }
        }
    }

    private static void DeleteFolder(DirectoryInfo folder)
    {
        // The ".git" file goes last: what is left of a worktree still names its repository.
        foreach (var entry in folder.EnumerateFileSystemInfos("*", Everything).OrderBy(e => e.Name == ".git").ToList())
        {
            // A cloud folder is a reparse point without a target, and is a normal folder here.
            if (entry is DirectoryInfo child && child.LinkTarget is null)
            {
                DeleteFolder(child);
            }
            else
            {
                DeleteEntry(entry);
            }
        }

        DeleteEntry(folder);
    }

    private static void DeleteEntry(FileSystemInfo entry)
    {
        if (entry.LinkTarget is null && (entry.Attributes & FileAttributes.ReadOnly) != 0)
        {
            entry.Attributes &= ~FileAttributes.ReadOnly;
        }

        if (entry is DirectoryInfo folder)
        {
            folder.Delete(recursive: false);
        }
        else
        {
            entry.Delete();
        }
    }
}
