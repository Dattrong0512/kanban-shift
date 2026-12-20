using KanbanShift.Infrastructure.Security;

namespace KanbanShift.Modules.Git;

/// <summary>Validation for user-supplied refs and paths before they reach git's argument list.</summary>
internal static class GitRefs
{
    public static async Task<string> ValidateBranchNameAsync(string repo, string? name, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name) || name.StartsWith('-') || name.Length > 250)
        {
            throw new GitOperationException("invalid_branch", "That is not a valid branch name.");
        }

        var result = await GitRunner.RunAsync(repo, ["check-ref-format", "--branch", name], readOnly: true, ct: ct).ConfigureAwait(false);

        if (!result.Ok)
        {
            throw new GitOperationException("invalid_branch", $"'{name}' is not a valid branch name.");
        }

        return name;
    }

    /// <summary>Resolves a ref (branch, remote branch, tag, sha) to a commit; rejects option-looking input.</summary>
    public static async Task<string> ResolveCommitAsync(string repo, string? reference, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reference) || reference.StartsWith('-') || reference.Length > 250)
        {
            throw new GitOperationException("invalid_ref", "That is not a valid branch or commit.");
        }

        var result = await GitRunner
            .RunAsync(repo, ["rev-parse", "--verify", "--quiet", "--end-of-options", reference + "^{commit}"], readOnly: true, ct: ct)
            .ConfigureAwait(false);

        if (!result.Ok)
        {
            throw new GitOperationException("unknown_ref", $"'{reference}' does not exist in this repository.");
        }

        return result.Stdout.Trim();
    }

    /// <summary>Repository-relative path using '/' separators; throws when it escapes the repository or traverses a reparse point.</summary>
    public static string NormalizeRelativePath(string repo, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith('-') || Path.IsPathRooted(path) || path.Contains('\0', StringComparison.Ordinal))
        {
            throw new GitOperationException("invalid_path", "Paths must be relative to the repository.");
        }

        if (!PathContainment.TryResolveInsideRoot(repo, path, out var full, allowRoot: false))
        {
            throw new GitOperationException("invalid_path", "Paths must stay inside the repository.");
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo));
        return Path.GetRelativePath(root, full).Replace('\\', '/');
    }

    /// <summary>True when <paramref name="directoryPath"/> is an existing directory containing a <c>.git</c> directory or file.</summary>
    public static bool HasGitMarker(string directoryPath)
    {
        if (!Directory.Exists(directoryPath))
        {
            return false;
        }

        var marker = Path.Combine(directoryPath, ".git");
        return Directory.Exists(marker) || File.Exists(marker);
    }

    /// <summary>True when <paramref name="relativePath"/> resolves inside <paramref name="repo"/> to a nested Git repository.</summary>
    public static bool IsNestedRepository(string repo, string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
        {
            return false;
        }

        if (!PathContainment.TryResolveInsideRoot(repo, relativePath, out var full, allowRoot: false))
        {
            return false;
        }

        return HasGitMarker(full);
    }

    /// <summary>True when <paramref name="relativePath"/> is a nested Git repository or sits inside one below <paramref name="repo"/>.</summary>
    public static bool IsInsideNestedRepository(string repo, string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
        {
            return false;
        }

        if (!PathContainment.TryResolveInsideRoot(repo, relativePath, out var full, allowRoot: false))
        {
            return false;
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo));
        var current = full;

        while (!string.IsNullOrEmpty(current) && !string.Equals(current, root, StringComparison.OrdinalIgnoreCase))
        {
            if (HasGitMarker(current))
            {
                return true;
            }

            current = Path.GetDirectoryName(current);
        }

        return false;
    }
}
