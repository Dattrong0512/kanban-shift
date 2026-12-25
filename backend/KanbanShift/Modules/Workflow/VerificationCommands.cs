using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Automation.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Data.Sqlite;

namespace KanbanShift.Modules.Workflow;

/// <summary>
/// D10: verification commands of a project. KanbanShift suggests commands from the repository's build files (deterministic, no LLM);
/// every suggested command stays <c>proposed</c> until the user approves it. Only approved commands run.
/// </summary>
internal sealed class VerificationCommands(
    SqliteDatabase db,
    IProjectsFacade projects,
    IHookPolicy hookPolicy,
    IRepositoryManifestReader manifestReader,
    TimeProvider time) : IVerificationManifestStore
{
    private const string NpmPlaceholder = "no test specified";
    private const string ForbiddenCommandMessage = "This command is blocked by KanbanShift's always-denied command policy (D15/D26).";

    private sealed record Row(string Id, string Name, string Command, string Cwd, long Timeout_S, long Required, string Source, string Status, string? Source_Hash,
        string? Report_Path);

    private sealed record ApprovalRow(string Project_Id, string Name, string Command, string Cwd, long Timeout_S, long Required, string Source, string Status, string? Source_Hash);

    public async Task<IReadOnlyList<VerificationCommandDto>> ListAsync(string projectId, bool approvedOnly = false, CancellationToken ct = default)
    {
        var rows = await LoadRowsWithRevocationAsync(projectId, ct).ConfigureAwait(false);
        return [.. rows
            .Where(r => !approvedOnly || r.Status == "approved")
            .Select(ToDto)];
    }

    public async Task<IReadOnlyList<VerificationManifestCommand>> ListForManifestAsync(string projectId, CancellationToken ct = default)
    {
        var rows = await LoadRowsWithRevocationAsync(projectId, ct).ConfigureAwait(false);
        return [.. rows.Select(r => new VerificationManifestCommand(r.Id, r.Name, r.Command, r.Cwd, (int)r.Timeout_S, r.Required == 1, r.Source, r.Status, r.Source_Hash))];
    }

    private async Task<List<Row>> LoadRowsWithRevocationAsync(string projectId, CancellationToken ct)
    {
        List<Row> rows;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            rows = [.. await c.QueryAsync<Row>(new CommandDefinition(
                """
                SELECT id, name, command, cwd, timeout_s, required, source, status, source_hash, report_path FROM verification_commands
                WHERE project_id = @projectId ORDER BY sort, created_at, rowid
                """, new
                {
                    projectId,
                }, cancellationToken: ct)).ConfigureAwait(false)];
        }

        if (!rows.Any(r => r.Status == "approved" && r.Source_Hash is not null))
        {
            return rows;
        }

        var suggestions = await manifestReader.ReadValidVerificationSuggestionsAsync(projectId, ct).ConfigureAwait(false);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.Status == "approved" && row.Source_Hash is not null && !suggestions.Any(s => MatchesRepoSuggestion(row, s)))
            {
                await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
                    """
                    UPDATE verification_commands SET status = 'proposed', approved_at = NULL
                    WHERE id = @id AND status = 'approved' AND source_hash = @sourceHash
                    """, new
                    {
                        id = row.Id,
                        sourceHash = row.Source_Hash,
                    }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
                rows[i] = row with
                {
                    Status = "proposed",
                };
            }
        }

        return rows;
    }

    private static bool MatchesRepoSuggestion(Row row, RepoVerificationSuggestion suggestion) =>
        string.Equals(row.Name, suggestion.Name, StringComparison.Ordinal)
        && string.Equals(row.Command, suggestion.Command, StringComparison.Ordinal)
        && string.Equals(row.Cwd, suggestion.Cwd, StringComparison.Ordinal)
        && row.Timeout_S == suggestion.TimeoutSeconds
        && (row.Required == 1) == suggestion.Required
        && string.Equals(row.Source_Hash, suggestion.SourceHash, StringComparison.Ordinal);

    private static bool MatchesRepoSuggestion(ApprovalRow row, RepoVerificationSuggestion suggestion) =>
        string.Equals(row.Name, suggestion.Name, StringComparison.Ordinal)
        && string.Equals(row.Command, suggestion.Command, StringComparison.Ordinal)
        && string.Equals(row.Cwd, suggestion.Cwd, StringComparison.Ordinal)
        && row.Timeout_S == suggestion.TimeoutSeconds
        && (row.Required == 1) == suggestion.Required
        && string.Equals(row.Source_Hash, suggestion.SourceHash, StringComparison.Ordinal);

    internal static async Task<IReadOnlyList<VerificationCommandDto>> ListAsync(SqliteConnection c, SqliteTransaction? tx, string projectId,
        bool approvedOnly = false, CancellationToken ct = default)
    {
        var rows = await c.QueryAsync<Row>(new CommandDefinition(
            $"""
             SELECT id, name, command, cwd, timeout_s, required, source, status, source_hash, report_path FROM verification_commands
             WHERE project_id = @projectId {(approvedOnly ? "AND status = 'approved'" : "")} ORDER BY sort, created_at, rowid
             """, new
            {
                projectId,
            }, tx, cancellationToken: ct)).ConfigureAwait(false);
        return [.. rows.Select(ToDto)];
    }

    private static VerificationCommandDto ToDto(Row r) =>
        new(r.Id, r.Name, r.Command, r.Cwd, (int)r.Timeout_S, r.Required == 1, r.Source, r.Status)
        {
            ReportPath = r.Report_Path,
        };

    /// <summary>D11/D27: what the tests ran with. Changing any approved command invalidates earlier results.</summary>
    public static string ConfigHash(IReadOnlyList<VerificationCommandDto> approved) =>
        StepContracts.Hash(string.Join('\n', approved.Select(c => $"{c.Name}\u001f{c.Command}\u001f{c.Cwd}\u001f{c.TimeoutSeconds}\u001f{c.Required}")));

    public async Task<IReadOnlyList<VerificationCommandDto>> DetectAsync(string projectId, CancellationToken ct = default)
    {
        var project = await projects.GetAsync(projectId, ct).ConfigureAwait(false) ?? throw new WorkflowException("not_found", "Project not found.");
        var found = Suggest(project.RepoPath);
        await db.WriteAsync(async (c, tx) =>
        {
            var sort = await c.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT COALESCE(MAX(sort), 0) FROM verification_commands WHERE project_id = @projectId", new
                {
                    projectId,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            foreach (var (name, command, required) in found)
            {
                await c.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO verification_commands(id, project_id, name, command, cwd, timeout_s, required, sort, source, status, created_at)
                    VALUES (@id, @projectId, @name, @command, '', 600, @required, @sort, 'detected', 'proposed', @now)
                    ON CONFLICT(project_id, command, cwd) DO NOTHING
                    """, new
                    {
                        id = Ulid.NewUlid(time.GetUtcNow()),
                        projectId,
                        name,
                        command,
                        required = required ? 1 : 0,
                        sort = ++sort,
                        now = time.GetUtcNow().ToUnixTimeMilliseconds(),
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
        return await ListAsync(projectId, ct: ct).ConfigureAwait(false);
    }

    /// <summary>A command typed by the user is approved by that act.</summary>
    public async Task<VerificationCommandDto> AddAsync(string projectId, VerificationCommandRequest request, CancellationToken ct = default)
    {
        var project = await projects.GetAsync(projectId, ct).ConfigureAwait(false) ?? throw new WorkflowException("not_found", "Project not found.");
        var name = (request.Name ?? "").Trim();
        var command = (request.Command ?? "").Trim();
        var cwd = NormalizeCwd(request.Cwd);
        var timeout = request.TimeoutSeconds ?? 600;
        if (name.Length is 0 or > 80 || command.Length is 0 or > 2000 || command.IndexOfAny(['\r', '\n', '\0']) >= 0 || timeout is < 5 or > 7200)
        {
            throw new WorkflowException("invalid", "Give the command a name, one line of command text and a timeout between 5 s and 2 h.");
        }

        var reportPath = NormalizeReportPath(request.ReportPath);
        if (!hookPolicy.CanRun(command, project.RepoPath))
        {
            throw new WorkflowException("forbidden_command", ForbiddenCommandMessage);
        }

        var id = Ulid.NewUlid(time.GetUtcNow());
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        try
        {
            await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO verification_commands(id, project_id, name, command, cwd, timeout_s, required, sort, source, status, created_at, approved_at,
                    report_path)
                VALUES (@id, @projectId, @name, @command, @cwd, @timeout, @required,
                        (SELECT COALESCE(MAX(sort), 0) + 1 FROM verification_commands WHERE project_id = @projectId), 'user', 'approved', @now, @now,
                        @reportPath)
                """, new
                {
                    id,
                    projectId,
                    name,
                    command,
                    cwd,
                    timeout,
                    required = request.Required == false ? 0 : 1,
                    now,
                    reportPath,
                }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            throw new WorkflowException("duplicate", "This command is already configured.");
        }

        return (await ListAsync(projectId, ct: ct).ConfigureAwait(false)).Single(c => c.Id == id);
    }

    public async Task<VerificationCommandDto> TrustRepoCommandAsync(string projectId, TrustRepoVerificationRequest request, CancellationToken ct = default)
    {
        var project = await projects.GetAsync(projectId, ct).ConfigureAwait(false) ?? throw new WorkflowException("not_found", "Project not found.");
        var name = (request.Name ?? "").Trim();
        var command = (request.Command ?? "").Trim();
        var cwd = NormalizeCwd(request.Cwd);
        var timeout = request.TimeoutSeconds;
        var sourceHash = (request.SourceHash ?? "").Trim();
        if (name.Length is 0 or > 80 || command.Length is 0 or > 2000 || command.IndexOfAny(['\r', '\n', '\0']) >= 0
            || timeout is < 5 or > 7200 || sourceHash.Length == 0)
        {
            throw new WorkflowException("invalid", "Give the command a name, one line of command text, a valid source hash, and a timeout between 5 s and 2 h.");
        }

        if (!hookPolicy.CanRun(command, project.RepoPath))
        {
            throw new WorkflowException("forbidden_command", ForbiddenCommandMessage);
        }

        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        var requiredInt = request.Required ? 1 : 0;
        string savedId;
        try
        {
            savedId = await db.WriteAsync(async (c, tx) =>
            {
                var existing = (await c.QueryAsync<Row>(new CommandDefinition(
                    """
                    SELECT id, name, command, cwd, timeout_s, required, source, status, source_hash, report_path FROM verification_commands
                    WHERE project_id = @projectId ORDER BY sort, created_at, rowid
                    """, new
                    {
                        projectId,
                    }, tx, cancellationToken: ct)).ConfigureAwait(false)).ToList();

                var byCommand = existing.FirstOrDefault(r =>
                    string.Equals(r.Command, command, StringComparison.Ordinal)
                    && string.Equals(r.Cwd, cwd, StringComparison.Ordinal));
                if (byCommand is not null)
                {
                    await c.ExecuteAsync(new CommandDefinition(
                        """
                        UPDATE verification_commands
                        SET name = @name, timeout_s = @timeout, required = @required, source = 'repo', status = 'approved',
                            approved_at = @now, source_hash = @sourceHash
                        WHERE id = @id
                        """, new
                        {
                            id = byCommand.Id,
                            name,
                            timeout,
                            required = requiredInt,
                            now,
                            sourceHash,
                        }, tx, cancellationToken: ct)).ConfigureAwait(false);
                    return byCommand.Id;
                }

                var byRepoName = existing.FirstOrDefault(r =>
                    string.Equals(r.Source, "repo", StringComparison.Ordinal)
                    && string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));
                if (byRepoName is not null)
                {
                    await c.ExecuteAsync(new CommandDefinition(
                        """
                        UPDATE verification_commands
                        SET name = @name, command = @command, cwd = @cwd, timeout_s = @timeout, required = @required,
                            status = 'approved', approved_at = @now, source_hash = @sourceHash
                        WHERE id = @id
                        """, new
                        {
                            id = byRepoName.Id,
                            name,
                            command,
                            cwd,
                            timeout,
                            required = requiredInt,
                            now,
                            sourceHash,
                        }, tx, cancellationToken: ct)).ConfigureAwait(false);
                    return byRepoName.Id;
                }

                var newId = Ulid.NewUlid(time.GetUtcNow());
                await c.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO verification_commands(id, project_id, name, command, cwd, timeout_s, required, sort, source, status, created_at, approved_at, source_hash)
                    VALUES (@id, @projectId, @name, @command, @cwd, @timeout, @required,
                            (SELECT COALESCE(MAX(sort), 0) + 1 FROM verification_commands WHERE project_id = @projectId), 'repo', 'approved', @now, @now, @sourceHash)
                    """, new
                    {
                        id = newId,
                        projectId,
                        name,
                        command,
                        cwd,
                        timeout,
                        required = requiredInt,
                        now,
                        sourceHash,
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                return newId;
            }, ct).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            throw new WorkflowException("duplicate", "This command is already configured.");
        }

        return (await ListAsync(projectId, ct: ct).ConfigureAwait(false)).Single(c => c.Id == savedId);
    }

    public async Task RepinRepoCommandHashAsync(string projectId, string commandId, string newSourceHash, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(newSourceHash))
        {
            return;
        }

        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            UPDATE verification_commands
            SET source_hash = @newSourceHash
            WHERE id = @commandId AND project_id = @projectId AND status = 'approved' AND source_hash IS NOT NULL
            """, new
            {
                commandId,
                projectId,
                newSourceHash = newSourceHash.Trim(),
            }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
    }

    public async Task<bool> ApproveAsync(string id, CancellationToken ct = default)
    {
        ApprovalRow? existing;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            existing = await c.QueryFirstOrDefaultAsync<ApprovalRow>(new CommandDefinition(
                "SELECT project_id, name, command, cwd, timeout_s, required, source, status, source_hash FROM verification_commands WHERE id = @id", new
                {
                    id,
                }, cancellationToken: ct)).ConfigureAwait(false);
        }

        if (existing is null || existing.Status != "proposed")
        {
            return false;
        }

        var project = await projects.GetAsync(existing.Project_Id, ct).ConfigureAwait(false);
        if (!hookPolicy.CanRun(existing.Command, project?.RepoPath ?? ""))
        {
            throw new WorkflowException("forbidden_command", ForbiddenCommandMessage);
        }

        if (existing.Source_Hash is not null)
        {
            var suggestions = await manifestReader.ReadValidVerificationSuggestionsAsync(existing.Project_Id, ct).ConfigureAwait(false);
            if (!suggestions.Any(s => MatchesRepoSuggestion(existing, s)))
            {
                throw new WorkflowException("stale_manifest", "The repository verification manifest changed. Refresh and review the latest command.");
            }
        }

        return await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "UPDATE verification_commands SET status = 'approved', approved_at = @now WHERE id = @id AND status = 'proposed' AND command = @command", new
            {
                id,
                command = existing.Command,
                now = time.GetUtcNow().ToUnixTimeMilliseconds(),
            }, tx, cancellationToken: ct)), ct).ConfigureAwait(false) > 0;
    }

    public async Task<bool> RemoveAsync(string id, CancellationToken ct = default) =>
        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition("DELETE FROM verification_commands WHERE id = @id", new
        {
            id,
        }, tx, cancellationToken: ct)), ct).ConfigureAwait(false) > 0;

    public async Task<bool> IsApprovedAsync(string projectId, VerificationCommandDto command, CancellationToken ct = default)
    {
        Row? row;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            row = await c.QueryFirstOrDefaultAsync<Row>(new CommandDefinition(
                """
                SELECT id, name, command, cwd, timeout_s, required, source, status, source_hash, report_path FROM verification_commands
                WHERE id = @id AND project_id = @projectId AND status = 'approved'
                    AND name = @name AND command = @command AND cwd = @cwd
                    AND timeout_s = @timeout AND required = @required
                """, new
                {
                    id = command.Id,
                    projectId,
                    name = command.Name,
                    command = command.Command,
                    cwd = command.Cwd,
                    timeout = command.TimeoutSeconds,
                    required = command.Required ? 1 : 0,
                }, cancellationToken: ct)).ConfigureAwait(false);
        }

        if (row is null)
        {
            return false;
        }

        if (row.Source_Hash is null)
        {
            return true;
        }

        var suggestions = await manifestReader.ReadValidVerificationSuggestionsAsync(projectId, ct).ConfigureAwait(false);
        if (suggestions.Any(s => MatchesRepoSuggestion(row, s)))
        {
            return true;
        }

        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            UPDATE verification_commands SET status = 'proposed', approved_at = NULL
            WHERE id = @id AND status = 'approved' AND source_hash = @sourceHash
            """, new
            {
                id = row.Id,
                sourceHash = row.Source_Hash,
            }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
        return false;
    }

    /// <summary>A sub-folder of the workspace; never absolute or outside it.</summary>
    private static string NormalizeCwd(string? cwd)
    {
        var value = (cwd ?? "").Trim();
        // "/web" means the folder "web" to Windows users. On macOS it is a full path.
        value = OperatingSystem.IsWindows() ? value.Replace('/', '\\').Trim('\\') : value.Replace('\\', '/').TrimEnd('/');
        if (value.Length == 0 || value == ".")
        {
            return "";
        }

        if (Path.IsPathRooted(value) || value.Split('\\', '/').Any(p => p == ".."))
        {
            throw new WorkflowException("invalid", "The working folder must be inside the workspace.");
        }

        return value;
    }

    /// <summary>A .xml or .trx file or pattern below the command's folder; never absolute or outside it. Null when empty.</summary>
    private static string? NormalizeReportPath(string? path)
    {
        var value = (path ?? "").Trim().Replace('\\', '/');
        if (value.StartsWith("./", StringComparison.Ordinal))
        {
            value = value[2..];
        }

        if (value.Length == 0)
        {
            return null;
        }

        var isReport = value.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || value.EndsWith(".trx", StringComparison.OrdinalIgnoreCase);
        if (value.Length > 260 || !isReport || Path.IsPathRooted(value) || value.IndexOfAny([':', '"', '<', '>', '|', '?', '\r', '\n', '\0']) >= 0
            || value.Split('/').Any(p => p is "" or ".."))
        {
            throw new WorkflowException("invalid", "The report file must be a JUnit .xml or .trx path inside the command's folder. You can use *.");
        }

        return value;
    }

    /// <summary>Root-level build files only; the user can add anything else by hand.</summary>
    internal static List<(string Name, string Command, bool Required)> Suggest(string repo)
    {
        var found = new List<(string, string, bool)>();
        var packageJson = Path.Combine(repo, "package.json");
        if (File.Exists(packageJson))
        {
            var runner = File.Exists(Path.Combine(repo, "pnpm-lock.yaml")) ? "pnpm" : File.Exists(Path.Combine(repo, "yarn.lock")) ? "yarn" : "npm";
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(packageJson));
                if (doc.RootElement.TryGetProperty("scripts", out var scripts) && scripts.ValueKind == JsonValueKind.Object)
                {
                    if (scripts.TryGetProperty("test", out var test) && test.GetString() is { } t && !t.Contains(NpmPlaceholder, StringComparison.Ordinal))
                    {
                        found.Add(("Unit tests", runner == "npm" ? "npm test" : runner + " test", true));
                    }

                    foreach (var script in new[] { "lint", "typecheck" })
                    {
                        if (scripts.TryGetProperty(script, out _))
                        {
                            found.Add((char.ToUpperInvariant(script[0]) + script[1..], $"{runner} run {script}", false));
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Not valid JSON: nothing to suggest from it.
            }
        }

        var solution = Directory.EnumerateFiles(repo, "*.slnx").Concat(Directory.EnumerateFiles(repo, "*.sln")).FirstOrDefault();
        if (solution is not null)
        {
            found.Add((".NET tests", $"dotnet test \"{Path.GetFileName(solution)}\"", true));
        }
        else if (Directory.EnumerateFiles(repo, "*.csproj").Any())
        {
            found.Add((".NET tests", "dotnet test", true));
        }

        if (File.Exists(Path.Combine(repo, "go.mod")))
        {
            found.Add(("Go tests", "go test ./...", true));
        }

        if (File.Exists(Path.Combine(repo, "Cargo.toml")))
        {
            found.Add(("Rust tests", "cargo test", true));
        }

        if (File.Exists(Path.Combine(repo, "pyproject.toml")) || File.Exists(Path.Combine(repo, "pytest.ini")))
        {
            found.Add(("Python tests", "python -m pytest", true));
        }

        return found;
    }
}
