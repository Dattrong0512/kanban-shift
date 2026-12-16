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
}
