using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Projects.Contracts;

namespace KanbanShift.Modules.Projects;

internal sealed class ProjectsService(
    SqliteDatabase db,
    OutboxSignal outbox,
    GitFacade git,
    TimeProvider time,
    IEnumerable<IProjectRemovalHook>? removalHooks = null) : IProjectsFacade
{
    private sealed record Row(
        string Id,
        string Name,
        string Repo_Path,
        string? Default_Base_Branch,
        long In_Synced_Folder,
        long Created_At,
        long? Last_Opened_At);

    private const string Columns = "id, name, repo_path, default_base_branch, in_synced_folder, created_at, last_opened_at";

    public async Task<IReadOnlyList<ProjectDto>> ListAsync(CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<Row>(new CommandDefinition(
            $"SELECT {Columns} FROM projects WHERE removed_at IS NULL ORDER BY COALESCE(last_opened_at, created_at) DESC", cancellationToken: ct))
            .ConfigureAwait(false);
        var result = new List<ProjectDto>();
        foreach (var r in rows)
        {
            result.Add(await ToDtoAsync(r, ct).ConfigureAwait(false));
        }

        return result;
    }

    public async Task<ProjectDto?> GetAsync(string id, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var row = await c.QuerySingleOrDefaultAsync<Row>(new CommandDefinition(
            $"SELECT {Columns} FROM projects WHERE id = @id AND removed_at IS NULL", new
            {
                id
            }, cancellationToken: ct)).ConfigureAwait(false);
        return row is null ? null : await ToDtoAsync(row, ct).ConfigureAwait(false);
    }

    public async Task<AddProjectResult> AddAsync(string path, string? name = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return Fail("Choose a folder.", "path_required");
        }

        string full;
        try
        {
            full = Path.GetFullPath(path.Trim().Trim('"'));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Fail("That is not a valid Windows path.", "path_invalid");
        }
        if (!Directory.Exists(full))
        {
            return Fail("The folder does not exist.", "path_missing");
        }

        var repo = await git.FindRepositoryAsync(full, ct).ConfigureAwait(false);
        if (repo is null)
        {
            return Fail("This folder is not inside a Git repository. Run `git init` first or pick the repository folder.", "not_git");
        }

        var root = repo.Root.Replace('/', '\\');
        var displayName = string.IsNullOrWhiteSpace(name) ? new DirectoryInfo(root).Name : name.Trim();
        if (displayName.Length > 100)
        {
            displayName = displayName[..100];
        }

        var now = time.GetUtcNow();
        var id = Ulid.NewUlid(now);
        var synced = SyncedFoldersProbe.IsSynced(root);

        var inserted = await db.WriteAsync(async (c, tx) =>
        {
            var exists = await c.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT COUNT(*) FROM projects WHERE repo_path = @root COLLATE NOCASE AND removed_at IS NULL", new
                {
                    root
                }, tx, cancellationToken: ct))
                .ConfigureAwait(false);
            if (exists > 0)
            {
                return false;
            }

            await c.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO projects(id, name, repo_path, default_base_branch, in_synced_folder, created_at, last_opened_at)
                VALUES (@id, @displayName, @root, NULL, @synced, @at, @at)
                """, new
                {
                    id,
                    displayName,
                    root,
                    synced = synced ? 1 : 0,
                    at = now.ToUnixTimeMilliseconds()
                }, tx, cancellationToken: ct))
                .ConfigureAwait(false);
            await EventStore.AppendAsync(c, tx, EventEnvelope.Create(ProjectEvents.Added, new
            {
                id,
                name = displayName
            }, projectId: id, at: now), ct)
                .ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);

        if (!inserted)
        {
            return Fail("This repository is already a project.", "duplicate");
        }

        outbox.Notify();
        return new AddProjectResult(new ProjectDto(id, displayName, root, repo.CurrentBranch, synced, now.ToUnixTimeMilliseconds(),
            now.ToUnixTimeMilliseconds()), null, null);
    }

    public async Task<UpdateProjectResult> UpdateDefaultBaseBranchAsync(string id, string? defaultBaseBranch, CancellationToken ct = default)
    {
        var normalized = string.IsNullOrWhiteSpace(defaultBaseBranch) ? null : defaultBaseBranch.Trim();
        if (normalized is not null && !IsValidBaseBranchRef(normalized))
        {
            return new UpdateProjectResult(null, "Choose a valid branch or remote ref (for example origin/main or main).", "invalid_branch");
        }

        var now = time.GetUtcNow();
        var updated = await db.WriteAsync(async (c, tx) =>
        {
            var n = await c.ExecuteAsync(new CommandDefinition(
                "UPDATE projects SET default_base_branch = @defaultBaseBranch WHERE id = @id AND removed_at IS NULL", new
                {
                    id,
                    defaultBaseBranch = normalized,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            if (n == 1)
            {
                await EventStore.AppendAsync(c, tx, EventEnvelope.Create(ProjectEvents.Updated, new
                {
                    id,
                    defaultBaseBranch = normalized,
                }, projectId: id, at: now), ct).ConfigureAwait(false);
            }

            return n == 1;
        }, ct).ConfigureAwait(false);

        if (!updated)
        {
            return new UpdateProjectResult(null, "Project not found.", "not_found");
        }

        outbox.Notify();
        var dto = await GetAsync(id, ct).ConfigureAwait(false);
        return dto is null
            ? new UpdateProjectResult(null, "Project not found.", "not_found")
            : new UpdateProjectResult(dto, null, null);
    }

    private static bool IsValidBaseBranchRef(string value)
    {
        if (value.Length == 0 || value.Length > 250 || value.StartsWith('-') || value.StartsWith('/') || value.EndsWith('/'))
        {
            return false;
        }

        if (value.Contains("..", StringComparison.Ordinal) || value.Contains("@{", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch) || ch is '\\' or '^' or '~' or ':' or '?' or '*' or '[')
            {
                return false;
            }
        }

        return true;
    }

    public async Task<bool> RemoveAsync(string id, CancellationToken ct = default)
    {
        // Soft-deletes the project row; source files are never deleted.
        var now = time.GetUtcNow();
        var removed = await db.WriteAsync(async (c, tx) =>
        {
            var n = await c.ExecuteAsync(new CommandDefinition(
                "UPDATE projects SET removed_at = @at WHERE id = @id AND removed_at IS NULL", new
                {
                    id,
                    at = now.ToUnixTimeMilliseconds()
                }, tx,
                cancellationToken: ct)).ConfigureAwait(false);
            if (n == 1)
            {
                await EventStore.AppendAsync(c, tx, EventEnvelope.Create(ProjectEvents.Removed, new
                {
                    id
                }, projectId: id, at: now), ct).ConfigureAwait(false);
            }

            return n == 1;
        }, ct).ConfigureAwait(false);
        if (removed)
        {
            outbox.Notify();
            if (removalHooks is not null)
            {
                foreach (var hook in removalHooks)
                {
                    await hook.OnProjectRemovedAsync(id, ct).ConfigureAwait(false);
                }
            }
        }

        return removed;
    }

    public Task<bool> MarkOpenedAsync(string id, CancellationToken ct = default) =>
        db.WriteAsync(async (c, tx) => await c.ExecuteAsync(new CommandDefinition(
            "UPDATE projects SET last_opened_at = @at WHERE id = @id AND removed_at IS NULL",
            new
            {
                id,
                at = time.GetUtcNow().ToUnixTimeMilliseconds()
            }, tx, cancellationToken: ct)).ConfigureAwait(false) == 1, ct);

    private async Task<ProjectDto> ToDtoAsync(Row r, CancellationToken ct)
    {
        var repo = await git.FindRepositoryAsync(r.Repo_Path, ct).ConfigureAwait(false);
        return new ProjectDto(r.Id, r.Name, r.Repo_Path, repo?.CurrentBranch, r.In_Synced_Folder == 1, r.Created_At, r.Last_Opened_At,
            r.Default_Base_Branch);
    }

    private static AddProjectResult Fail(string error, string code) => new(null, error, code);
}
