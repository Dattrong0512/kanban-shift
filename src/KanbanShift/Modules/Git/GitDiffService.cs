using System.Text;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.Git.Contracts;

namespace KanbanShift.Modules.Git;

/// <summary>
/// Diff in two modes:
/// - Current: HEAD ↔ working tree (staged + unstaged), untracked files listed separately;
/// - Base: merge-base(base, HEAD) ↔ working tree — "everything this branch changes".
/// Never fetches. Files over 1 MB or 5 000 lines only report stats.
/// </summary>
internal sealed class GitDiffService
{
    public const long MaxFileBytes = 1024 * 1024;
    public const int MaxPatchLines = 5000;

    /// <summary>The empty tree object; diffing against it shows everything as added (repository without commits).</summary>
    private const string EmptyTree = "4b825dc642cb6eb9a060e54bf8d69288fbee4904";

    public async Task<DiffSummary> GetSummaryAsync(string repo, DiffMode mode, string? baseRef, CancellationToken ct = default)
    {
        var (baseRevision, label, mergeBase) = await ResolveBaseAsync(repo, mode, baseRef, ct).ConfigureAwait(false);

        var numstat = await GitRunner
            .RunCheckedAsync(repo, ["diff", "--numstat", "-z", "--find-renames", baseRevision, "--"], "diff_failed", readOnly: true, ct: ct)
            .ConfigureAwait(false);

        var nameStatus = await GitRunner
            .RunCheckedAsync(repo, ["diff", "--name-status", "-z", "--find-renames", baseRevision, "--"], "diff_failed", readOnly: true, ct: ct)
            .ConfigureAwait(false);

        var untracked = await ListUntrackedAsync(repo, ct).ConfigureAwait(false);
        var statuses = ParseNameStatus(nameStatus);
        var files = ParseNumstat(numstat)
            .Select(f => f with { Status = statuses.TryGetValue(f.Path, out var s) ? s : 'M' })
            .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new DiffSummary(mode, label, mergeBase, files, untracked);
    }

    public async Task<FileDiff> GetFileDiffAsync(string repo, DiffMode mode, string? baseRef, string path, CancellationToken ct = default)
    {
        var relative = GitRefs.NormalizeRelativePath(repo, path);
        var fullPath = Path.Combine(repo, relative.Replace('/', Path.DirectorySeparatorChar));

        var untracked = await GitRunner
            .RunAsync(repo, ["ls-files", "--others", "--exclude-standard", "--", relative], readOnly: true, literalPathspecs: true, ct: ct)
            .ConfigureAwait(false);

        if (untracked.Ok && untracked.Stdout.Trim().Length > 0)
        {
            return await DiffUntrackedAsync(repo, relative, fullPath, ct).ConfigureAwait(false);
        }

        if (GitRefs.IsNestedRepository(repo, relative))
        {
            var trackedCheck = await GitRunner
                .RunAsync(repo, ["ls-files", "--error-unmatch", "--", relative], readOnly: true, literalPathspecs: true, ct: ct)
                .ConfigureAwait(false);
            return new FileDiff(relative, null, false, false, !trackedCheck.Ok, "", 0, FileDiffKind.NestedRepository);
        }

        if (Directory.Exists(fullPath))
        {
            return new FileDiff(relative, null, false, false, false, "", 0, FileDiffKind.Directory);
        }

        if (File.Exists(fullPath) && new FileInfo(fullPath).Length > MaxFileBytes)
        {
            return new FileDiff(relative, null, false, true, false, "", 0);
        }

        var (baseRevision, _, _) = await ResolveBaseAsync(repo, mode, baseRef, ct).ConfigureAwait(false);

        // Rename detection needs both sides of the pair in the pathspec, so diff the whole tree for this one file's pair.
        var summary = await GitRunner
            .RunCheckedAsync(repo, ["diff", "--name-status", "-z", "--find-renames", baseRevision, "--"], "diff_failed", readOnly: true, ct: ct)
            .ConfigureAwait(false);

        var oldPath = FindRenameSource(summary, relative);
        string[] pathspec = oldPath is null ? [relative] : [oldPath, relative];

        var patch = await GitRunner
            .RunCheckedAsync(repo, ["diff", "--find-renames", "--no-ext-diff", baseRevision, "--", .. pathspec], "diff_failed", readOnly: true,
                literalPathspecs: true, ct: ct)
            .ConfigureAwait(false);

        var binary = patch.Contains("\nBinary files ", StringComparison.Ordinal) || patch.StartsWith("Binary files ", StringComparison.Ordinal);
        var lines = CountLines(patch);

        var isSymlink = patch.Contains("new file mode 120000", StringComparison.Ordinal)
            || patch.Contains("deleted file mode 120000", StringComparison.Ordinal)
            || patch.Contains("old mode 120000", StringComparison.Ordinal)
            || patch.Contains("new mode 120000", StringComparison.Ordinal);
        var kind = isSymlink ? FileDiffKind.Symlink : FileDiffKind.File;

        if (lines > MaxPatchLines)
        {
            return new FileDiff(relative, oldPath, binary, true, false, "", lines, kind);
        }

        return new FileDiff(relative, oldPath, binary, false, false, binary ? "" : patch, lines, kind);
    }

