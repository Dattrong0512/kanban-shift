using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Infrastructure.Text;
using KanbanShift.Modules.Automation.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace KanbanShift.Modules.Automation;

internal sealed partial class AutomationStore(SqliteDatabase db, IProjectsFacade projects, ProcessLauncher launcher, IHookPolicy policy,
    SecretRedactor redactor, RepositoryManifestReader manifestReader, TimeProvider time) : IAutomation
{
    private static readonly string[] ReadPrefixes = ["get", "list", "search", "read"];
    private static readonly string[] Events =
    [
        "BeforeTicketStart", "BeforeWorkflowStart", "AfterWorkflowComplete", "BeforeStepStart", "AfterStepComplete",
        "BeforeAgentStart", "AfterAgentResponse", "OnPlanRejected", "OnCodeRejected", "OnReworkRequested", "BeforeTesting",
        "AfterTesting", "OnError", "OnSessionCancelled",
    ];

    [GeneratedRegex("^[a-zA-Z][a-zA-Z0-9_-]{0,63}\\z")]
    private static partial Regex RuleName();

    [GeneratedRegex("\\s+")]
    private static partial Regex WhitespaceRuns();

    internal const int MaxSkillDescriptionLength = 160;

    internal static bool IsValidRuleName(string? name) => name is not null && RuleName().IsMatch(name);

    internal static bool IsValidHookEvent(string? eventName) => eventName is not null && Events.Contains(eventName, StringComparer.Ordinal);

    internal static bool HasReadToolPrefix(string name) =>
        ReadPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    internal static string NormalizeSkillDescription(string text) => NormalizeDescription(text);

    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static Rule Read(RuleRow row) => JsonSerializer.Deserialize<Rule>(row.Definition, EventEnvelope.Json)!;

    private async Task<List<RuleRow>> RowsAsync(string project, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return [.. await c.QueryAsync<RuleRow>(new CommandDefinition("""
            SELECT id,definition,version,trusted_hash AS TrustedHash,enabled FROM automation_rules
            WHERE owner IN ('*',@project) ORDER BY owner='*',name
            """, new { project }, cancellationToken: ct)).ConfigureAwait(false)];
    }

    internal sealed record ResolvedRule(
        string Id,
        Rule Rule,
        long Version,
        bool Enabled,
        bool Trusted,
        bool OverridesGlobal)
    {
        public bool Active => Enabled && Trusted;

        public string Scope => Rule.Global ? "global" : "project";
    }

    internal async Task<List<ResolvedRule>> ResolveRulesAsync(string project, string kind, bool readOnly, CancellationToken ct)
    {
        var rows = await RowsAsync(project, ct).ConfigureAwait(false);
        List<Rule>? suggestions = null;
        if (rows.Any(r => r.Enabled == 1 && Read(r) is { SourceHash: not null } rule && rule.Kind == kind))
        {
            suggestions = await manifestReader.ReadValidAutomationRulesAsync(project, kind, ct).ConfigureAwait(false);
            if (!readOnly)
            {
                await InvalidateChangedAsync(rows, kind, suggestions, ct).ConfigureAwait(false);
            }
        }

        var matchingKind = rows
            .Select(r => (Rule: Read(r), Row: r))
            .Where(v => v.Rule.Kind == kind)
            .ToList();

        var globalNames = matchingKind
            .Where(v => v.Rule.Global)
            .Select(v => v.Rule.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var resolved = new List<ResolvedRule>();
        foreach (var (rule, row) in matchingKind.DistinctBy(v => v.Rule.Name, StringComparer.OrdinalIgnoreCase))
        {
            var staleRepoRule = readOnly
                && row.Enabled == 1
                && rule.SourceHash is not null
                && suggestions is not null
                && !suggestions.Contains(rule);

            var enabled = !staleRepoRule && row.Enabled == 1;
            var trusted = !staleRepoRule && row.TrustedHash == Digest(row.Definition);
            var overridesGlobal = !rule.Global && globalNames.Contains(rule.Name);
            resolved.Add(new ResolvedRule(row.Id, rule, row.Version, enabled, trusted, overridesGlobal));
        }

        return [.. resolved.OrderByDescending(v => v.Rule.Global).ThenBy(v => v.Rule.Order)];
    }

    private async Task<List<ResolvedRule>> ActiveAsync(string project, string kind, CancellationToken ct) =>
        [.. (await ResolveRulesAsync(project, kind, readOnly: false, ct).ConfigureAwait(false)).Where(v => v.Active)];

    internal static bool HookMatchesStep(Rule rule, string step) =>
        rule.Step == "*" || string.Equals(rule.Step, step, StringComparison.Ordinal);

    internal static List<ResolvedRule> SelectHooksForEvent(IReadOnlyList<ResolvedRule> hooks, string eventName, string step) =>
        [.. hooks.Where(h => h.Active && string.Equals(h.Rule.Event, eventName, StringComparison.Ordinal) && HookMatchesStep(h.Rule, step))];

    internal static List<ResolvedRule> SelectHooksForStep(IReadOnlyList<ResolvedRule> hooks, string step, IReadOnlySet<string> stepEvents) =>
        [.. hooks.Where(h => stepEvents.Contains(h.Rule.Event) && HookMatchesStep(h.Rule, step))];

    internal async Task<List<ResolvedRule>> ResolveHooksForStepAsync(
        string projectId,
        string step,
        IReadOnlySet<string> stepEvents,
        CancellationToken ct)
    {
        var resolved = await ResolveRulesAsync(projectId, "hook", readOnly: true, ct).ConfigureAwait(false);
        return SelectHooksForStep(resolved, step, stepEvents);
    }

    internal async Task<object> ViewAsync(string project, CancellationToken ct)
    {
        var rows = await RowsAsync(project, ct).ConfigureAwait(false);
        var hookSuggestions = await manifestReader.ReadValidHookRulesAsync(project, ct).ConfigureAwait(false);
        await InvalidateChangedAsync(rows, "hook", hookSuggestions, ct).ConfigureAwait(false);
        await InvalidateKindIfNeededAsync(project, rows, "skill", ct).ConfigureAwait(false);
        await InvalidateKindIfNeededAsync(project, rows, "mcp", ct).ConfigureAwait(false);
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var runs = await c.QueryAsync<HookRun>(new CommandDefinition("""
            SELECT name,event,status,output,at FROM hook_runs WHERE project=@project ORDER BY at DESC,rowid DESC LIMIT 30
            """, new { project }, cancellationToken: ct)).ConfigureAwait(false);
        return new
        {
            events = Events,
            suggestions = hookSuggestions,
            rules = rows.Select(r => new
            {
                r.Id,
                r.Version,
                enabled = r.Enabled == 1,
                hash = Digest(r.Definition),
                trusted = r.TrustedHash == Digest(r.Definition),
                rule = Read(r),
            }),
            runs,
        };
    }

    internal async Task<List<ResolvedRule>> ListProjectRulesForManifestAsync(string project, CancellationToken ct)
    {
        var rows = await RowsAsync(project, ct).ConfigureAwait(false);
        await InvalidateKindIfNeededAsync(project, rows, "hook", ct).ConfigureAwait(false);
        await InvalidateKindIfNeededAsync(project, rows, "skill", ct).ConfigureAwait(false);
        await InvalidateKindIfNeededAsync(project, rows, "mcp", ct).ConfigureAwait(false);

        var result = new List<ResolvedRule>();
        foreach (var row in rows)
        {
            var rule = Read(row);
            if (rule.Global)
            {
                continue;
            }

            var enabled = row.Enabled == 1;
            var trusted = row.TrustedHash == Digest(row.Definition);
            result.Add(new ResolvedRule(row.Id, rule, row.Version, enabled, trusted, false));
        }

        return result;
    }

    internal async Task<string?> TrustRepoRuleAsync(string project, Rule rule, CancellationToken ct)
    {
        var validationError = ValidateRuleShape(rule);
        if (validationError is not null)
        {
            return validationError;
        }

        if (rule.Global || string.IsNullOrWhiteSpace(rule.SourceHash))
        {
            return "Repository manifest rules must be project-scoped with a valid source hash.";
        }

        var definition = JsonSerializer.Serialize(rule, EventEnvelope.Json);
        var hash = Digest(definition);
        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition("""
            INSERT INTO automation_rules VALUES(@id,@owner,@Kind,@Name,@definition,1,@hash,1,@now)
            ON CONFLICT(owner,kind,name) DO UPDATE SET definition=@definition,version=version+1,enabled=1,trusted_hash=@hash,updated_at=@now
            """, new
        {
            id = Ulid.NewUlid(),
            owner = project,
            rule.Kind,
            rule.Name,
            definition,
            hash,
            now = time.GetUtcNow().ToUnixTimeMilliseconds(),
        }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
        return null;
    }

    private string? ValidateRuleShape(Rule rule)
    {
        if (rule.Kind is not ("skill" or "hook" or "mcp") || rule.Name is null || !RuleName().IsMatch(rule.Name) ||
            string.IsNullOrWhiteSpace(rule.Body) || rule.Body.Length > 16000 || redactor.Redact(rule.Body) != rule.Body ||
            rule.Timeout is < 1 or > 300 || rule.Order is < 0 or > 999 || rule.Step is null || rule.Provider is null ||
            (rule.Description is not null && (rule.Description.Length > RepositoryManifestReader.MaxDescriptionLength || redactor.Redact(rule.Description) != rule.Description)))
        {
            return "Enter a short identifier, text without credentials, order 0–999 and timeout 1–300 seconds.";
        }

        if (rule.Kind == "hook" && (!Events.Contains(rule.Event, StringComparer.Ordinal) ||
            rule.Blocking && !rule.Event.StartsWith("Before", StringComparison.Ordinal) || !AllowedCommand(rule.Body)))
        {
            return "Use an allowed inline command. Only Before events can block a step.";
        }

        if (rule.Kind == "mcp" && (rule.Global || !ValidEndpoint(rule.Body) ||
            !ReadPrefixes.Any(prefix => rule.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))))
        {
            return "Enter a project-only HTTPS or loopback MCP endpoint and a read tool name.";
        }

        return null;
    }

    internal async Task<string?> SaveAsync(string project, Rule rule, CancellationToken ct)
    {
        if (ValidateRuleShape(rule) is { } validationError)
        {
            return validationError;
        }

        if (rule.SourceHash is not null && !(await manifestReader.ReadValidAutomationRulesAsync(project, rule.Kind, ct).ConfigureAwait(false)).Contains(rule))
        {
            return "The repository manifest has changed. Refresh and review the latest definition.";
        }

        var definition = JsonSerializer.Serialize(rule, EventEnvelope.Json);
        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition("""
            INSERT INTO automation_rules VALUES(@id,@owner,@Kind,@Name,@definition,1,NULL,0,@now)
            ON CONFLICT(owner,kind,name) DO UPDATE SET definition=@definition,version=version+1,enabled=0,trusted_hash=NULL,updated_at=@now
            """, new
        {
            id = Ulid.NewUlid(),
            owner = rule.Global ? "*" : project,
            rule.Kind,
            rule.Name,
            definition,
            now = time.GetUtcNow().ToUnixTimeMilliseconds(),
        }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
        return null;
    }

    // No mutable script path or shell chaining. Trust applies to the exact inline definition displayed in the UI.
    internal static bool AllowedCommand(string command)
    {
        if (command.IndexOfAny(['\r', '\n', '&', '|', '<', '>', '^', '%', '!', '\0']) >= 0)
        {
            return false;
        }

        var parts = command.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts[0].ToLowerInvariant() switch
        {
            "echo" or "ver" or "dir" => true,
            "git" => parts.Length > 1 && parts[1] is "status" or "diff" or "log" or "rev-parse",
            "dotnet" => parts.Length > 1 && parts[1] is "test" or "build" or "format",
            _ => false,
        };
    }

    internal async Task<bool> ActAsync(string project, string id, RuleAction action, CancellationToken ct)
    {
        var row = (await RowsAsync(project, ct).ConfigureAwait(false)).SingleOrDefault(r => r.Id == id);
        if (row is null || row.Version != action.Version || action.Action is not ("trust" or "disable" or "delete")
            || action.Action == "trust" && action.Hash != Digest(row.Definition))
        {
            return false;
        }

        if (action.Action == "trust" && Read(row) is { SourceHash: not null } rule &&
            !(await manifestReader.ReadValidAutomationRulesAsync(project, rule.Kind, ct).ConfigureAwait(false)).Contains(rule))
        {
            return false;
        }

        var sql = action.Action == "delete" ? "DELETE FROM automation_rules" :
            "UPDATE automation_rules SET enabled=@enabled,trusted_hash=@hash";
        return await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            sql + " WHERE id=@id AND version=@Version AND definition=@Definition", new
            {
                id,
                row.Version,
                row.Definition,
                enabled = action.Action == "trust",
                hash = action.Action == "trust" ? action.Hash : null,
            }, tx, cancellationToken: ct)), ct).ConfigureAwait(false) == 1;
    }

    internal async Task<List<(ResolvedRule Rule, SkillCatalogEntry Entry)>> ResolveSkillsAsync(
        string projectId,
        string stepName,
        string provider,
        bool readOnly,
        CancellationToken ct)
    {
        var skills = await ResolveRulesAsync(projectId, "skill", readOnly, ct).ConfigureAwait(false);
        var entries = new List<(ResolvedRule Rule, SkillCatalogEntry Entry)>();
        foreach (var item in skills)
        {
            if (item.Active && MatchesScope(item.Rule, stepName, provider))
            {
                entries.Add((item, new SkillCatalogEntry(item.Rule.Name, item.Version, ExtractDescription(item.Rule.Body))));
            }
        }

        return entries;
    }

    public async Task<IReadOnlyList<SkillCatalogEntry>> SkillCatalogAsync(string projectId, string stepName, string provider, CancellationToken ct = default)
    {
        var resolved = await ResolveSkillsAsync(projectId, stepName, provider, readOnly: false, ct).ConfigureAwait(false);
        return [.. resolved.Select(r => r.Entry)];
    }

    public async Task<SkillContent?> GetSkillAsync(string projectId, string skillName, string? stepName, string? provider, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(skillName))
        {
            return null;
        }

        var trimmed = skillName.Trim();
        var skills = await ActiveAsync(projectId, "skill", ct).ConfigureAwait(false);
        foreach (var item in skills)
        {
            if (string.Equals(item.Rule.Name, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                if (!MatchesScope(item.Rule, stepName, provider))
                {
                    return null;
                }

                return new SkillContent(item.Rule.Name, item.Version, UntrustedData.Sanitize(item.Rule.Body));
            }
        }

        return null;
    }

    private static bool MatchesScope(Rule rule, string? stepName, string? provider) =>
        MatchesScopeToken(rule.Step, stepName) && MatchesScopeToken(rule.Provider, provider);

    private static bool MatchesScopeToken(string configured, string? candidate)
    {
        if (configured == "*")
        {
            return true;
        }

        if (string.IsNullOrEmpty(candidate))
        {
            return false;
        }

        foreach (var part in configured.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part == "*" || string.Equals(part, candidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Derives a single-line skill description (max 160 chars) from YAML frontmatter <c>description:</c> when present,
    /// or from the first non-empty content line with leading <c>#</c> heading markers removed.
    /// </summary>
    internal static string ExtractDescription(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return string.Empty;
        }

        var normalized = body.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var contentStart = 0;

        if (lines.Length > 0 && lines[0].Trim() == "---")
        {
            var closing = -1;
            for (var i = 1; i < lines.Length; i++)
            {
                var trimmed = lines[i].Trim();
                if (trimmed is "---" or "...")
                {
                    closing = i;
                    break;
                }
            }

            if (closing > 0)
            {
                contentStart = closing + 1;
                var frontmatterDescription = ExtractFrontmatterDescription(lines, 1, closing);
                if (!string.IsNullOrEmpty(frontmatterDescription))
                {
                    return NormalizeDescription(frontmatterDescription);
                }
            }
        }

        for (var i = contentStart; i < lines.Length; i++)
        {
            var candidate = lines[i].Trim();
            if (candidate.Length == 0)
            {
                continue;
            }

            candidate = candidate.TrimStart('#').Trim();
            if (candidate.Length == 0)
            {
                continue;
            }

            return NormalizeDescription(candidate);
        }

        return string.Empty;
    }

    private static string? ExtractFrontmatterDescription(string[] lines, int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            var line = lines[i];
            if (line.Length == 0 || char.IsWhiteSpace(line[0]))
            {
                continue;
            }

            if (!line.StartsWith("description:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var raw = line["description:".Length..].Trim();
            if (raw is "|" or "|-" or "|+" or ">" or ">-" or ">+" || raw.Length == 0)
            {
                var parts = new List<string>();
                for (var j = i + 1; j < end; j++)
                {
                    var next = lines[j];
                    if (next.Length == 0)
                    {
                        continue;
                    }

                    if (!char.IsWhiteSpace(next[0]))
                    {
                        break;
                    }

                    parts.Add(next.Trim());
                }

                return string.Join(' ', parts);
            }

            var continuation = new List<string> { raw };
            for (var j = i + 1; j < end; j++)
            {
                var next = lines[j];
                if (next.Length == 0 || !char.IsWhiteSpace(next[0]))
                {
                    break;
                }

                continuation.Add(next.Trim());
            }

            return UnquoteYamlScalar(string.Join(' ', continuation));
        }

        return null;
    }

    private static string UnquoteYamlScalar(string raw)
    {
        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
        {
            return raw[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal);
        }

        if (raw.Length >= 2 && raw[0] == '\'' && raw[^1] == '\'')
        {
            return raw[1..^1].Replace("''", "'", StringComparison.Ordinal);
        }

        return raw;
    }

    private static string NormalizeDescription(string text)
    {
        var collapsed = WhitespaceRuns().Replace(UntrustedData.Sanitize(text).Trim(), " ");
        if (collapsed.Length <= MaxSkillDescriptionLength)
        {
            return collapsed;
        }

        return collapsed[..(MaxSkillDescriptionLength - 1)].TrimEnd() + "…";
    }

    public async Task<string?> FireAsync(string eventName, AutomationContext context, CancellationToken ct = default)
    {
        var resolved = await ResolveRulesAsync(context.ProjectId, "hook", readOnly: false, ct).ConfigureAwait(false);
        var hooks = SelectHooksForEvent(resolved, eventName, context.Step);
        foreach (var item in hooks)
        {
            var rule = item.Rule;
            var version = item.Version;

            var cwd = rule.RepoRoot ? (await projects.GetAsync(context.ProjectId, ct).ConfigureAwait(false))?.RepoPath : context.Workspace;
            var status = "denied";
            var output = "";
            if (cwd is not null && AllowedCommand(rule.Body) && policy.CanRun(rule.Body, cwd))
            {
                try
                {
                    (status, output) = await ExecuteAsync(rule, eventName, context, cwd, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    status = "failed";
                    output = ex.GetType().Name;
                }
            }

            await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition("""
                INSERT INTO hook_runs VALUES(@id,@project,@ticket,@Name,@eventName,@version,@status,@output,@at)
                """, new
            {
                id = Ulid.NewUlid(),
                project = context.ProjectId,
                ticket = context.TicketId,
                rule.Name,
                eventName,
                version,
                status,
                output = redactor.Redact(output),
                at = time.GetUtcNow().ToUnixTimeMilliseconds(),
            }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
            if (status != "passed" && rule.Blocking)
            {
                return $"Hook {rule.Name} {status}. Review its execution log.";
            }
        }

        return null;
    }

    private async Task<(string Status, string Output)> ExecuteAsync(Rule rule, string eventName, AutomationContext context, string cwd, CancellationToken ct)
    {
        var env = new Dictionary<string, string>
        {
            ["KANBANSHIFT_TICKET_ID"] = context.TicketId,
            ["KANBANSHIFT_STEP"] = context.Step,
            ["KANBANSHIFT_WORKSPACE"] = context.Workspace,
            ["KANBANSHIFT_EVENT"] = eventName,
            ["NoDefaultCurrentDirectoryInExePath"] = "1",
        };
        var command = rule.Body.Trim();
        var exe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var spec = new ProcessSpec(exe, [], cwd, "hook", env, NewProcessGroup: true, RawArguments: $"/d /s /c \"{command}\"");
        await using var process = await launcher.StartAsync(spec, ct).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(rule.Timeout));
        var stdout = CaptureAsync(process.Process.StandardOutput);
        var stderr = CaptureAsync(process.Process.StandardError);
        try
        {
            await process.Process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { eventName, context }, EventEnvelope.Json)).ConfigureAwait(false);
            process.Process.StandardInput.Close();
        }
        catch (IOException)
        {
            // Commands such as echo may already have exited without reading stdin.
        }

        var status = "timeout";
        try
        {
            await process.Process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).WaitAsync(timeout.Token).ConfigureAwait(false);
            status = process.Process.ExitCode == 0 ? "passed" : "failed";
        }
        catch (OperationCanceledException)
        {
            await process.KillAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return (status, "Hook execution timed out.");
        }

        return (status, await stdout.ConfigureAwait(false) + await stderr.ConfigureAwait(false));
    }

    private static async Task<string> CaptureAsync(StreamReader reader)
    {
        var buffer = new char[1024];
        var output = new StringBuilder();
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
        {
            output.Append(buffer, 0, Math.Min(count, 4096 - output.Length));
        }

        return output.ToString();
    }

    internal static bool ValidEndpoint(string endpoint) => Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) &&
        (uri.Scheme == "https" || uri.IsLoopback && uri.Scheme == "http") && uri.UserInfo.Length == 0 &&
        uri.Query.Length == 0 && uri.Fragment.Length == 0 && !uri.Host.EndsWith("atlassian.com", StringComparison.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<string>> ReadToolsAsync(string projectId, CancellationToken ct) =>
        [.. (await ActiveAsync(projectId, "mcp", ct).ConfigureAwait(false)).Select(v => v.Rule.Name)];

    public async Task<string?> CallAsync(string projectId, string toolName, IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        var servers = await ActiveAsync(projectId, "mcp", ct).ConfigureAwait(false);
        var rule = servers.FirstOrDefault(v => v.Rule.Name == toolName)?.Rule;
        if (rule is null)
        {
            return null;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(rule.Timeout));
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        var transport = new HttpClientTransport(new HttpClientTransportOptions { Name = toolName, Endpoint = new Uri(rule.Body) },
            http, loggerFactory: null, ownsHttpClient: false);
        await using var client = await McpClient.CreateAsync(transport, new McpClientOptions(), cancellationToken: timeout.Token).ConfigureAwait(false);
        var tools = await client.ListToolsAsync(cancellationToken: timeout.Token).ConfigureAwait(false);
        var tool = tools.SingleOrDefault(t => t.Name == toolName);
        if (tool?.ProtocolTool.Annotations is not { ReadOnlyHint: true, DestructiveHint: false })
        {
            return null;
        }

        var result = await client.CallToolAsync(toolName, arguments, cancellationToken: timeout.Token).ConfigureAwait(false);
        return result.IsError == true ? null : string.Join('\n', result.Content.OfType<TextContentBlock>().Select(t => t.Text));
    }
}
