using System.Globalization;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Tickets.Contracts;

namespace KanbanShift.Modules.Git;

internal sealed class Checkpoints(SqliteDatabase database, FingerprintService fingerprints, TimeProvider time) : ICheckpoints, ICheckpointChanges, ITicketRemovalHook
{
    private const int Limit = 50;

    private const string SelectRows = """
        SELECT id AS Id, workspace AS Workspace, commit_sha AS CommitSha, tree AS Tree,
               reason AS Reason, label AS Label, files AS Files, additions AS Additions,
               deletions AS Deletions, created_at AS CreatedAt
        FROM checkpoints
        WHERE ticket_id = @TicketId
        """;

    private const string NewestFirst = "\nORDER BY created_at DESC, rowid DESC";

    private static readonly string[] NoHooks = ["-c", "core.hooksPath=/dev/null"];

    private static readonly Dictionary<string, string> Identity = new()
    {
        ["GIT_AUTHOR_NAME"] = "KanbanShift",
        ["GIT_AUTHOR_EMAIL"] = "kanbanshift@localhost",
        ["GIT_COMMITTER_NAME"] = "KanbanShift",
        ["GIT_COMMITTER_EMAIL"] = "kanbanshift@localhost",
    };

    public async Task<CheckpointDto> SaveAsync(
        string ticketId, string workspacePath, CheckpointReason reason, string? label, CancellationToken ct = default)
    {
        var workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspacePath));
        await EnsureWorkspaceRootAsync(workspace, ct).ConfigureAwait(false);
        var row = await SaveCoreAsync(ticketId, workspace, reason, label, ct).ConfigureAwait(false);
        await RemoveAsync(ticketId, Limit, [row.Id], ct).ConfigureAwait(false);
        return row.ToDto();
    }

    public async Task<IReadOnlyList<CheckpointDto>> ListAsync(string ticketId, CancellationToken ct = default) =>
        [.. (await RowsAsync(ticketId, ct).ConfigureAwait(false)).Select(row => row.ToDto())];

    public async Task<CheckpointDto> RestoreAsync(string ticketId, string checkpointId, CancellationToken ct = default)
    {
        var target = (await RowsAsync(ticketId, ct).ConfigureAwait(false)).FirstOrDefault(r => r.Id == checkpointId)
            ?? throw new GitOperationException("not_found", "This checkpoint does not exist any more.");
        await EnsureWorkspaceRootAsync(target.Workspace, ct).ConfigureAwait(false);
        var gitDir = (await GitRunner.RunCheckedAsync(target.Workspace, ["rev-parse", "--path-format=absolute", "--git-dir"], "not_git", readOnly: true, ct: ct)
            .ConfigureAwait(false)).TrimEnd('\r', '\n');
        EnsureCanRestore(gitDir);
        var before = await SaveCoreAsync(ticketId, target.Workspace, CheckpointReason.Restore, null, ct).ConfigureAwait(false);
        var changes = await DiffAsync(target.Workspace, before.Tree, target.Tree, ct).ConfigureAwait(false);
        EnsureCanRestore(gitDir);
        ct.ThrowIfCancellationRequested();

        // Half a restore would be worse than a slow one, so nothing below is canceled.
        ct = CancellationToken.None;
        if (changes.Length > 0)
        {
            await ApplyAsync(target.Workspace, gitDir, target.Tree, changes, ct).ConfigureAwait(false);
        }

        var actual = await TreeAsync(target.Workspace, ct).ConfigureAwait(false);
        if (!string.Equals(actual, target.Tree, StringComparison.Ordinal))
        {
            var remaining = await DiffAsync(target.Workspace, actual, target.Tree, ct).ConfigureAwait(false);
            throw Incomplete(remaining.Length == 0 ? "." : remaining[0].Path, "the contents differ from the checkpoint");
        }

        await RemoveAsync(ticketId, Limit, [target.Id, before.Id], ct).ConfigureAwait(false);
        return before.ToDto();
    }

    public async Task<WorkspaceChangesDto> ChangesAsync(string ticketId, string id, CancellationToken ct = default)
    {
        var target = (await RowsAsync(ticketId, ct).ConfigureAwait(false)).Find(r => r.Id == id)
            ?? throw new GitOperationException("not_found", "This checkpoint does not exist any more.");
        var now = await TreeAsync(target.Workspace, ct).ConfigureAwait(false);
        var output = await GitRunner.RunCheckedAsync(target.Workspace,
            ["diff", "--raw", "--no-abbrev", "--numstat", "-z", "--find-renames", target.Tree, now, "--"], "diff_failed", readOnly: true, ct: ct).ConfigureAwait(false);
        var changed = GitDiffService.ParseRawNumstat(output).Files;
        static string Spec(string tree, string path) => tree + ":" + path;
        var blobs = await GitRunner.CatFileBatchAsync(target.Workspace,
            [.. changed.SelectMany(f => new[] { Spec(target.Tree, f.OldPath ?? f.Path), Spec(now, f.Path) })],
            GitDiffService.MaxInlineFileBytes, GitDiffService.MaxBatchContentBytes, ct: ct).ConfigureAwait(false);
        var files = changed.Select(f =>
        {
            var before = blobs.GetValueOrDefault(Spec(target.Tree, f.OldPath ?? f.Path));
            var after = blobs.GetValueOrDefault(Spec(now, f.Path));
            string? Text(BatchBlobResult? blob) => f.Binary || blob?.Content is not { } bytes || GitDiffService.IsBinaryBytes(bytes) ? null : GitDiffService.DecodeText(bytes);
            return new WorkspaceFileChangeDto(f.Path, f.OldPath, GitDiffService.MapDiffStatusName(f.Status), FileDiffKind.File, Untracked: false, Staged: false,
                Unstaged: false, f.Binary, TooLarge: before?.TooLarge == true || after?.TooLarge == true,
                ContentOmitted: before?.BudgetExceeded == true || after?.BudgetExceeded == true, f.Additions, f.Deletions, Text(before), Text(after));
        }).ToList();
        return new WorkspaceChangesDto(DiffMode.Current, target.CommitSha, null, null, 0, files.Count, files.Sum(f => f.Additions), files.Sum(f => f.Deletions),
            GitDiffService.MaxBatchContentBytes, blobs.Values.Sum(b => (long)(b.Content?.Length ?? 0)), files);
    }

    public Task OnTicketRemovedAsync(string ticketId, CancellationToken ct = default) => DeleteForTicketAsync(ticketId, ct);

    public Task DeleteForTicketAsync(string ticketId, CancellationToken ct = default) => RemoveAsync(ticketId, keep: 0, [], ct);

    private async Task<List<CheckpointRow>> RowsAsync(string ticketId, CancellationToken ct)
    {
        await using var connection = await database.OpenReadAsync(ct).ConfigureAwait(false);
        return [.. await connection.QueryAsync<CheckpointRow>(new CommandDefinition(SelectRows + NewestFirst, new { TicketId = ticketId }, cancellationToken: ct))
            .ConfigureAwait(false)];
    }

    /// <summary>The caller holds the workspace, so no other checkpoint of it is made meanwhile. Git runs outside the database transaction.</summary>
    private async Task<CheckpointRow> SaveCoreAsync(string ticketId, string workspace, CheckpointReason reason, string? label, CancellationToken ct)
    {
        await RejectLargeUntrackedAsync(workspace, ct).ConfigureAwait(false);
        var tree = await TreeAsync(workspace, ct).ConfigureAwait(false);
        if (reason != CheckpointReason.Restore
            && (await RowsAsync(ticketId, ct).ConfigureAwait(false)).Find(r => r.Workspace == workspace) is { } previous && previous.Tree == tree)
        {
            return previous;
        }

        var head = (await GitRunner.RunCheckedAsync(workspace, ["rev-parse", "--verify", "HEAD^{commit}"], "checkpoint_failed", readOnly: true, ct: ct)
            .ConfigureAwait(false)).Trim();
        var counts = await CountsAsync(workspace, head, tree, ct).ConfigureAwait(false);
        var id = Ulid.NewUlid(time.GetUtcNow());
        var commit = (await GitRunner.RunCheckedAsync(workspace,
            [.. NoHooks, "commit-tree", "--no-gpg-sign", tree, "-p", head, "-m", $"KanbanShift checkpoint {id}"],
            "checkpoint_failed", environment: Identity, ct: ct).ConfigureAwait(false)).Trim();
        var row = new CheckpointRow
        {
            Id = id,
            Workspace = workspace,
            CommitSha = commit,
            Tree = tree,
            Reason = reason.ToString().ToLowerInvariant(),
            Label = label,
            Files = counts.Files,
            Additions = counts.Additions,
            Deletions = counts.Deletions,
            CreatedAt = time.GetUtcNow().ToUnixTimeMilliseconds(),
        };
        await CreateRefAsync(ticketId, row, ct).ConfigureAwait(false);
        await database.WriteAsync((connection, transaction) => connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO checkpoints (id, ticket_id, workspace, commit_sha, tree, reason, label, files, additions, deletions, created_at)
            VALUES (@Id, @TicketId, @Workspace, @CommitSha, @Tree, @Reason, @Label, @Files, @Additions, @Deletions, @CreatedAt)
            """, new
            {
                TicketId = ticketId,
                row.Id,
                row.Workspace,
                row.CommitSha,
                row.Tree,
                row.Reason,
                row.Label,
                row.Files,
                row.Additions,
                row.Deletions,
                row.CreatedAt,
            }, transaction)), CancellationToken.None).ConfigureAwait(false);
        return row;
    }

    /// <summary>The row goes first: a ref without a row is only a little space, a row without its ref is a checkpoint that cannot be restored.</summary>
    private async Task RemoveAsync(string ticketId, int keep, IReadOnlyCollection<string> protectedIds, CancellationToken ct)
    {
        var rows = await RowsAsync(ticketId, ct).ConfigureAwait(false);
        foreach (var row in rows.OrderByDescending(r => protectedIds.Contains(r.Id)).Skip(keep))
        {
            await database.WriteAsync((connection, transaction) => connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM checkpoints WHERE id = @Id", new { row.Id }, transaction, cancellationToken: ct)), ct).ConfigureAwait(false);
            if (Directory.Exists(row.Workspace))
            {
                await DeleteRefAsync(ticketId, row, ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task CreateRefAsync(string ticketId, CheckpointRow row, CancellationToken ct) =>
        await GitRunner.RunCheckedAsync(row.Workspace,
            [.. NoHooks, "update-ref", "--no-deref", RefName(ticketId, row.Id), row.CommitSha, ""],
            "checkpoint_failed", ct: ct).ConfigureAwait(false);

    private static async Task DeleteRefAsync(string ticketId, CheckpointRow row, CancellationToken ct) =>
        await GitRunner.RunCheckedAsync(row.Workspace,
            [.. NoHooks, "update-ref", "--no-deref", "-d", RefName(ticketId, row.Id)],
            "checkpoint_failed", ct: ct).ConfigureAwait(false);

    private static string RefName(string ticketId, string id) => $"refs/kanbanshift/checkpoints/{ticketId}/{id}";

    private Task<string> TreeAsync(string workspace, CancellationToken ct) =>
        fingerprints.WithIndexAsync(workspace, static (tree, _, _) => Task.FromResult(tree), ct);

    private static async Task EnsureWorkspaceRootAsync(string workspace, CancellationToken ct)
    {
        var prefix = await GitRunner.RunCheckedAsync(
            workspace, ["rev-parse", "--show-prefix"], "not_git", readOnly: true, ct: ct).ConfigureAwait(false);

        if (prefix.TrimEnd('\r', '\n').Length != 0 || IsLink(File.GetAttributes(workspace)))
        {
            throw new GitOperationException("not_git", "The workspace must be a Git working tree root.");
        }
    }

    private static async Task RejectLargeUntrackedAsync(string workspace, CancellationToken ct)
    {
        var output = await GitRunner.RunCheckedAsync(workspace,
            ["ls-files", "--others", "--exclude-standard", "-z"], "checkpoint_failed", readOnly: true, ct: ct)
            .ConfigureAwait(false);

        foreach (var path in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var fullPath = WorkspacePath(workspace, path);
            var attributes = Entry(workspace, path);

            if (attributes is { } entry && !IsLink(entry) && !IsDirectory(entry)
                && new FileInfo(fullPath).Length > FingerprintService.LargeUntrackedBytes)
            {
                throw new GitOperationException("too_large", $"Untracked file '{path}' exceeds the checkpoint size limit.");
            }
        }
    }

    private static async Task<(int Files, long Additions, long Deletions)> CountsAsync(
        string workspace, string head, string tree, CancellationToken ct)
    {
        var output = await GitRunner.RunCheckedAsync(workspace,
            ["diff", "--numstat", "-z", "--no-renames", "--no-ext-diff", "--no-textconv", head, tree, "--"],
            "checkpoint_failed", readOnly: true, ct: ct).ConfigureAwait(false);

        var entries = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        long additions = 0;
        long deletions = 0;

        foreach (var entry in entries)
        {
            var fields = entry.Split('\t', 3);
            if (fields[0] != "-")
            {
                additions += long.Parse(fields[0], CultureInfo.InvariantCulture);
                deletions += long.Parse(fields[1], CultureInfo.InvariantCulture);
            }
        }

        return (entries.Length, additions, deletions);
    }

    private static void EnsureCanRestore(string gitDir)
    {
        foreach (var name in new[] { "MERGE_HEAD", "REBASE_HEAD", "rebase-merge", "rebase-apply", "CHERRY_PICK_HEAD", "index.lock" })
        {
            if (ReadAttributes(Path.Combine(gitDir, name)) is not null)
            {
                throw new GitOperationException("restore_blocked", $"Cannot restore a checkpoint while '{name}' exists.");
            }
        }
    }

    private static async Task<(string Status, string Path)[]> DiffAsync(
        string workspace, string from, string to, CancellationToken ct)
    {
        var output = await GitRunner.RunCheckedAsync(workspace,
            ["diff", "--name-status", "-z", "--no-renames", "--no-ext-diff", "--ignore-submodules=none", from, to, "--"],
            "restore_incomplete", readOnly: true, ct: ct).ConfigureAwait(false);

        var fields = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var changes = new (string Status, string Path)[fields.Length / 2];

        for (var index = 0; index < changes.Length; index++)
        {
            changes[index] = (fields[index * 2], fields[index * 2 + 1]);
        }

        return changes;
    }

    private static async Task ApplyAsync(
        string workspace, string gitDir, string tree, (string Status, string Path)[] changes, CancellationToken ct)
    {
        var directories = new HashSet<string>(StringComparer.Ordinal);
        var checkout = new List<string>();

        foreach (var (status, path) in changes)
        {
            var fullPath = WorkspacePath(workspace, path);

            if (status != "D")
            {
                checkout.Add(path);
                continue;
            }

            if (Entry(workspace, path) is not { } entry)
            {
                continue;
            }

            if (IsDirectory(entry) && !IsLink(entry))
            {
                throw Incomplete(path, "the path is a directory");
            }

            RemoveEntry(fullPath, entry);

            for (var parent = Parent(path); parent.Length > 0; parent = Parent(parent))
            {
                directories.Add(parent);
            }
        }

        foreach (var directory in directories.OrderByDescending(path => path.Length))
        {
            var fullPath = WorkspacePath(workspace, directory);
            if (Entry(workspace, directory) is { } entry && IsDirectory(entry) && !IsLink(entry)
                && !Directory.EnumerateFileSystemEntries(fullPath).Any())
            {
                Directory.Delete(fullPath);
            }
        }

        foreach (var (status, path) in changes)
        {
            if (status == "D" || Entry(workspace, path) is not { } entry)
            {
                continue;
            }

            if (status == "A" || (IsDirectory(entry) && !IsLink(entry)))
            {
                throw Incomplete(path, "an existing workspace entry blocks checkout");
            }
        }

        if (checkout.Count == 0)
        {
            return;
        }

        var index = Path.Combine(gitDir, $"ks-checkpoint-{Guid.NewGuid():N}.index");
        var environment = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = index };

        try
        {
            await GitRunner.RunCheckedAsync(workspace, ["read-tree", tree],
                "restore_incomplete", environment: environment, ct: ct).ConfigureAwait(false);

            foreach (var path in checkout)
            {
                if (Entry(workspace, path) is { } entry && IsLink(entry))
                {
                    RemoveEntry(WorkspacePath(workspace, path), entry);
                }
            }

            await CheckoutAsync(workspace, environment, checkout, ct).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(index);
            File.Delete(index + ".lock");
        }
    }

    private static async Task CheckoutAsync(string workspace, Dictionary<string, string> environment, List<string> paths, CancellationToken ct)
    {
        // Windows limits a command line to 32,767 characters.
        const int maxCharacters = 24_000;
        for (var start = 0; start < paths.Count;)
        {
            var end = start;
            for (var characters = 0; end < paths.Count && (end == start || characters + paths[end].Length + 3 < maxCharacters); end++)
            {
                characters += paths[end].Length + 3;
            }

            await GitRunner.RunCheckedAsync(workspace, [.. NoHooks, "-c", "core.longpaths=true", "checkout-index", "-f", "--", .. paths[start..end]],
                "restore_incomplete", environment: environment, ct: ct).ConfigureAwait(false);
            start = end;
        }
    }

    private static FileAttributes? Entry(string workspace, string relative)
    {
        var path = workspace;
        var parts = relative.Split('/');

        for (var index = 0; index < parts.Length; index++)
        {
            path = Path.Combine(path, parts[index]);
            var attributes = ReadAttributes(path);

            if (attributes is null || index == parts.Length - 1)
            {
                return attributes;
            }

            if (IsLink(attributes.Value) || !IsDirectory(attributes.Value))
            {
                throw Incomplete(relative, "a parent path is a link or is not a directory");
            }
        }

        return null;
    }

    private static FileAttributes? ReadAttributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static string WorkspacePath(string workspace, string relative)
    {
        foreach (var part in relative.Split('/'))
        {
            if (part.Length == 0 || part is "." or ".." || part.Equals(".git", StringComparison.OrdinalIgnoreCase)
                || part.Contains('\uFFFD') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || (OperatingSystem.IsWindows() && (part.EndsWith(' ') || part.EndsWith('.'))))
            {
                throw Incomplete(relative, "the path cannot be used safely");
            }
        }

        return Path.Combine(workspace, relative.Replace('/', Path.DirectorySeparatorChar));
    }

    private static string Parent(string relative)
    {
        var separator = relative.LastIndexOf('/');
        return separator < 0 ? "" : relative[..separator];
    }

    private static bool IsLink(FileAttributes attributes) => (attributes & FileAttributes.ReparsePoint) != 0;

    private static bool IsDirectory(FileAttributes attributes) => (attributes & FileAttributes.Directory) != 0;

    private static void RemoveEntry(string path, FileAttributes attributes)
    {
        if (IsDirectory(attributes))
        {
            Directory.Delete(path);
        }
        else
        {
            File.Delete(path);
        }
    }

    private static GitOperationException Incomplete(string path, string reason) =>
        new("restore_incomplete", $"Could not restore '{path}': {reason}.");

    private sealed class CheckpointRow
    {
        public string Id { get; init; } = "";
        public string Workspace { get; init; } = "";
        public string CommitSha { get; init; } = "";
        public string Tree { get; init; } = "";
        public string Reason { get; init; } = "";
        public string? Label { get; init; }
        public int Files { get; init; }
        public long Additions { get; init; }
        public long Deletions { get; init; }
        public long CreatedAt { get; init; }

        public CheckpointDto ToDto() =>
            new(Id, CreatedAt, Enum.Parse<CheckpointReason>(Reason, ignoreCase: true), Label, Files, Additions, Deletions);
    }
}
