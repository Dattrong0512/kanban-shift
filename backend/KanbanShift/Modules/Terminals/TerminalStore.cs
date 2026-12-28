using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Terminals.Contracts;

namespace KanbanShift.Modules.Terminals;

/// <summary>Persisted metadata record for one interactive terminal session in <c>terminal_sessions</c> (D21, D33).</summary>
internal sealed record TerminalSessionRecord(
    string Id,
    string ProjectId,
    string? TicketId,
    ProviderKind Provider,
    string? ProfileId,
    string? Model,
    string? Effort,
    TerminalRole Role,
    TerminalPermissionMode PermissionMode,
    string? CliSessionId,
    string? ResumedFromSessionId,
    string? ReplacedTerminalId,
    string WorkspacePath,
    string? CodexHomePath,
    TerminalStatus Status,
    int? ExitCode,
    string? ErrorDetail,
    long CreatedAt,
    long? StartedAt,
    long? EndedAt,
    long? HiddenAt,
    TerminalKind Kind = TerminalKind.Agent,
    string? ChatSessionId = null);

/// <summary>
/// Sole SQLite store for <c>terminal_sessions</c> (D21: owned exclusively by <c>Modules/Terminals</c>).
/// D33 hard rule: persists session metadata only — never PTY output bytes or user keystrokes.
/// </summary>
internal sealed class TerminalStore(SqliteDatabase db)
{
    /// <summary>
    /// Internal marker persisted in <c>profile_id</c> for <see cref="TerminalKind.Shell"/> sessions so shell
    /// metadata survives restarts without altering the existing <c>0037_terminal_sessions.sql</c> CHECK constraints.
    /// Mapped back to <c>ProfileId = null</c> on read so callers never observe this sentinel.
    /// </summary>
    internal const string ShellKindProfileMarker = "__kanbanshift_shell__";
    private const string Columns = """
        id, project_id, ticket_id, provider_kind, profile_id, model, effort, role, permission_mode,
        cli_session_id, resumed_from_session_id, replaced_terminal_id, workspace_path, codex_home_path,
        status, exit_code, error_detail, created_at, started_at, ended_at, hidden_at, chat_session_id
        """;

    private sealed record DbRow(
        string Id,
        string Project_Id,
        string? Ticket_Id,
        string Provider_Kind,
        string? Profile_Id,
        string? Model,
        string? Effort,
        string Role,
        string Permission_Mode,
        string? Cli_Session_Id,
        string? Resumed_From_Session_Id,
        string? Replaced_Terminal_Id,
        string Workspace_Path,
        string? Codex_Home_Path,
        string Status,
        long? Exit_Code,
        string? Error_Detail,
        long Created_At,
        long? Started_At,
        long? Ended_At,
        long? Hidden_At,
        string? Chat_Session_Id);