    /// <summary>Default base branch: optional project override, else remote HEAD (e.g. origin/main), else main, else master.</summary>
    public static Task<string> DetectDefaultBaseAsync(string repo, CancellationToken ct) =>
        DetectDefaultBaseAsync(repo, null, ct);

    /// <summary>Default base branch: <paramref name="preferredBase"/> if set and valid in Git, else origin/HEAD, else main, else master.</summary>
    public static async Task<string> DetectDefaultBaseAsync(string repo, string? preferredBase, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(preferredBase))
        {
            var candidate = preferredBase.Trim();
            if (!candidate.StartsWith('-') && candidate.Length <= 250)
            {
                var exists = await GitRunner
                    .RunAsync(repo, ["rev-parse", "--verify", "--quiet", "--end-of-options", candidate + "^{commit}"], readOnly: true, ct: ct)
                    .ConfigureAwait(false);
                if (exists.Ok)
                {
                    return candidate;
                }
            }
        }

        var originHead = await GitRunner
            .RunAsync(repo, ["symbolic-ref", "--quiet", "--short", "refs/remotes/origin/HEAD"], readOnly: true, ct: ct)
            .ConfigureAwait(false);

        if (originHead.Ok && originHead.Stdout.Trim().Length > 0)
        {
            return originHead.Stdout.Trim();
        }

        foreach (var candidate in new[] { "main", "master", "origin/main", "origin/master" })
        {
            var exists = await GitRunner
                .RunAsync(repo, ["rev-parse", "--verify", "--quiet", candidate + "^{commit}"], readOnly: true, ct: ct)
                .ConfigureAwait(false);

            if (exists.Ok)
            {
                return candidate;
            }
        }

