using System.Text;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Events;

namespace KanbanShift.Modules.Automation;

internal sealed partial class AutomationStore
{
    private sealed record Suggestion(string Name, string Event, string? Command = null, bool Script = false,
        int Timeout = 60, int Order = 10, bool Blocking = false, bool RepoRoot = false);

    private static async Task<string> ReadBoundedAsync(string path, CancellationToken ct)
    {
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
        {
            throw new IOException();
        }

        await using var file = File.OpenRead(path);
        if (file.Length > 65536)
        {
            throw new IOException();
        }

        var bytes = new byte[(int)file.Length];
        await file.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        return new UTF8Encoding(false, true).GetString(bytes);
    }

    private async Task<List<Rule>> SuggestionsAsync(string project, CancellationToken ct)
    {
        var root = (await projects.GetAsync(project, ct).ConfigureAwait(false))?.RepoPath;
        if (root is null)
        {
            return [];
        }

        try
        {
            var dir = Path.Combine(root, ".kanbanshift");
            if (!Directory.Exists(dir) || File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
            {
                return [];
            }

            var json = await ReadBoundedAsync(Path.Combine(dir, "hooks.json"), ct).ConfigureAwait(false);
            var entries = JsonSerializer.Deserialize<Suggestion?[]>(json.TrimStart('\uFEFF'), EventEnvelope.Json);
            if (entries is null || entries.Length > 32)
            {
                return [];
            }

            var results = new List<Rule>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in entries)
            {
                if (item?.Name is null || !RuleName().IsMatch(item.Name) || !names.Add(item.Name) ||
                    !Events.Contains(item.Event, StringComparer.Ordinal) || item.Script == (item.Command is not null) ||
                    item.Timeout is < 1 or > 300 || item.Order is < 0 or > 999 ||
                    item.Blocking && !item.Event.StartsWith("Before", StringComparison.Ordinal))
                {
                    return [];
                }

                var source = item.Script ? await ReadBoundedAsync(Path.Combine(dir, item.Name + ".cmd"), ct).ConfigureAwait(false) : item.Command!;
                var command = source.TrimStart('\uFEFF').TrimEnd('\r', '\n');
                if (string.IsNullOrWhiteSpace(command) || command.Length > 16000 || !AllowedCommand(command) ||
                    redactor.Redact(command) != command)
                {
                    continue;
                }

                results.Add(new Rule("hook", item.Name, command, item.Event, "*", "*", item.Order, item.Timeout,
                    item.Blocking, false, item.RepoRoot, Digest(JsonSerializer.Serialize(item) + "\0" + source)));
            }

            return results;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return [];
        }
    }

    // Compare the actual command and every option as well as the source digest. Never execute a path in the repository.
    private async Task InvalidateChangedAsync(List<RuleRow> rows, List<Rule> suggestions, CancellationToken ct)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.Enabled == 1 && Read(row) is { SourceHash: not null } rule && !suggestions.Contains(rule))
            {
                await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition("""
                    UPDATE automation_rules SET enabled=0,trusted_hash=NULL WHERE id=@Id AND version=@Version
                    """, new { row.Id, row.Version }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
                rows[i] = row with { Enabled = 0, TrustedHash = null };
            }
        }
    }
}