    /// <summary>A chat that starts its CLI again keeps the id of its terminal, so its row is replaced.</summary>
    public Task InsertAsync(TerminalSessionRecord record, CancellationToken ct = default) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            INSERT OR REPLACE INTO terminal_sessions (
                id, project_id, ticket_id, provider_kind, profile_id, model, effort, role, permission_mode,
                cli_session_id, resumed_from_session_id, replaced_terminal_id, workspace_path, codex_home_path,
                status, exit_code, error_detail, created_at, started_at, ended_at, hidden_at, chat_session_id
            )
            VALUES (
                @id, @projectId, @ticketId, @providerKind, @profileId, @model, @effort, @role, @permissionMode,
                @cliSessionId, @resumedFromSessionId, @replacedTerminalId, @workspacePath, @codexHomePath,
                @status, @exitCode, @errorDetail, @createdAt, @startedAt, @endedAt, @hiddenAt, @chatSessionId
            )
            """, new
            {
                id = record.Id,
                projectId = record.ProjectId,
                ticketId = record.TicketId,
                providerKind = ProviderDb(record.Provider),
                profileId = record.Kind == TerminalKind.Shell ? ShellKindProfileMarker : record.ProfileId,
                model = record.Model,
                effort = record.Effort,
                role = RoleDb(record.Role),
                permissionMode = PermissionModeDb(record.PermissionMode),
                cliSessionId = record.CliSessionId,
                resumedFromSessionId = record.ResumedFromSessionId,
                replacedTerminalId = record.ReplacedTerminalId,
                workspacePath = record.WorkspacePath,
                codexHomePath = record.CodexHomePath,
                status = StatusDb(record.Status),
                exitCode = record.ExitCode,
                errorDetail = record.ErrorDetail,
                createdAt = record.CreatedAt,
                startedAt = record.StartedAt,
                endedAt = record.EndedAt,
                hiddenAt = record.HiddenAt,
                chatSessionId = record.ChatSessionId,
            }, tx, cancellationToken: ct)), ct);

    public Task UpdateLifecycleAsync(
        string id,
        TerminalStatus status,
        string? cliSessionId,
        long? startedAt,
        long? endedAt,
        int? exitCode,
        string? errorDetail,
        CancellationToken ct = default) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            UPDATE terminal_sessions
            SET status = @status,
                cli_session_id = COALESCE(@cliSessionId, cli_session_id),
                started_at = COALESCE(@startedAt, started_at),
                ended_at = COALESCE(@endedAt, ended_at),
                exit_code = COALESCE(@exitCode, exit_code),
                error_detail = @errorDetail
            WHERE id = @id
            """, new
            {
                id,
                status = StatusDb(status),
                cliSessionId,
                startedAt,
                endedAt,
                exitCode,
                errorDetail,
            }, tx, cancellationToken: ct)), ct);

    public Task UpdateCliSessionIdAsync(string id, string cliSessionId, CancellationToken ct = default) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "UPDATE terminal_sessions SET cli_session_id = @cliSessionId WHERE id = @id AND cli_session_id IS NULL", new
            {
                id,
                cliSessionId,
            }, tx, cancellationToken: ct)), ct);

    public Task SetHiddenAsync(string id, long? hiddenAt, CancellationToken ct = default) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "UPDATE terminal_sessions SET hidden_at = @hiddenAt WHERE id = @id", new
            {
                id,
                hiddenAt,
            }, tx, cancellationToken: ct)), ct);

    public Task HideAllForTicketAsync(string ticketId, long hiddenAt, CancellationToken ct = default) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "UPDATE terminal_sessions SET hidden_at = COALESCE(hidden_at, @hiddenAt) WHERE ticket_id = @ticketId", new
            {
                ticketId,
                hiddenAt,
            }, tx, cancellationToken: ct)), ct);

    /// <param name="alive">Terminals whose programs went on without the app (D41).</param>
    public Task<int> MarkActiveInterruptedAsync(long now, IReadOnlyCollection<string> alive, CancellationToken ct = default) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            UPDATE terminal_sessions
            SET status = 'interrupted', ended_at = COALESCE(ended_at, @now)
            WHERE status IN ('queued', 'starting', 'running') AND id NOT IN @alive
            """, new
            {
                now,
                alive,
            }, tx, cancellationToken: ct)), ct);

    public async Task<TerminalSessionRecord?> GetAsync(string id, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var row = await c.QuerySingleOrDefaultAsync<DbRow>(new CommandDefinition(
            $"SELECT {Columns} FROM terminal_sessions WHERE id = @id", new
            {
                id,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return row is null ? null : Map(row);
    }

    public async Task<IReadOnlyList<TerminalSessionRecord>> ListVisibleAsync(int limit, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<DbRow>(new CommandDefinition(
            $"""
            SELECT {Columns} FROM terminal_sessions
            WHERE hidden_at IS NULL
            ORDER BY COALESCE(ended_at, started_at, created_at) DESC, created_at DESC, id DESC
            LIMIT @limit
            """, new
            {
                limit = Math.Max(1, limit),
            }, cancellationToken: ct)).ConfigureAwait(false);
        return [.. rows.Select(Map)];
    }

    public async Task<IReadOnlyList<TerminalSessionRecord>> ListForTicketAsync(string ticketId, bool includeHidden, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var sql = includeHidden
            ? $"""
               SELECT {Columns} FROM terminal_sessions
               WHERE ticket_id = @ticketId
               ORDER BY COALESCE(ended_at, started_at, created_at) DESC, created_at DESC, id DESC
               """
            : $"""
               SELECT {Columns} FROM terminal_sessions
               WHERE ticket_id = @ticketId AND hidden_at IS NULL
               ORDER BY COALESCE(ended_at, started_at, created_at) DESC, created_at DESC, id DESC
               """;
        var rows = await c.QueryAsync<DbRow>(new CommandDefinition(sql, new
        {
            ticketId,
        }, cancellationToken: ct)).ConfigureAwait(false);
        return [.. rows.Select(Map)];
    }

    public async Task<HashSet<string>> GetOwnedCliSessionIdsAsync(ProviderKind provider, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var ids = await c.QueryAsync<string>(new CommandDefinition(
            """
            SELECT DISTINCT cli_session_id FROM terminal_sessions
            WHERE provider_kind = @providerKind AND cli_session_id IS NOT NULL
            """, new
            {
                providerKind = ProviderDb(provider),
            }, cancellationToken: ct)).ConfigureAwait(false);
        return new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
    }

    private static TerminalSessionRecord Map(DbRow r)
    {
        var isShell = string.Equals(r.Profile_Id, ShellKindProfileMarker, StringComparison.Ordinal);
        return new TerminalSessionRecord(
            r.Id,
            r.Project_Id,
            r.Ticket_Id,
            ProviderOf(r.Provider_Kind),
            isShell ? null : r.Profile_Id,
            r.Model,
            r.Effort,
            RoleOf(r.Role),
            PermissionModeOf(r.Permission_Mode),
            r.Cli_Session_Id,
            r.Resumed_From_Session_Id,
            r.Replaced_Terminal_Id,
            r.Workspace_Path,
            r.Codex_Home_Path,
            StatusOf(r.Status),
            r.Exit_Code is { } code ? (int)code : null,
            r.Error_Detail,
            r.Created_At,
            r.Started_At,
            r.Ended_At,
            r.Hidden_At,
            isShell ? TerminalKind.Shell : r.Chat_Session_Id is not null ? TerminalKind.Chat : TerminalKind.Agent,
            r.Chat_Session_Id);
    }

    internal static string ProviderDb(ProviderKind kind) => kind switch
    {
        ProviderKind.ClaudeCode => "claudeCode",
        ProviderKind.Codex => "codex",
        ProviderKind.GeminiCli => "geminiCli",
        _ => "claudeCode",
    };

    internal static ProviderKind ProviderOf(string value) => value switch
    {
        "codex" => ProviderKind.Codex,
        "geminiCli" => ProviderKind.GeminiCli,
        _ => ProviderKind.ClaudeCode,
    };

    internal static string RoleDb(TerminalRole role) => role == TerminalRole.Review ? "review" : "code";

    internal static TerminalRole RoleOf(string value) =>
        string.Equals(value, "review", StringComparison.OrdinalIgnoreCase) ? TerminalRole.Review : TerminalRole.Code;

    internal static string PermissionModeDb(TerminalPermissionMode mode) => mode switch
    {
        TerminalPermissionMode.AcceptEdits => "acceptEdits",
        TerminalPermissionMode.BypassPermissions => "bypassPermissions",
        TerminalPermissionMode.FullAccess => "fullAccess",
        TerminalPermissionMode.ReadOnly => "readOnly",
        _ => "default",
    };

    internal static TerminalPermissionMode PermissionModeOf(string value) => value switch
    {
        "acceptEdits" => TerminalPermissionMode.AcceptEdits,
        "bypassPermissions" => TerminalPermissionMode.BypassPermissions,
        "fullAccess" => TerminalPermissionMode.FullAccess,
        "readOnly" => TerminalPermissionMode.ReadOnly,
        _ => TerminalPermissionMode.Default,
    };

    internal static string StatusDb(TerminalStatus status) => status switch
    {
        TerminalStatus.Queued => "queued",
        TerminalStatus.Starting => "starting",
        TerminalStatus.Running => "running",
        TerminalStatus.Exited => "exited",
        TerminalStatus.Stopped => "stopped",
        TerminalStatus.Failed => "failed",
        TerminalStatus.Interrupted => "interrupted",
        _ => "queued",
    };

    internal static TerminalStatus StatusOf(string value) => value switch
    {
        "queued" => TerminalStatus.Queued,
        "starting" => TerminalStatus.Starting,
        "running" => TerminalStatus.Running,
        "exited" => TerminalStatus.Exited,
        "stopped" => TerminalStatus.Stopped,
        "failed" => TerminalStatus.Failed,
        "interrupted" => TerminalStatus.Interrupted,
        _ => TerminalStatus.Interrupted,
    };
}
