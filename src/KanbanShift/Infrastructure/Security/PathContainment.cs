namespace KanbanShift.Infrastructure.Security;

/// <summary>
/// Workspace path containment that enforces both lexical boundaries and filesystem identity on Windows:
/// every existing directory or file component strictly below <c>root</c> is inspected and any reparse point
/// (directory junction, symbolic link, mount point) is rejected so paths cannot escape the workspace.
/// </summary>
public static class PathContainment
{
    public static string EnsureSafePathInsideRoot(string root, string targetPath, bool allowRoot = true)
    {
        if (!TryResolveInsideRoot(root, targetPath, out var fullPath, allowRoot))
        {
            throw new InvalidOperationException("Path escapes the workspace root or traverses an unsafe link.");
        }

        return fullPath;
    }

    public static bool TryResolveInsideRoot(string root, string? targetPath, out string fullPath, bool allowRoot = true)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(root)
            || string.IsNullOrWhiteSpace(targetPath)
            || root.Contains('\0', StringComparison.Ordinal)
            || targetPath.Contains('\0', StringComparison.Ordinal))
        {
            return false;
        }

        string rootTrimmed;
        string targetTrimmed;
        try
        {
            rootTrimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var combined = Path.IsPathRooted(targetPath) ? targetPath : Path.Combine(rootTrimmed, targetPath);
            targetTrimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(combined));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (string.Equals(targetTrimmed, rootTrimmed, StringComparison.OrdinalIgnoreCase))
        {
            if (!allowRoot)
            {
                return false;
            }

            fullPath = rootTrimmed;
            return true;
        }

        var rootWithSep = rootTrimmed.EndsWith(Path.DirectorySeparatorChar)
            ? rootTrimmed
            : rootTrimmed + Path.DirectorySeparatorChar;
        if (!targetTrimmed.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var relative = targetTrimmed[rootWithSep.Length..];
        var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var current = rootTrimmed;
        foreach (var segment in segments)
        {
            if (segment.Contains(':', StringComparison.Ordinal))
            {
                return false;
            }

            current = Path.Combine(current, segment);
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(current);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return false;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }
        }

        fullPath = targetTrimmed;
        return true;
    }
}
