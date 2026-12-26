using System.Globalization;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Git;

/// <summary>News from the pull requests of a project: opened, a failed check, a conflict.</summary>
internal sealed class PullRequestNews(SqliteDatabase db) : INewsSource
{
    private sealed record Row(string Ticket_Id, string Branch, string Provider, string Host, string Snapshot);

    public async Task<IReadOnlyList<NewsItem>> NewsAsync(string projectId, long until, int limit, CancellationToken ct) =>
        [.. (await ReadAsync(projectId, ct).ConfigureAwait(false))
            .Select(p => (p.Row, p.Pull, At: Time(p.Pull.CreatedAt)))
            .Where(p => p.At is { } at && at <= until)
            .OrderByDescending(p => p.At).Take(limit)
            .Select(p => new NewsItem($"pr:{p.Row.Ticket_Id}:{p.Pull.Number}", p.At!.Value, p.Row.Ticket_Id, null, null, NewsKind.Git,
                $"{Name(p.Pull)} opened: {p.Pull.Title}"))];

    public async Task<IReadOnlyList<NeedItem>> NeedsAsync(string projectId, CancellationToken ct)
    {
        List<NeedItem> needs = [];
        foreach (var (row, pull) in await ReadAsync(projectId, ct).ConfigureAwait(false))
        {
            if (pull.State is not ("Open" or "Draft"))
            {
                continue;
            }

            var since = Time(pull.UpdatedAt) ?? Time(pull.CreatedAt) ?? 0;
            if (pull.HasConflicts)
            {
                needs.Add(new NeedItem($"pr:{row.Ticket_Id}:{pull.Number}:conflict:{pull.Head}", since, row.Ticket_Id, NeedKind.Conflict, $"{Name(pull)} has conflicts."));
            }

            if (pull.Checks == "Failed")
            {
                var failed = pull.Failed is [var first, ..] ? $": {first.Name}" : "";
                needs.Add(new NeedItem($"pr:{row.Ticket_Id}:{pull.Number}:ci:{pull.Head}", since, row.Ticket_Id, NeedKind.CiFailed, $"A check of {Name(pull)} failed{failed}."));
            }
        }

        return needs;
    }

    private async Task<List<(Row Row, PullSnapshot Pull)>> ReadAsync(string projectId, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<Row>(new CommandDefinition(
            "SELECT ticket_id, branch, provider, host, snapshot FROM ticket_pull_requests WHERE project_id = @projectId", new
            {
                projectId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return [.. rows.Select(r => (r, PullRequestTracker.Deserialize(r.Snapshot, r.Provider, r.Host))).Where(p => p.Item2.Number is not null)];
    }

    private static string Name(PullSnapshot pull) => pull.Provider == "gitlab" ? $"Merge request !{pull.Number}" : $"Pull request #{pull.Number}";

    private static long? Time(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at.ToUnixTimeMilliseconds() : null;
}
