using Dapper;
using KanbanShift.Modules.BrowserQa.Contracts;
using Microsoft.Data.Sqlite;

namespace KanbanShift.Modules.BrowserQa;

/// <summary>An application with the references of its secrets, by account id and parameter id.</summary>
internal sealed record StoredQaApplication(string ProjectId, QaApplicationDto App, IReadOnlyDictionary<string, string> SecretIds);

internal sealed partial class QaStore
{
    private sealed record ApplicationRow(string Id, string Project_Id, string Name, string Working_Directory, string Start_Command, string Url,
        string? Login_Path, long Time_Limit_Minutes, long Approved_At);

    private sealed record AccountRow(string Id, string Application_Id, string Name, string Username, string Role, string? Secret_Id);

    private sealed record ParameterRow(string Id, string Application_Id, string Key, string? Value, string? Secret_Id);

    // ================================================================ applications

    public Task<IReadOnlyList<StoredQaApplication>> ApplicationsAsync(string projectId, CancellationToken ct = default) =>
        ReadApplicationsAsync("project_id = @id", projectId, ct);

    public async Task<StoredQaApplication?> ApplicationAsync(string id, CancellationToken ct = default) =>
        (await ReadApplicationsAsync("id = @id", id, ct).ConfigureAwait(false)).SingleOrDefault();

    private async Task<IReadOnlyList<StoredQaApplication>> ReadApplicationsAsync(string where, string id, CancellationToken ct)
    {
        var filter = $"SELECT id FROM qa_applications WHERE {where}";
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        await using var tx = c.BeginTransaction(deferred: true);
        var applications = (await c.QueryAsync<ApplicationRow>(new CommandDefinition(
            $"""
             SELECT id, project_id, name, working_directory, start_command, url, login_path, time_limit_minutes, approved_at
             FROM qa_applications WHERE {where} ORDER BY created_at, rowid
             """, new
            {
                id,
            }, tx, cancellationToken: ct)).ConfigureAwait(false)).ToList();
        var accounts = (await c.QueryAsync<AccountRow>(new CommandDefinition(
            $"SELECT id, application_id, name, username, role, secret_id FROM qa_accounts WHERE application_id IN ({filter}) ORDER BY sort", new
            {
                id,
            }, tx, cancellationToken: ct)).ConfigureAwait(false)).ToLookup(a => a.Application_Id);
        var parameters = (await c.QueryAsync<ParameterRow>(new CommandDefinition(
            $"SELECT id, application_id, key, value, secret_id FROM qa_parameters WHERE application_id IN ({filter}) ORDER BY sort", new
            {
                id,
            }, tx, cancellationToken: ct)).ConfigureAwait(false)).ToLookup(p => p.Application_Id);
        return [.. applications.Select(a => new StoredQaApplication(a.Project_Id,
            new QaApplicationDto(a.Id, a.Name, a.Working_Directory, a.Start_Command, a.Url, a.Login_Path, (int)a.Time_Limit_Minutes, a.Approved_At,
                [.. accounts[a.Id].Select(x => new QaAccountDto(x.Id, x.Name, x.Username, x.Role, x.Secret_Id is not null))],
                [.. parameters[a.Id].Select(x => new QaParameterDto(x.Id, x.Key, x.Value, x.Secret_Id is not null))]),
            accounts[a.Id].Select(x => (x.Id, x.Secret_Id)).Concat(parameters[a.Id].Select(x => (x.Id, x.Secret_Id)))
                .Where(x => x.Secret_Id is not null).ToDictionary(x => x.Id, x => x.Secret_Id!, StringComparer.Ordinal)))];
    }

    /// <summary>Replaces the application with its accounts and parameters. False when the project already has one with this name.</summary>
    public async Task<bool> SaveApplicationAsync(StoredQaApplication stored, CancellationToken ct)
    {
        var app = stored.App;
        try
        {
            await db.WriteAsync(async (c, tx) =>
            {
                await c.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO qa_applications(id, project_id, name, working_directory, start_command, url, login_path, time_limit_minutes, approved_at, created_at)
                    VALUES (@Id, @ProjectId, @Name, @WorkingDirectory, @StartCommand, @Url, @LoginPath, @TimeLimitMinutes, @ApprovedAt, @now)
                    ON CONFLICT(id) DO UPDATE SET name = @Name, working_directory = @WorkingDirectory, start_command = @StartCommand, url = @Url,
                        login_path = @LoginPath, time_limit_minutes = @TimeLimitMinutes, approved_at = @ApprovedAt
                    """, new
                    {
                        app.Id,
                        stored.ProjectId,
                        app.Name,
                        app.WorkingDirectory,
                        app.StartCommand,
                        app.Url,
                        app.LoginPath,
                        app.TimeLimitMinutes,
                        app.ApprovedAt,
                        now = Now(),
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                await c.ExecuteAsync(new CommandDefinition(
                    "DELETE FROM qa_accounts WHERE application_id = @Id; DELETE FROM qa_parameters WHERE application_id = @Id", new
                    {
                        app.Id,
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                foreach (var (account, sort) in app.Accounts.Select((x, i) => (x, i)))
                {
                    await c.ExecuteAsync(new CommandDefinition(
                        """
                        INSERT INTO qa_accounts(id, application_id, name, username, role, secret_id, sort)
                        VALUES (@Id, @application, @Name, @Username, @Role, @secret, @sort)
                        """, new
                        {
                            account.Id,
                            application = app.Id,
                            account.Name,
                            account.Username,
                            account.Role,
                            secret = stored.SecretIds.GetValueOrDefault(account.Id),
                            sort,
                        }, tx, cancellationToken: ct)).ConfigureAwait(false);
                }

                foreach (var (parameter, sort) in app.Parameters.Select((x, i) => (x, i)))
                {
                    await c.ExecuteAsync(new CommandDefinition(
                        "INSERT INTO qa_parameters(id, application_id, key, value, secret_id, sort) VALUES (@Id, @application, @Key, @Value, @secret, @sort)", new
                        {
                            parameter.Id,
                            application = app.Id,
                            parameter.Key,
                            parameter.Value,
                            secret = stored.SecretIds.GetValueOrDefault(parameter.Id),
                            sort,
                        }, tx, cancellationToken: ct)).ConfigureAwait(false);
                }
            }, ct).ConfigureAwait(false);
            return true;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            return false;
        }
    }

    public Task DeleteApplicationAsync(string id, CancellationToken ct) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition("DELETE FROM qa_applications WHERE id = @id", new
        {
            id,
        }, tx, cancellationToken: ct)), ct);
}
