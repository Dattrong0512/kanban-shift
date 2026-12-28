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
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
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
        "BeforeWorkerWorktree", "BeforeWorkerSession",
    ];

    [GeneratedRegex("^[a-zA-Z][a-zA-Z0-9_-]{0,63}\\z")]
    private static partial Regex RuleName();

    [GeneratedRegex("\\s+")]
    private static partial Regex WhitespaceRuns();

    internal const int MaxSkillDescriptionLength = 160;
    internal const string AllowedInlineCommandsList = "echo, dir, ver, git status, git diff, git log, git rev-parse, dotnet build, dotnet test, dotnet format";

    internal static bool IsValidRuleName(string? name) => name is not null && RuleName().IsMatch(name);

    internal static bool IsValidHookEvent(string? eventName) => eventName is not null && Events.Contains(eventName, StringComparer.Ordinal);

    internal static bool HasReadToolPrefix(string name) =>
        ReadPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    internal static string NormalizeSkillDescription(string text) => NormalizeDescription(text);

    internal static string EffectiveSkillDescription(Rule rule) =>
        !string.IsNullOrWhiteSpace(rule.Description)
            ? NormalizeDescription(rule.Description)
            : ExtractDescription(rule.Body);

    internal static string EffectiveSkillBody(Rule rule) =>
        rule.Description is not null
            ? SkillMarkdown.NormalizeLineEndings(rule.Body).Trim()
            : SkillMarkdown.StripFrontmatter(rule.Body);

    internal static Rule NormalizeRuleForStorage(Rule rule)
    {
        var steps = RepositoryManifestReader.SplitScopeTokens(rule.Step);
        var providers = RepositoryManifestReader.SplitScopeTokens(rule.Provider);
        var step = RepositoryManifestReader.JoinScopeTokens(steps);
        var provider = RepositoryManifestReader.JoinScopeTokens(providers);
        if (rule.Kind == "skill")
        {
            var description = EffectiveSkillDescription(rule);
            var body = EffectiveSkillBody(rule);
            return rule with
            {
                Body = body,
                Step = step,
                Provider = provider,
                Description = description,
            };
        }

        return rule with
        {
            Step = step,
            Provider = provider,
            Description = rule.Kind == "mcp" && !string.IsNullOrWhiteSpace(rule.Description)
                ? rule.Description.Trim()
                : null,
        };
    }

    internal static RuleDto ToRuleDto(Rule rule)
    {
        var steps = RepositoryManifestReader.SplitScopeTokens(rule.Step);
        var providers = RepositoryManifestReader.SplitScopeTokens(rule.Provider);
        var step = RepositoryManifestReader.JoinScopeTokens(steps);
        var provider = RepositoryManifestReader.JoinScopeTokens(providers);
        var body = rule.Kind == "skill" ? EffectiveSkillBody(rule) : rule.Body;
        var description = rule.Kind == "skill"
            ? EffectiveSkillDescription(rule)
            : rule.Description;
        return new RuleDto(
            rule.Kind,
            rule.Name,
            body,
            rule.Event,
            step,
            steps,
            provider,
            providers,
            rule.Order,
            rule.Timeout,
            rule.Blocking,
            rule.Global,
            rule.RepoRoot,
            rule.SourceHash,
            description);
    }

    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>The stored text stays as it is, because the user's trust belongs to its hash.</summary>
    private static Rule Read(RuleRow row)
    {
        var rule = JsonSerializer.Deserialize<Rule>(row.Definition, EventEnvelope.Json)!;
        return rule.Step.Contains("planReview", StringComparison.Ordinal)
            ? rule with { Step = string.Join(',', rule.Step.Split(',').Select(s => WorkflowStepCatalog.Current(s.Trim())).Distinct()) }
            : rule;
    }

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
        rule.Step == "*" || RepositoryManifestReader.SplitScopeTokens(rule.Step).Contains(step, StringComparer.Ordinal);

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
            builtIn = BuiltInHooks.All,
            suggestions = hookSuggestions.Select(ToRuleDto),
            rules = rows.Select(r => new
            {
                r.Id,
                r.Version,
                enabled = r.Enabled == 1,
                hash = Digest(r.Definition),
                trusted = r.TrustedHash == Digest(r.Definition),
                rule = ToRuleDto(Read(r)),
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
        var projectDto = await projects.GetAsync(project, ct).ConfigureAwait(false);
        var normalizedRule = NormalizeRuleForStorage(rule);
        var validationProblem = ValidateStoredRule(normalizedRule, projectDto?.RepoPath);
        if (validationProblem is not null)
        {
            return validationProblem.Error;
        }

        if (normalizedRule.Global || string.IsNullOrWhiteSpace(normalizedRule.SourceHash))
        {
            return "Repository manifest rules must be project-scoped with a valid source hash.";
        }

        var definition = JsonSerializer.Serialize(normalizedRule, EventEnvelope.Json);
        var hash = Digest(definition);
        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition("""
            INSERT INTO automation_rules VALUES(@id,@owner,@Kind,@Name,@definition,1,@hash,1,@now)
            ON CONFLICT(owner,kind,name) DO UPDATE SET definition=@definition,version=version+1,enabled=1,trusted_hash=@hash,updated_at=@now
            """, new
        {
            id = Ulid.NewUlid(),
            owner = project,
            normalizedRule.Kind,
            normalizedRule.Name,
            definition,
            hash,
            now = time.GetUtcNow().ToUnixTimeMilliseconds(),
        }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
        return null;
    }

    internal async Task RepinExportedRuleHashAsync(string project, string ruleId, string newSourceHash, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(newSourceHash))
        {
            return;
        }

        var row = await GetRuleByIdAsync(ruleId, ct).ConfigureAwait(false);
        if (row is null || row.Owner != project || row.Enabled != 1 || row.TrustedHash != Digest(row.Definition))
        {
            return;
        }

        var current = Read(row.ToRuleRow());
        if (current.SourceHash is null)
        {
            return;
        }

        var updated = NormalizeRuleForStorage(current with
        {
            SourceHash = newSourceHash.Trim(),
        });
        var newDefinition = JsonSerializer.Serialize(updated, EventEnvelope.Json);
        var newHash = Digest(newDefinition);
        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            UPDATE automation_rules
            SET definition = @newDefinition, trusted_hash = @newHash, updated_at = @now
            WHERE id = @id AND owner = @project AND enabled = 1 AND version = @version
            """, new
            {
                id = row.Id,
                project,
                version = row.Version,
                newDefinition,
                newHash,
                now = time.GetUtcNow().ToUnixTimeMilliseconds(),
            }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
    }

    internal (Rule? Rule, RuleValidationProblem? Problem) BuildAndValidateRule(
        SaveRuleRequest? request,
        bool globalEndpoint,
        string? repoPath)
    {
        if (request is null)
        {
            return (null, new RuleValidationProblem("invalid_request", "Provide an automation rule definition."));
        }

        var kind = request.Kind?.Trim();
        if (globalEndpoint)
        {
            if (kind is not ("skill" or "hook"))
            {
                return (null, new RuleValidationProblem("invalid_kind", "Global defaults only support 'skill' and 'hook' rules."));
            }
        }
        else if (kind is not ("skill" or "hook" or "mcp"))
        {
            return (null, new RuleValidationProblem("invalid_kind", "Rule kind must be 'skill', 'hook', or 'mcp'."));
        }

        var name = request.Name?.Trim() ?? string.Empty;
        if (!IsValidRuleName(name))
        {
            return (null, new RuleValidationProblem("invalid_name",
                "Rule name must start with a letter and contain only letters, digits, hyphens, or underscores (1–64 characters)."));
        }

        if (kind == "mcp" && !HasReadToolPrefix(name))
        {
            return (null, new RuleValidationProblem("invalid_mcp_tool_name",
                $"Project MCP tool name '{name}' must start with 'get', 'list', 'search', or 'read' (D14)."));
        }

        var order = request.Order ?? 10;
        if (order is < 0 or > 999)
        {
            return (null, new RuleValidationProblem("invalid_order", "Order must be between 0 and 999."));
        }

        var timeout = request.Timeout ?? 60;
        if (timeout is < 1 or > 300)
        {
            return (null, new RuleValidationProblem("invalid_timeout", "Timeout must be between 1 and 300 seconds."));
        }

        if (request.Description is not null)
        {
            if (redactor.Redact(request.Description) != request.Description)
            {
                return (null, new RuleValidationProblem("secret_detected", "Description contains a detected secret or credential pattern."));
            }

            if (request.Description.Length > RepositoryManifestReader.MaxDescriptionLength
                || request.Description.IndexOfAny(['\r', '\n', '\0']) >= 0)
            {
                return (null, new RuleValidationProblem("invalid_description",
                    $"Description must be a single line of at most {RepositoryManifestReader.MaxDescriptionLength} characters."));
            }
        }

        var stepResult = TryNormalizeScopeSteps(request.Steps, request.Step);
        if (stepResult.Problem is not null)
        {
            return (null, stepResult.Problem);
        }

        var providerResult = TryNormalizeScopeProviders(request.Providers, request.Provider);
        if (providerResult.Problem is not null)
        {
            return (null, providerResult.Problem);
        }

        var isGlobal = globalEndpoint || (request.Global ?? false);
        var sourceHash = globalEndpoint || string.IsNullOrWhiteSpace(request.SourceHash)
            ? null
            : request.SourceHash.Trim();
        var rawBody = request.Body ?? string.Empty;
        if (redactor.Redact(rawBody) != rawBody)
        {
            return (null, new RuleValidationProblem("secret_detected", "Rule body contains a detected secret or credential pattern."));
        }

        if (kind == "skill")
        {
            if (string.IsNullOrWhiteSpace(rawBody) || rawBody.Length > RepositoryManifestReader.MaxSkillBodyLength)
            {
                return (null, new RuleValidationProblem("invalid_body",
                    $"Skill instructions must be non-empty and at most {RepositoryManifestReader.MaxSkillBodyLength:N0} characters."));
            }

            var strippedBody = SkillMarkdown.StripFrontmatter(rawBody);
            if (string.IsNullOrWhiteSpace(strippedBody))
            {
                return (null, new RuleValidationProblem("invalid_body", "Skill instructions body must not be empty."));
            }

            var description = !string.IsNullOrWhiteSpace(request.Description)
                ? NormalizeDescription(request.Description)
                : ExtractDescription(rawBody);
            var eventName = string.IsNullOrWhiteSpace(request.Event) ? "BeforeStepStart" : request.Event.Trim();
            var skillRule = new Rule(
                "skill",
                name,
                strippedBody,
                eventName,
                stepResult.JoinedToken,
                providerResult.JoinedToken,
                order,
                timeout,
                Blocking: false,
                isGlobal,
                RepoRoot: false,
                sourceHash,
                description);
            return (skillRule, null);
        }

        if (kind == "hook")
        {
            var eventName = request.Event?.Trim() ?? string.Empty;
            if (!IsValidHookEvent(eventName))
            {
                var detail = eventName.Length == 0
                    ? "Select a valid hook lifecycle event."
                    : $"Unsupported hook lifecycle event '{SummarizeOffending(eventName)}'.";
                return (null, new RuleValidationProblem("invalid_hook_event", detail));
            }

            if (eventName is "BeforeWorkerWorktree" or "BeforeWorkerSession"
                && (request.RepoRoot == true || stepResult.JoinedToken is not ("*" or "implement")))
            {
                return (null, new RuleValidationProblem("invalid_step", "Worker hooks run in the implementation worktree only."));
            }

            var blocking = request.Blocking ?? false;
            if (blocking && !eventName.StartsWith("Before", StringComparison.Ordinal))
            {
                return (null, new RuleValidationProblem("invalid_blocking_event",
                    $"Lifecycle event '{eventName}' cannot block a step. Only Before* events can be blocking."));
            }

            if (string.IsNullOrWhiteSpace(rawBody) || rawBody.Length > RepositoryManifestReader.MaxSkillBodyLength)
            {
                return (null, new RuleValidationProblem("invalid_hook_command",
                    $"Hook command must be non-empty and at most {RepositoryManifestReader.MaxSkillBodyLength:N0} characters."));
            }

            var trimmedCommand = rawBody.TrimStart('\uFEFF').TrimEnd('\r', '\n');
            if (!AllowedCommand(trimmedCommand) || !policy.CanRun(trimmedCommand, repoPath ?? string.Empty))
            {
                var offending = SummarizeOffending(trimmedCommand);
                return (null, new RuleValidationProblem("disallowed_hook_command",
                    $"Hook command '{offending}' is not allowed. Allowed inline commands: {AllowedInlineCommandsList} (single command without shell operators)."));
            }

            var hookRule = new Rule(
                "hook",
                name,
                trimmedCommand,
                eventName,
                stepResult.JoinedToken,
                providerResult.JoinedToken,
                order,
                timeout,
                blocking,
                isGlobal,
                request.RepoRoot ?? false,
                sourceHash,
                Description: null);
            return (hookRule, null);
        }

        // kind == "mcp"
        if (isGlobal)
        {
            return (null, new RuleValidationProblem("invalid_mcp_scope", "Project MCP read tools must be project-scoped and cannot be global."));
        }

        var endpoint = rawBody.Trim();
        if (endpoint.Length == 0 || endpoint.Length > RepositoryManifestReader.MaxSkillBodyLength || !ValidEndpoint(endpoint))
        {
            var offending = SummarizeOffending(endpoint);
            return (null, new RuleValidationProblem("invalid_mcp_endpoint",
                $"MCP endpoint '{offending}' is invalid. Use an HTTPS URL or loopback HTTP URL without credentials, query, fragment, or atlassian.com host (D14)."));
        }

        var mcpEvent = string.IsNullOrWhiteSpace(request.Event) ? "BeforeStepStart" : request.Event.Trim();
        var mcpDescription = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
        var mcpRule = new Rule(
            "mcp",
            name,
            endpoint,
            mcpEvent,
            stepResult.JoinedToken,
            providerResult.JoinedToken,
            order,
            timeout,
            Blocking: false,
            Global: false,
            RepoRoot: false,
            sourceHash,
            mcpDescription);
        return (mcpRule, null);
    }

    internal RuleValidationProblem? ValidateStoredRule(Rule rule, string? repoPath)
    {
        var (_, problem) = BuildAndValidateRule(new SaveRuleRequest(
            rule.Kind,
            rule.Name,
            rule.Body,
            rule.Event,
            rule.Step,
            Steps: null,
            rule.Provider,
            Providers: null,
            rule.Order,
            rule.Timeout,
            rule.Blocking,
            rule.Global,
            rule.RepoRoot,
            rule.SourceHash,
            rule.Description),
            globalEndpoint: false,
            repoPath);
        return problem;
    }

    private (string JoinedToken, RuleValidationProblem? Problem) TryNormalizeScopeSteps(
        IReadOnlyList<string>? stepsArray,
        string? stepString)
    {
        List<string> rawTokens;
        if (stepsArray is not null)
        {
            if (stepsArray.Count == 0 || stepsArray.Any(string.IsNullOrWhiteSpace))
            {
                return (string.Empty, new RuleValidationProblem("invalid_step",
                    "Select '*' or at least one valid workflow step (backlog, explain, plan, implement, testing, codeReview, done)."));
            }

            rawTokens = [.. stepsArray.Select(s => s.Trim())];
        }
        else if (stepString is not null)
        {
            var trimmed = stepString.Trim();
            if (trimmed.Length == 0)
            {
                return (string.Empty, new RuleValidationProblem("invalid_step",
                    "Select '*' or at least one valid workflow step (backlog, explain, plan, implement, testing, codeReview, done)."));
            }

            rawTokens = [.. trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
            if (rawTokens.Count == 0)
            {
                return (string.Empty, new RuleValidationProblem("invalid_step",
                    "Select '*' or at least one valid workflow step (backlog, explain, plan, implement, testing, codeReview, done)."));
            }
        }
        else
        {
            return ("*", null);
        }

        if (rawTokens.Any(t => t == "*"))
        {
            return ("*", null);
        }

        var normalized = new List<string>(rawTokens.Count);
        foreach (var raw in rawTokens)
        {
            if (!WorkflowStepCatalog.TryParse(raw, out var metadata))
            {
                return (string.Empty, new RuleValidationProblem("invalid_step",
                    $"Invalid workflow step '{SummarizeOffending(raw)}'. Valid steps: *, backlog, explain, plan, implement, testing, codeReview, done."));
            }

            normalized.Add(metadata.Name);
        }

        var distinctSorted = normalized.Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToList();
        return (RepositoryManifestReader.JoinScopeTokens(distinctSorted), null);
    }

    private (string JoinedToken, RuleValidationProblem? Problem) TryNormalizeScopeProviders(
        IReadOnlyList<string>? providersArray,
        string? providerString)
    {
        List<string> rawTokens;
        if (providersArray is not null)
        {
            if (providersArray.Count == 0 || providersArray.Any(string.IsNullOrWhiteSpace))
            {
                return (string.Empty, new RuleValidationProblem("invalid_provider",
                    "Select '*' or at least one valid provider (claudeCode, codex, geminiCli)."));
            }

            rawTokens = [.. providersArray.Select(p => p.Trim())];
        }
        else if (providerString is not null)
        {
            var trimmed = providerString.Trim();
            if (trimmed.Length == 0)
            {
                return (string.Empty, new RuleValidationProblem("invalid_provider",
                    "Select '*' or at least one valid provider (claudeCode, codex, geminiCli)."));
            }

            rawTokens = [.. trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
            if (rawTokens.Count == 0)
            {
                return (string.Empty, new RuleValidationProblem("invalid_provider",
                    "Select '*' or at least one valid provider (claudeCode, codex, geminiCli)."));
            }
        }
        else
        {
            return ("*", null);
        }

        if (rawTokens.Any(t => t == "*"))
        {
            return ("*", null);
        }

        var normalized = new List<string>(rawTokens.Count);
        foreach (var raw in rawTokens)
        {
            if (!ProviderWireNames.TryParse(raw, out var providerKind))
            {
                return (string.Empty, new RuleValidationProblem("invalid_provider",
                    $"Invalid provider '{SummarizeOffending(raw)}'. Valid providers: *, claudeCode, codex, geminiCli."));
            }

            normalized.Add(ProviderWireNames.ToWireName(providerKind));
        }

        var distinctSorted = normalized.Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToList();
        return (RepositoryManifestReader.JoinScopeTokens(distinctSorted), null);
    }

    private string SummarizeOffending(string value)
    {
        var singleLine = redactor.Redact(value)
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        return singleLine.Length <= 80 ? singleLine : singleLine[..80] + "…";
    }

    internal async Task<RuleValidationProblem?> SaveAsync(string project, SaveRuleRequest? request, CancellationToken ct)
    {
        var projectDto = await projects.GetAsync(project, ct).ConfigureAwait(false);
        var (rule, problem) = BuildAndValidateRule(request, globalEndpoint: false, projectDto?.RepoPath);
        if (problem is not null || rule is null)
        {
            return problem ?? new RuleValidationProblem("invalid_request", "Provide an automation rule definition.");
        }

        if (rule.SourceHash is not null && !(await manifestReader.ReadValidAutomationRulesAsync(project, rule.Kind, ct).ConfigureAwait(false)).Contains(rule))
        {
            return new RuleValidationProblem("stale_manifest", "The repository manifest has changed. Refresh and review the latest definition.");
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
                entries.Add((item, new SkillCatalogEntry(item.Rule.Name, item.Version, EffectiveSkillDescription(item.Rule))));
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

                return new SkillContent(item.Rule.Name, item.Version, UntrustedData.Sanitize(EffectiveSkillBody(item.Rule)));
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

    private static string UnquoteYamlScalar(string raw) => SkillMarkdown.UnquoteYaml(raw);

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

            var cwd = rule.RepoRoot && eventName is not ("BeforeWorkerWorktree" or "BeforeWorkerSession") ? (await projects.GetAsync(context.ProjectId, ct).ConfigureAwait(false))?.RepoPath : context.Workspace;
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

    public Task RecordBuiltInHookAsync(BuiltInHook hook, AutomationContext context, bool passed, string output, CancellationToken ct = default) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition("""
            INSERT INTO hook_runs(id, project, ticket, name, event, version, status, output, at)
            VALUES (@id, @project, @ticket, @name, @eventName, 1, @status, @output, @at)
            """, new
        {
            id = Ulid.NewUlid(),
            project = context.ProjectId,
            ticket = context.TicketId,
            name = hook.Name,
            eventName = hook.Event,
            status = passed ? "passed" : "failed",
            output = redactor.Redact(output),
            at = time.GetUtcNow().ToUnixTimeMilliseconds(),
        }, tx, cancellationToken: ct)), ct);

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
        var spec = CommandShell.Spec(rule.Body.Trim(), cwd, "hook", env);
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
        uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
        !uri.Host.EndsWith("atlassian.com", StringComparison.OrdinalIgnoreCase) &&
        !uri.Host.EndsWith("atlassian.net", StringComparison.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<string>> ReadToolsAsync(string projectId, CancellationToken ct) =>
        [.. (await ActiveAsync(projectId, "mcp", ct).ConfigureAwait(false)).Select(v => v.Rule.Name)];

    public async Task<IReadOnlyList<ProjectReadToolInfo>> ReadToolInfosAsync(string projectId, CancellationToken ct) =>
        [.. (await ActiveAsync(projectId, "mcp", ct).ConfigureAwait(false)).Select(v => new ProjectReadToolInfo(v.Rule.Name, v.Rule.Description, v.Rule.Body))];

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
