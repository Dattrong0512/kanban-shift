using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Modules.Sessions;

/// <summary>
/// D44: chats of a project without a ticket. One agent works in the project's own folder. The id of the project decides which folder that is,
/// never its name.
/// </summary>
internal sealed partial class SessionManager
{
    private const string ProjectChatFilter = "project_id = @projectId AND ticket_id IS NULL AND workflow_step IS NULL";

    public async Task<SessionDto> StartForProjectAsync(string projectId, StartProjectSessionRequest request, CancellationToken ct = default)
    {
        var provider = request.Provider ?? throw new SessionException("invalid_request", "Provider is required.");
        var mode = request.Mode ?? AgentMode.Ask;
        var model = ValidateModel(request.Model);
        var effort = ValidateEffort(request.Effort);
        var text = redactor.Redact(ValidateText(request.Text));
        var project = await RequireProjectAsync(projectId, ct).ConfigureAwait(false);
        var caps = RequireCapabilities(provider, mode);
        var approvalMode = await ResolveStartApprovalModeAsync(project.Id, ticketId: null, provider, mode, request.ApprovalMode, request.ConfirmFullAccess, caps, ct)
            .ConfigureAwait(false);
        await EndIdleProjectChatsAsync(project.Id, exceptId: null, ct).ConfigureAwait(false);

        var session = new NewSession(Ulid.NewUlid(time.GetUtcNow()), project.Id, TicketId: null, provider, mode, approvalMode, project.RepoPath, ProjectBrief(project))
        {
            ProfileId = request.ProfileId,
            Model = model,
            Effort = effort,
        };
        await db.WriteAsync(async (c, tx) =>
        {
            await RequireNoOtherProjectChatAsync(c, tx, project.Id, session.Id, ct).ConfigureAwait(false);
            await InsertSessionAsync(c, tx, session, text, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        outbox.Notify();
        await PumpQueueAsync().ConfigureAwait(false);
        return (await GetAsync(session.Id, ct).ConfigureAwait(false))!;
    }

    /// <summary>The chats of a project without a ticket: the active one first, then the latest.</summary>
    public async Task<IReadOnlyList<SessionDto>> ListForProjectAsync(string projectId, CancellationToken ct = default)
    {
        await RequireProjectAsync(projectId, ct).ConfigureAwait(false);
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = (await c.QueryAsync<SessionRow>(new CommandDefinition(
            $"SELECT {SessionColumns} FROM agent_sessions WHERE {ProjectChatFilter} ORDER BY {ActiveThenLatest}", new
            {
                projectId,
            }, cancellationToken: ct)).ConfigureAwait(false)).ToList();
        var list = new List<SessionDto>(rows.Count);
        foreach (var row in rows)
        {
            list.Add(await ToDtoAsync(row, ct).ConfigureAwait(false));
        }

        return list;
    }

    /// <summary>False for a chat of another project, a session of a ticket and a project that was removed.</summary>
    public async Task<bool> IsProjectChatAsync(string projectId, string sessionId, CancellationToken ct = default) =>
        await ReadRowAsync(sessionId, ct).ConfigureAwait(false) is { } row
        && IsProjectChat(row)
        && string.Equals(row.Project_Id, projectId, StringComparison.Ordinal)
        && await projects.GetAsync(projectId, ct).ConfigureAwait(false) is not null;

    /// <summary>Nobody can reach the chat of a removed project any more, so it must not go on working.</summary>
    public async Task StopProjectChatsAsync(string projectId, CancellationToken ct = default)
    {
        List<string> ids;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            ids = [.. await c.QueryAsync<string>(new CommandDefinition(
                $"SELECT id FROM agent_sessions WHERE {ProjectChatFilter} AND status IN @active", new
                {
                    projectId,
                    active = ActiveStatuses,
                }, cancellationToken: ct)).ConfigureAwait(false)];
        }

        foreach (var id in ids)
        {
            await StopAsync(id, ct).ConfigureAwait(false);
        }
    }

    private static bool IsProjectChat(SessionRow row) => row is { Ticket_Id: null, Workflow_Step: null };

    /// <summary>An older chat of a project wakes up: the one that only waits for the user makes room.</summary>
    private async Task MakeRoomForProjectChatAsync(string sessionId, CancellationToken ct)
    {
        if (await ReadRowAsync(sessionId, ct).ConfigureAwait(false) is not { } row || !IsProjectChat(row))
        {
            return;
        }

        await RequireProjectAsync(row.Project_Id, ct).ConfigureAwait(false);
        if (IsTerminal(row.Status))
        {
            await EndIdleProjectChatsAsync(row.Project_Id, sessionId, ct).ConfigureAwait(false);
        }
    }

    private async Task EndIdleProjectChatsAsync(string projectId, string? exceptId, CancellationToken ct)
    {
        List<string> idleIds;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            idleIds = [.. await c.QueryAsync<string>(new CommandDefinition(
                $"SELECT id FROM agent_sessions WHERE {ProjectChatFilter} AND status = 'idle' AND id IS NOT @exceptId", new
                {
                    projectId,
                    exceptId,
                }, cancellationToken: ct)).ConfigureAwait(false)];
        }

        await EndIdleAsync(idleIds, "replaced_by_new_chat", ct).ConfigureAwait(false);
    }

    private static async Task RequireNoOtherProjectChatAsync(SqliteConnection c, SqliteTransaction tx, string projectId, string id, CancellationToken ct)
    {
        var busy = await c.ExecuteScalarAsync<bool>(new CommandDefinition(
            $"SELECT EXISTS(SELECT 1 FROM agent_sessions WHERE {ProjectChatFilter} AND status IN @active AND id <> @id)", new
            {
                projectId,
                active = ActiveStatuses,
                id,
            }, tx, cancellationToken: ct)).ConfigureAwait(false);
        if (busy)
        {
            throw new SessionException("project_busy", "The agent is still working in another chat of this project. Wait for it to finish or stop it first.");
        }
    }

    private async Task<ProjectDto> RequireProjectAsync(string projectId, CancellationToken ct) =>
        await projects.GetAsync(projectId, ct).ConfigureAwait(false) ?? throw new SessionException("not_found", "Project not found.");

    private static string ProjectBrief(ProjectDto project) =>
        $"""
        You are helping in the project "{project.Name}". The working directory is the project's own folder.
        This chat belongs to no ticket. Work alone, answer the user's messages, and change only what they ask for.
        """;
}

internal sealed class ProjectChatRemoval(IServiceProvider services) : IProjectRemovalHook
{
    // Resolved late: the sessions need the Projects facade, which needs its hooks first.
    public Task OnProjectRemovedAsync(string projectId, CancellationToken ct = default) =>
        services.GetRequiredService<SessionManager>().StopProjectChatsAsync(projectId, ct);
}