        return "main";
    }

    private static async Task<(string Revision, string Label, string? MergeBase)> ResolveBaseAsync(
        string repo, DiffMode mode, string? baseRef, CancellationToken ct)
    {
        var head = await GitRunner.RunAsync(repo, ["rev-parse", "--verify", "--quiet", "HEAD"], readOnly: true, ct: ct).ConfigureAwait(false);

        if (!head.Ok)
        {
            return (EmptyTree, mode == DiffMode.Current ? "HEAD" : baseRef ?? "(no commits)", null);
        }

        if (mode == DiffMode.Current)
        {
            return ("HEAD", "HEAD", null);
        }

        var label = string.IsNullOrWhiteSpace(baseRef) ? await DetectDefaultBaseAsync(repo, ct).ConfigureAwait(false) : baseRef.Trim();
        var baseCommit = await GitRefs.ResolveCommitAsync(repo, label, ct).ConfigureAwait(false);

        var mergeBase = await GitRunner
            .RunCheckedAsync(repo, ["merge-base", baseCommit, "HEAD"], "no_merge_base", readOnly: true, ct: ct)
            .ConfigureAwait(false);

        var sha = mergeBase.Trim();
        return (sha, label, sha);
    }

    private static async Task<IReadOnlyList<string>> ListUntrackedAsync(string repo, CancellationToken ct)
    {
        var output = await GitRunner
            .RunCheckedAsync(repo, ["ls-files", "--others", "--exclude-standard", "-z"], "diff_failed", readOnly: true, ct: ct)
            .ConfigureAwait(false);

        return output.Split('\0', StringSplitOptions.RemoveEmptyEntries).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static async Task<FileDiff> DiffUntrackedAsync(string repo, string relative, string fullPath, CancellationToken ct)
    {
        if (!PathContainment.TryResolveInsideRoot(repo, fullPath, out var safePath, allowRoot: false))
        {
            throw new GitOperationException("invalid_path", "Paths must stay inside the repository.");
        }

        if (Directory.Exists(safePath))
        {
            var dirKind = GitRefs.HasGitMarker(safePath) ? FileDiffKind.NestedRepository : FileDiffKind.Directory;
            return new FileDiff(relative, null, false, false, true, "", 0, dirKind);
        }

        var info = new FileInfo(safePath);

        if (!info.Exists)
        {
            return new FileDiff(relative, null, false, false, true, "", 0);
        }

        if (info.Length > MaxFileBytes)
        {
            return new FileDiff(relative, null, false, true, true, "", 0);
        }

        var bytes = await File.ReadAllBytesAsync(safePath, ct).ConfigureAwait(false);

        if (bytes.AsSpan(0, Math.Min(bytes.Length, 8000)).IndexOf((byte)0) >= 0)
        {
            return new FileDiff(relative, null, true, false, true, "", 0);
        }

        var text = Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n", StringComparison.Ordinal);
        var hasTrailingNewline = text.EndsWith('\n');
        var body = hasTrailingNewline ? text[..^1] : text;
        var lines = text.Length == 0 ? [] : body.Split('\n');

        if (lines.Length > MaxPatchLines)
        {
            return new FileDiff(relative, null, false, true, true, "", lines.Length);
        }

        var sb = new StringBuilder();
        sb.Append("--- /dev/null\n");
        sb.Append("+++ b/").Append(relative).Append('\n');

        if (lines.Length > 0)
        {
            sb.Append("@@ -0,0 +1,").Append(lines.Length).Append(" @@\n");

            foreach (var line in lines)
            {
                sb.Append('+').Append(line).Append('\n');
            }

            if (!hasTrailingNewline)
            {
                sb.Append("\\ No newline at end of file\n");
            }
        }

        var patch = sb.ToString();
        return new FileDiff(relative, null, false, false, true, patch, CountLines(patch));
    }

    /// <summary>numstat -z: "add\tdel\tpath\0" or, for renames, "add\tdel\t\0old\0new\0". Binary files use "-".</summary>
    internal static List<DiffFile> ParseNumstat(string output)
    {
        var files = new List<DiffFile>();
        var parts = output.Split('\0');

        for (var i = 0; i < parts.Length; i++)
        {
            var record = parts[i];

            if (record.Length == 0)
            {
                continue;
            }

            var fields = record.Split('\t', 3);

            if (fields.Length < 3)
            {
                continue;
            }

            var binary = fields[0] == "-";
            _ = int.TryParse(fields[0], out var added);
            _ = int.TryParse(fields[1], out var deleted);

            if (fields[2].Length == 0 && i + 2 < parts.Length)
            {
                var oldPath = parts[++i];
                var newPath = parts[++i];
                files.Add(new DiffFile(newPath, oldPath, 'R', added, deleted, binary));
            }
            else
            {
                files.Add(new DiffFile(fields[2], null, 'M', added, deleted, binary));
            }
        }

        return files;
    }

    /// <summary>name-status -z: "M\0path\0" or "R100\0old\0new\0". Keyed by the new path.</summary>
    internal static Dictionary<string, char> ParseNameStatus(string output)
    {
        var map = new Dictionary<string, char>(StringComparer.Ordinal);
        var parts = output.Split('\0');

        for (var i = 0; i + 1 < parts.Length; i++)
        {
            var code = parts[i];

            if (code.Length == 0)
            {
                continue;
            }

            if (code[0] is 'R' or 'C' && i + 2 < parts.Length)
            {
                map[parts[i + 2]] = code[0];
                i += 2;
            }
            else
            {
                map[parts[i + 1]] = code[0];
                i += 1;
            }
        }

        return map;
    }

    private static string? FindRenameSource(string nameStatus, string path)
    {
        // `-z` records are STATUS\0PATH\0 or, for renames/copies, STATUS\0OLD\0NEW\0; a path starting with "R" is not a status.
        var parts = nameStatus.Split('\0');
        var i = 0;

        while (i < parts.Length && parts[i].Length > 0)
        {
            var status = parts[i];
            var pair = status[0] is 'R' or 'C';

            if (pair && i + 2 < parts.Length && status[0] == 'R' && parts[i + 2] == path)
            {
                return parts[i + 1];
            }

            i += pair ? 3 : 2;
        }

        return null;
    }

    private static int CountLines(string text)
    {
        var count = 0;

        foreach (var ch in text)
        {
            if (ch == '\n')
            {
                count++;
            }
        }

        return count;
    }
}
