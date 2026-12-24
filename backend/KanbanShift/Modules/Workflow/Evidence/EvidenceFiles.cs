using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Security;

namespace KanbanShift.Modules.Workflow.Evidence;

/// <summary>What one entry below the evidence root holds. <paramref name="Key"/> is its relative path with forward slashes.</summary>
internal sealed record EvidenceFolder(string Key, int Files, long SizeBytes, int Links);

internal sealed record EvidenceDeletion(int DeletedFiles, long DeletedBytes, int FailedFiles, string? Reason);

/// <summary>
/// Reads and deletes files below the evidence root and nowhere else. Every path comes from the folder listing, is resolved again right
/// before it is deleted, and links are never followed: a link is left where it is and reported.
/// </summary>
internal sealed class EvidenceFiles(AppPaths paths, string root)
{
    private static readonly EnumerationOptions OneLevel = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
    };

    /// <summary>False when the evidence folder itself is a link or lies outside the app data folder.</summary>
    public bool IsSafe => PathContainment.TryResolveInsideRoot(paths.Artifacts, root, out _, allowRoot: false);

    /// <summary>The run folders (ticket\run), plus files that lie where no run folder can be.</summary>
    public List<EvidenceFolder> Scan()
    {
        var found = new List<EvidenceFolder>();
        if (!IsSafe || !Directory.Exists(root))
        {
            return found;
        }

        foreach (var top in Entries(root))
        {
            if (IsLink(top))
            {
                found.Add(new EvidenceFolder(top.Name, 0, 0, 1));
                continue;
            }

            if (top is FileInfo file)
            {
                found.Add(new EvidenceFolder(top.Name, 1, SizeOf(file), 0));
                continue;
            }

            found.AddRange(Entries(top.FullName).Select(entry => Measure($"{top.Name}/{entry.Name}", entry)));
        }

        return found;
    }

    /// <summary>Deletes one entry of <see cref="Scan"/>. A missing file counts as gone, a locked one as failed.</summary>
    public EvidenceDeletion Delete(string key)
    {
        if (!TryResolve(key, out var path))
        {
            return new EvidenceDeletion(0, 0, 1, "The path is not a plain folder inside the evidence folder.");
        }

        var state = new DeleteState();
        if (File.Exists(path))
        {
            DeleteFile(new FileInfo(path), state);
        }
        else if (Directory.Exists(path))
        {
            DeleteTree(new DirectoryInfo(path), state);
        }

        return new EvidenceDeletion(state.Files, state.Bytes, state.Failed, state.Reason);
    }

    /// <summary>Removes the ticket's folder when nothing is left in it.</summary>
    public void RemoveIfEmpty(string key)
    {
        if (TryResolve(key, out var path))
        {
            RemoveEmptyDirectory(path);
        }
    }

    /// <summary>True when the recorded path still names a file inside this run's own folder.</summary>
    public bool Exists(string runKey, string relativePath) =>
        TryResolve(runKey, out var runFolder)
        && PathContainment.TryResolveInsideRoot(root, relativePath, out var file, allowRoot: false)
        && PathContainment.TryResolveInsideRoot(runFolder, file, out _, allowRoot: false)
        && File.Exists(file);

    private bool TryResolve(string key, out string path)
    {
        path = "";
        return IsSafe
            && !Path.IsPathRooted(key)
            && key.Split('/', '\\').All(part => part.Length > 0 && part is not ("." or ".."))
            && PathContainment.TryResolveInsideRoot(root, key, out path, allowRoot: false);
    }

    private static EvidenceFolder Measure(string key, FileSystemInfo entry)
    {
        var files = 0;
        var links = 0;
        long bytes = 0;
        var pending = new Stack<FileSystemInfo>([entry]);
        while (pending.TryPop(out var next))
        {
            if (IsLink(next))
            {
                links++;
            }
            else if (next is FileInfo file)
            {
                files++;
                bytes += SizeOf(file);
            }
            else
            {
                foreach (var child in Entries(next.FullName))
                {
                    pending.Push(child);
                }
            }
        }

        return new EvidenceFolder(key, files, bytes, links);
    }

    private void DeleteTree(DirectoryInfo folder, DeleteState state)
    {
        if (IsLink(folder))
        {
            state.Fail("A link was left in place. KanbanShift does not follow links.");
            return;
        }

        foreach (var entry in Entries(folder.FullName))
        {
            // Resolved again for each entry: a folder that was swapped for a link since the listing is refused here.
            if (!PathContainment.TryResolveInsideRoot(root, entry.FullName, out _, allowRoot: false))
            {
                state.Fail("A link was left in place. KanbanShift does not follow links.");
            }
            else if (entry is FileInfo file)
            {
                DeleteFile(file, state);
            }
            else
            {
                DeleteTree((DirectoryInfo)entry, state);
            }
        }

        RemoveEmptyDirectory(folder.FullName);
    }

    private static void DeleteFile(FileInfo file, DeleteState state)
    {
        var size = SizeOf(file);
        try
        {
            if (file.IsReadOnly)
            {
                file.IsReadOnly = false;
            }

            file.Delete();
            state.Files++;
            state.Bytes += size;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Already gone.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            state.Fail("Another program has the file open, or access was denied. Close it and try again.");
        }
    }

    private static void RemoveEmptyDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not empty (a locked file or a link stayed) or in use: an empty folder does no harm.
        }
    }

    private static List<FileSystemInfo> Entries(string folder)
    {
        try
        {
            return [.. new DirectoryInfo(folder).EnumerateFileSystemInfos("*", OneLevel)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool IsLink(FileSystemInfo entry) => (entry.Attributes & FileAttributes.ReparsePoint) != 0;

    private static long SizeOf(FileInfo file)
    {
        try
        {
            return file.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private sealed class DeleteState
    {
        public int Files { get; set; }

        public long Bytes { get; set; }

        public int Failed { get; private set; }

        public string? Reason { get; private set; }

        public void Fail(string reason)
        {
            Failed++;
            Reason ??= reason;
        }
    }
}
