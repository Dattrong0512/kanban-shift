using System.Security.Cryptography;
using System.Text;
using KanbanShift.Modules.Git.Contracts;

namespace KanbanShift.Modules.Git;

/// <summary>
/// The exact changes to existing tests between the code a ticket started from and a workspace fingerprint (D35). A fingerprint is a Git tree,
/// so uncommitted and untracked files are part of the comparison.
/// </summary>
internal static class TestChangeService
{
    private const int MaxPatchFiles = 50;
    private const long MaxSettingsBytes = 1024 * 1024;

    private const string Deleted = "deleted";
    private const string Modified = "modified";
    private const string Renamed = "renamed";

    internal sealed record Entry(string OldMode, string NewMode, string OldBlob, string NewBlob, char Status, string Path, string? OldPath);

    public static async Task<TestChangeSet> GetAsync(string repo, TestChangesRequest request, CancellationToken ct)
    {
        var start = await BaseAsync(repo, request, ct).ConfigureAwait(false);
        var raw = await GitRunner.RunCheckedAsync(repo, ["diff-tree", "-r", "-M", "-z", "--raw", "--no-abbrev", "--end-of-options", start, request.Tree],
            "diff_failed", readOnly: true, ct: ct).ConfigureAwait(false);
        var entries = Parse(raw);
        var settings = entries.Where(e => e.Status != 'A' && !TestFiles.IsTest(e.OldPath ?? e.Path) && TestFiles.MayHoldTestSettings(e.OldPath ?? e.Path)).ToList();
        var blobs = await GitRunner.CatFileBatchAsync(repo,
            [.. settings.SelectMany(e => e.Status == 'D' ? new[] { e.OldBlob } : [e.OldBlob, e.NewBlob])], MaxSettingsBytes, ct: ct).ConfigureAwait(false);

        var files = new List<TestFileChange>();
        foreach (var e in entries.Where(e => e.Status is not ('A' or 'C')))
        {
            var source = e.OldPath ?? e.Path;
            if (TestFiles.IsTest(source)
                || (settings.Contains(e) && TestFiles.TestSettingsChanged(source, Text(blobs, e.OldBlob), e.Status == 'D' ? null : Text(blobs, e.NewBlob))))
            {
                files.Add(new TestFileChange(e.Path, e.OldPath, e.Status switch
                {
                    'D' => Deleted,
                    'R' => Renamed,
                    _ => Modified,
                }, e.OldBlob, e.Status == 'D' ? null : e.NewBlob, e.OldMode == e.NewMode ? null : e.NewMode));
            }
        }

        files.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return new TestChangeSet(start, Hash(files), files);
    }

    /// <summary>Adds the diff of each file. Files beyond the limits keep a null patch.</summary>
    public static async Task<TestChangeSet> WithPatchesAsync(string repo, TestChangeSet changes, string tree, int maxPatchLength, CancellationToken ct)
    {
        if (changes.Files.Count == 0)
        {
            return changes;
        }

        var files = new List<TestFileChange>();
        foreach (var file in changes.Files)
        {
            if (files.Count >= MaxPatchFiles)
            {
                files.Add(file);
                continue;
            }

            var patch = await PatchAsync(repo, changes.BaseSha, tree, file.OldPath is null ? [file.Path] : [file.OldPath, file.Path], ct).ConfigureAwait(false);
            files.Add(file with { Patch = patch.Length > maxPatchLength ? null : patch });
        }

        return changes with { Files = files };
    }

    public static Task<string> PatchAsync(string repo, string start, string tree, IReadOnlyList<string> paths, CancellationToken ct) =>
        GitRunner.RunCheckedAsync(repo,
            ["diff-tree", "-r", "-M", "-p", "--no-ext-diff", "--no-textconv", "--end-of-options", start, tree, "--", .. paths],
            "diff_failed", readOnly: true, literalPathspecs: true, ct: ct);

    /// <summary>
    /// The commit to compare with. The recorded one may be ahead of the branch (a reused workspace) or behind it (after a sync), so both
    /// ends are moved to what the ticket's branch really contains.
    /// </summary>
    private static async Task<string> BaseAsync(string repo, TestChangesRequest request, CancellationToken ct)
    {
        var recorded = await GitRefs.ResolveCommitAsync(repo, request.BaseSha, ct).ConfigureAwait(false);
        var best = await MergeBaseAsync(repo, recorded, ct).ConfigureAwait(false)
                   ?? throw new GitOperationException("no_merge_base", "The ticket branch has no common history with its base.");
        if (string.IsNullOrWhiteSpace(request.BaseBranch))
        {
            return best;
        }

        // A sync may use the local branch or the remote one.
        foreach (var candidate in new[] { request.BaseBranch, "refs/remotes/origin/" + request.BaseBranch })
        {
            string tip;
            try
            {
                tip = await GitRefs.ResolveCommitAsync(repo, candidate, ct).ConfigureAwait(false);
            }
            catch (GitOperationException ex) when (ex.Code is "unknown_ref" or "invalid_ref")
            {
                continue;
            }

            if (await MergeBaseAsync(repo, tip, ct).ConfigureAwait(false) is { } mergeBase && mergeBase != best
                && (await GitRunner.RunAsync(repo, ["merge-base", "--is-ancestor", best, mergeBase], readOnly: true, ct: ct).ConfigureAwait(false)).Ok)
            {
                best = mergeBase;
            }
        }

        return best;
    }

    private static async Task<string?> MergeBaseAsync(string repo, string commit, CancellationToken ct)
    {
        var result = await GitRunner.RunAsync(repo, ["merge-base", commit, "HEAD"], readOnly: true, ct: ct).ConfigureAwait(false);
        return result.Ok && result.Stdout.Trim() is { Length: > 0 } sha ? sha : null;
    }

    /// <summary>Raw format with -z: ":oldmode newmode oldblob newblob status" NUL path NUL, and a second path for a rename or copy.</summary>
    internal static List<Entry> Parse(string raw)
    {
        var parts = raw.Split('\0');
        var result = new List<Entry>();
        for (var i = 0; i + 1 < parts.Length;)
        {
            var head = parts[i].TrimStart(':').Split(' ');
            if (head.Length != 5 || head[4].Length == 0)
            {
                throw new GitOperationException("diff_failed", "Git returned a comparison KanbanShift cannot read.");
            }

            var status = head[4][0];
            if (status is 'R' or 'C')
            {
                result.Add(new Entry(head[0], head[1], head[2], head[3], status, parts[i + 2], parts[i + 1]));
                i += 3;
            }
            else
            {
                result.Add(new Entry(head[0], head[1], head[2], head[3], status, parts[i + 1], null));
                i += 2;
            }
        }

        return result;
    }

    private static string? Text(IReadOnlyDictionary<string, BatchBlobResult> blobs, string blob) =>
        blobs.TryGetValue(blob, out var result) && result.Content is { } content ? Encoding.UTF8.GetString(content) : null;

    private static string Hash(List<TestFileChange> files)
    {
        if (files.Count == 0)
        {
            return "";
        }

        var text = string.Join('\n', files.Select(f => string.Join('\0', f.Status, f.OldPath, f.Path, f.OldBlob, f.NewBlob, f.Mode)));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}
