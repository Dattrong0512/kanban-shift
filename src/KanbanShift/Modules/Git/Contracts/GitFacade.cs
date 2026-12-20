using KanbanShift.Infrastructure.Diagnostics;

namespace KanbanShift.Modules.Git.Contracts;

public sealed record GitInstallation(bool Installed, string? Version, string? Path);

public sealed record RepositoryInfo(string Root, string? CurrentBranch, bool IsBare);

/// <summary>Public facade of the Git module (D21): Git installation detection and repository root lookup.</summary>
public sealed class GitFacade
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static string? ReadCurrentBranch(string repoRoot) =>
        WorkspaceGitCache.TryReadHeadFromDisk(repoRoot, out var branch, out _, out _) ? branch : null;

    public async Task<GitInstallation> DetectAsync(CancellationToken ct = default)
    {
        var r = await CommandProbe.RunAsync("git", ["--version"], Timeout, ct: ct).ConfigureAwait(false);
        if (!r.Found)
        {
            return new GitInstallation(false, null, null);
        }
        // "git version 2.47.1.windows.1" → "2.47.1.windows.1"
        var version = r.Output?.Replace("git version", "", StringComparison.OrdinalIgnoreCase).Trim();
        return new GitInstallation(r.ExitCode == 0, version, r.Path);
    }

    /// <summary>Returns the repository containing <paramref name="path"/>, or null when it is not inside a work tree.</summary>
    public async Task<RepositoryInfo?> FindRepositoryAsync(string path, CancellationToken ct = default)
    {
        if (!Directory.Exists(path))
        {
            return null;
        }

        var top = await CommandProbe.RunAsync("git", ["rev-parse", "--show-toplevel"], Timeout, path, ct).ConfigureAwait(false);
        if (top.ExitCode != 0 || string.IsNullOrWhiteSpace(top.Output))
        {
            return null;
        }

        var root = Path.GetFullPath(top.Output.Split('\n')[0].Trim());
        var branch = await CommandProbe.RunAsync("git", ["branch", "--show-current"], Timeout, root, ct).ConfigureAwait(false);
        return new RepositoryInfo(root, branch.ExitCode == 0 && !string.IsNullOrWhiteSpace(branch.Output) ? branch.Output.Trim() : null, false);
    }
}
