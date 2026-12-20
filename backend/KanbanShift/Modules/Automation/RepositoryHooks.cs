using Dapper;

namespace KanbanShift.Modules.Automation;

internal sealed partial class AutomationStore
{
    private async Task InvalidateKindIfNeededAsync(string project, List<RuleRow> rows, string kind, CancellationToken ct)
    {
        if (!rows.Any(r => r.Enabled == 1 && Read(r) is { SourceHash: not null } rule && rule.Kind == kind))
        {
            return;
        }

        var suggestions = await manifestReader.ReadValidAutomationRulesAsync(project, kind, ct).ConfigureAwait(false);
        await InvalidateChangedAsync(rows, kind, suggestions, ct).ConfigureAwait(false);
    }

    // Compare the actual definition and every option as well as the source digest. Never execute a path in the repository.
    private async Task InvalidateChangedAsync(List<RuleRow> rows, string kind, List<Rule> suggestions, CancellationToken ct)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.Enabled == 1 && Read(row) is { SourceHash: not null } rule && rule.Kind == kind && !suggestions.Contains(rule))
            {
                await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition("""
                    UPDATE automation_rules SET enabled=0,trusted_hash=NULL WHERE id=@Id AND version=@Version
                    """, new { row.Id, row.Version }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
                rows[i] = row with { Enabled = 0, TrustedHash = null };
            }
        }
    }
}
