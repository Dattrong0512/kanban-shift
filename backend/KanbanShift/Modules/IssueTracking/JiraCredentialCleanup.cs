using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using KanbanShift.Infrastructure.Credentials;
using KanbanShift.Infrastructure.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.IssueTracking;

/// <summary>Credential Manager is shared by all data directories. Only remove credentials this database created.</summary>
internal sealed class JiraCredentialCleanup(SqliteDatabase db, CredentialStore store, ILogger<JiraCredentialCleanup> log) : IHostedService
{
    private readonly string _owner = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(db.DatabasePath.ToUpperInvariant())));

    public Task TrackAsync(string id, string kind, CancellationToken ct) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "INSERT INTO jira_credential_owners(owner, connection_id, kind) VALUES (@owner, @id, @kind)",
            new { owner = _owner, id, kind }, tx, cancellationToken: ct)), ct);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await using var read = await db.OpenReadAsync(cancellationToken).ConfigureAwait(false);
        var orphans = await read.QueryAsync<(string Id, string Kind)>(new CommandDefinition(
            """
            SELECT connection_id, kind FROM jira_credential_owners AS o
            WHERE owner = @owner AND NOT EXISTS (SELECT 1 FROM jira_connections WHERE id = o.connection_id)
            """, new { owner = _owner }, cancellationToken: cancellationToken)).ConfigureAwait(false);
        foreach (var (id, kind) in orphans)
        {
            try
            {
                store.Delete(kind, id);
            }
            catch (Win32Exception ex)
            {
                log.LogWarning("Could not remove an unused Jira credential (Windows error {Code}).", ex.NativeErrorCode);
                continue;
            }

            await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
                "DELETE FROM jira_credential_owners WHERE owner = @owner AND connection_id = @id",
                new { owner = _owner, id }, tx, cancellationToken: cancellationToken)), cancellationToken).ConfigureAwait(false);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
