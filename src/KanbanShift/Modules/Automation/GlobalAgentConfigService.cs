using KanbanShift.Modules.Projects.Contracts;
using Microsoft.AspNetCore.Http;

namespace KanbanShift.Modules.Automation;

internal sealed record GlobalProjectOption(string Id, string Name);

internal sealed record GlobalRuleProjectRef(string ProjectId, string ProjectName);

internal sealed record GlobalRuleDto(
    string Id,
    long Version,
    string Hash,
    bool Enabled,
    bool Trusted,
    Rule Rule,
    IReadOnlyList<GlobalRuleProjectRef> UsedBy,
    IReadOnlyList<GlobalRuleProjectRef> OverriddenBy);

internal sealed record GlobalAgentConfigResponse(
    IReadOnlyList<GlobalProjectOption> Projects,
    IReadOnlyList<string> Events,
    IReadOnlyList<GlobalRuleDto> Skills,
    IReadOnlyList<GlobalRuleDto> Hooks);

internal sealed record SaveGlobalRuleRequest(
    string? Kind,
    string? Name,
    string? Body,
    string? Event = null,
    string? Step = null,
    string? Provider = null,
    int? Order = null,
    int? Timeout = null,
    bool? Blocking = null,
    bool? Global = null,
    bool? RepoRoot = null,
    string? SourceHash = null,
    string? Description = null);

internal sealed record CopyRuleRequest(IReadOnlyList<string>? TargetProjectIds);

internal sealed record CopiedRuleItem(
    string ProjectId,
    string RuleId,
    string Kind,
    string Name,
    long Version,
    string Hash,
    bool Enabled,
    bool Trusted);

internal sealed record CopyRuleResponse(IReadOnlyList<CopiedRuleItem> Copied);

internal sealed record GlobalConfigOperationResult(int StatusCode, object Body);

/// <summary>
/// Manages global skills and hooks (<c>owner = '*'</c>), live cross-project usage/override views,
/// and untrusted copy/promote flows across projects (D21, D24, D25).
/// </summary>
internal sealed class GlobalAgentConfigService(AutomationStore store, IProjectsFacade projects)
{
    public async Task<GlobalAgentConfigResponse> GetGlobalAsync(CancellationToken ct)
    {
        var projectList = await projects.ListAsync(ct).ConfigureAwait(false);
        var allRows = await store.ListAllSkillAndHookRowsAsync(ct).ConfigureAwait(false);
        var overridesByKey = BuildProjectOverrideMap(allRows);

        var skills = new List<GlobalRuleDto>();
        var hooks = new List<GlobalRuleDto>();

        foreach (var row in allRows)
        {
            if (row.Owner != AutomationStore.GlobalOwner)
            {
                continue;
            }

            var dto = ToGlobalRuleDto(row, projectList, overridesByKey);
            if (dto.Rule.Kind == "skill")
            {
                skills.Add(dto);
            }
            else if (dto.Rule.Kind == "hook")
            {
                hooks.Add(dto);
            }
        }

        skills.Sort(CompareGlobalRules);
        hooks.Sort(CompareGlobalRules);

        var projectOptions = projectList
            .Select(p => new GlobalProjectOption(p.Id, p.Name))
            .ToList();

        return new GlobalAgentConfigResponse(
            projectOptions,
            AutomationStore.HookEvents,
            skills,
            hooks);
    }

    public async Task<GlobalConfigOperationResult> SaveGlobalAsync(SaveGlobalRuleRequest? request, CancellationToken ct)
    {
        if (request is null)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_request", "Provide a global skill or hook definition.");
        }

        var kind = request.Kind?.Trim();
        if (kind is not ("skill" or "hook"))
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_kind", "Global defaults only support skills and hooks.");
        }

        var eventName = kind == "skill"
            ? (string.IsNullOrEmpty(request.Event) ? "BeforeStepStart" : request.Event)
            : (request.Event ?? string.Empty);

        var rule = new Rule(
            kind,
            request.Name ?? string.Empty,
            request.Body ?? string.Empty,
            eventName,
            request.Step ?? "*",
            request.Provider ?? "*",
            request.Order ?? 10,
            request.Timeout ?? 60,
            request.Blocking ?? false,
            Global: true,
            request.RepoRoot ?? false,
            SourceHash: null,
            Description: request.Description);

        if (store.ValidateRule(rule) is { } validationError)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_rule", validationError);
        }

        var savedRow = await store.UpsertUntrustedRuleAsync(AutomationStore.GlobalOwner, rule, ct).ConfigureAwait(false);
        var dto = await BuildSingleGlobalRuleDtoAsync(savedRow, ct).ConfigureAwait(false);
        return new GlobalConfigOperationResult(StatusCodes.Status200OK, dto);
    }

    public async Task<GlobalConfigOperationResult> ActGlobalAsync(string id, RuleAction? action, CancellationToken ct)
    {
        var actionName = action?.Action?.Trim();
        if (action is null || actionName is not ("trust" or "disable" or "delete"))
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_action", "Action must be trust, disable, or delete.");
        }

        var row = await store.GetRuleByIdAsync(id, ct).ConfigureAwait(false);
        if (row is null || row.Owner != AutomationStore.GlobalOwner || row.Kind is not ("skill" or "hook"))
        {
            return Error(StatusCodes.Status404NotFound, "not_found", "Global rule not found.");
        }

        var currentHash = AutomationStore.ComputeDigest(row.Definition);
        if (row.Version != action.Version
            || (actionName == "trust" && !string.Equals(action.Hash, currentHash, StringComparison.Ordinal))
            || (actionName is "disable" or "delete" && action.Hash is not null && !string.Equals(action.Hash, currentHash, StringComparison.Ordinal)))
        {
            return Error(StatusCodes.Status409Conflict, "conflict", "The rule has changed. Refresh and review the latest version.");
        }

        if (actionName == "trust")
        {
            var parsedRule = AutomationStore.DeserializeRule(row);
            if (store.ValidateRule(parsedRule) is { } validationError)
            {
                return Error(StatusCodes.Status400BadRequest, "invalid_rule", validationError);
            }
        }

        var updated = await store.ActGlobalRuleAsync(row, new RuleAction(actionName, action.Version, action.Hash), ct).ConfigureAwait(false);
        if (!updated)
        {
            return Error(StatusCodes.Status409Conflict, "conflict", "The rule has changed. Refresh and review the latest version.");
        }

        var summary = await GetGlobalAsync(ct).ConfigureAwait(false);
        return new GlobalConfigOperationResult(StatusCodes.Status200OK, summary);
    }

    public async Task<GlobalConfigOperationResult> CopyRuleAsync(string id, CopyRuleRequest? request, CancellationToken ct)
    {
        var sourceRow = await store.GetRuleByIdAsync(id, ct).ConfigureAwait(false);
        if (sourceRow is null)
        {
            return Error(StatusCodes.Status404NotFound, "not_found", "Rule not found.");
        }

        if (sourceRow.Kind is not ("skill" or "hook"))
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_kind", "Only skills and hooks can be copied.");
        }

        if (request?.TargetProjectIds is null || request.TargetProjectIds.Count == 0)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_targets", "Select at least one target project.");
        }

        var targetProjectIds = new List<string>(request.TargetProjectIds.Count);
        var seenTargets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawTarget in request.TargetProjectIds)
        {
            var trimmed = rawTarget?.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                return Error(StatusCodes.Status400BadRequest, "invalid_targets", "Target project IDs must be non-empty.");
            }

            if (seenTargets.Add(trimmed))
            {
                targetProjectIds.Add(trimmed);
            }
        }

        var liveProjects = await projects.ListAsync(ct).ConfigureAwait(false);
        var knownProjectIds = liveProjects
            .Select(p => p.Id)
            .ToHashSet(StringComparer.Ordinal);

        if (sourceRow.Owner != AutomationStore.GlobalOwner && !knownProjectIds.Contains(sourceRow.Owner))
        {
            return Error(StatusCodes.Status404NotFound, "not_found", "Rule not found.");
        }

        foreach (var targetId in targetProjectIds)
        {
            if (!knownProjectIds.Contains(targetId))
            {
                return Error(StatusCodes.Status404NotFound, "project_not_found", $"Target project '{targetId}' not found.");
            }
        }

        var sourceRule = AutomationStore.DeserializeRule(sourceRow);
        var copiedRule = new Rule(
            sourceRule.Kind,
            sourceRule.Name,
            sourceRule.Body,
            sourceRule.Event,
            sourceRule.Step,
            sourceRule.Provider,
            sourceRule.Order,
            sourceRule.Timeout,
            sourceRule.Blocking,
            Global: false,
            sourceRule.RepoRoot,
            SourceHash: null,
            Description: sourceRule.Description);

        if (store.ValidateRule(copiedRule) is { } validationError)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_rule", validationError);
        }

        var savedRows = await store.UpsertUntrustedRuleBatchAsync(targetProjectIds, copiedRule, ct).ConfigureAwait(false);
        var copiedItems = savedRows
            .Select(row =>
            {
                var hash = AutomationStore.ComputeDigest(row.Definition);
                return new CopiedRuleItem(
                    row.Owner,
                    row.Id,
                    row.Kind,
                    row.Name,
                    row.Version,
                    hash,
                    row.Enabled == 1,
                    row.TrustedHash == hash);
            })
            .ToList();

        return new GlobalConfigOperationResult(StatusCodes.Status200OK, new CopyRuleResponse(copiedItems));
    }

    public async Task<GlobalConfigOperationResult> PromoteRuleAsync(string id, CancellationToken ct)
    {
        var sourceRow = await store.GetRuleByIdAsync(id, ct).ConfigureAwait(false);
        if (sourceRow is null)
        {
            return Error(StatusCodes.Status404NotFound, "not_found", "Rule not found.");
        }

        var sourceRule = AutomationStore.DeserializeRule(sourceRow);
        if (sourceRow.Owner == AutomationStore.GlobalOwner || sourceRule.Global)
        {
            return Error(StatusCodes.Status400BadRequest, "already_global", "Rule is already global.");
        }

        if (sourceRow.Kind is not ("skill" or "hook"))
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_kind", "Only project skills and hooks can be promoted to global defaults.");
        }

        if (await projects.GetAsync(sourceRow.Owner, ct).ConfigureAwait(false) is null)
        {
            return Error(StatusCodes.Status404NotFound, "not_found", "Rule not found.");
        }

        var promotedRule = new Rule(
            sourceRule.Kind,
            sourceRule.Name,
            sourceRule.Body,
            sourceRule.Event,
            sourceRule.Step,
            sourceRule.Provider,
            sourceRule.Order,
            sourceRule.Timeout,
            sourceRule.Blocking,
            Global: true,
            sourceRule.RepoRoot,
            SourceHash: null,
            Description: sourceRule.Description);

        if (store.ValidateRule(promotedRule) is { } validationError)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_rule", validationError);
        }

        var savedRow = await store.UpsertUntrustedRuleAsync(AutomationStore.GlobalOwner, promotedRule, ct).ConfigureAwait(false);
        var dto = await BuildSingleGlobalRuleDtoAsync(savedRow, ct).ConfigureAwait(false);
        return new GlobalConfigOperationResult(StatusCodes.Status200OK, dto);
    }

    private async Task<GlobalRuleDto> BuildSingleGlobalRuleDtoAsync(OwnedRuleRow globalRow, CancellationToken ct)
    {
        var projectList = await projects.ListAsync(ct).ConfigureAwait(false);
        var allRows = await store.ListAllSkillAndHookRowsAsync(ct).ConfigureAwait(false);
        var overridesByKey = BuildProjectOverrideMap(allRows);
        return ToGlobalRuleDto(globalRow, projectList, overridesByKey);
    }

    private static Dictionary<(string Kind, string Name), HashSet<string>> BuildProjectOverrideMap(List<OwnedRuleRow> allRows)
    {
        var map = new Dictionary<(string Kind, string Name), HashSet<string>>(RuleKeyComparer.Instance);
        foreach (var row in allRows)
        {
            if (row.Owner == AutomationStore.GlobalOwner)
            {
                continue;
            }

            var rule = AutomationStore.DeserializeRule(row);
            var key = (rule.Kind, rule.Name);
            if (!map.TryGetValue(key, out var projectIds))
            {
                projectIds = new HashSet<string>(StringComparer.Ordinal);
                map[key] = projectIds;
            }

            projectIds.Add(row.Owner);
        }

        return map;
    }

    private static GlobalRuleDto ToGlobalRuleDto(
        OwnedRuleRow row,
        IReadOnlyList<ProjectDto> projectList,
        Dictionary<(string Kind, string Name), HashSet<string>> overridesByKey)
    {
        var rule = AutomationStore.DeserializeRule(row);
        var hash = AutomationStore.ComputeDigest(row.Definition);
        var enabled = row.Enabled == 1;
        var trusted = row.TrustedHash == hash;
        var active = enabled && trusted;

        overridesByKey.TryGetValue((rule.Kind, rule.Name), out var overridingProjectIds);

        var usedBy = new List<GlobalRuleProjectRef>();
        var overriddenBy = new List<GlobalRuleProjectRef>();
        foreach (var project in projectList)
        {
            if (overridingProjectIds is not null && overridingProjectIds.Contains(project.Id))
            {
                overriddenBy.Add(new GlobalRuleProjectRef(project.Id, project.Name));
            }
            else if (active)
            {
                usedBy.Add(new GlobalRuleProjectRef(project.Id, project.Name));
            }
        }

        return new GlobalRuleDto(
            row.Id,
            row.Version,
            hash,
            enabled,
            trusted,
            rule,
            usedBy,
            overriddenBy);
    }

    private static int CompareGlobalRules(GlobalRuleDto left, GlobalRuleDto right)
    {
        var orderComparison = left.Rule.Order.CompareTo(right.Rule.Order);
        if (orderComparison != 0)
        {
            return orderComparison;
        }

        var nameComparison = StringComparer.OrdinalIgnoreCase.Compare(left.Rule.Name, right.Rule.Name);
        if (nameComparison != 0)
        {
            return nameComparison;
        }

        return StringComparer.Ordinal.Compare(left.Id, right.Id);
    }

    private static GlobalConfigOperationResult Error(int statusCode, string code, string error) =>
        new(statusCode, new
        {
            error,
            code,
        });

    private sealed class RuleKeyComparer : IEqualityComparer<(string Kind, string Name)>
    {
        public static readonly RuleKeyComparer Instance = new();

        public bool Equals((string Kind, string Name) x, (string Kind, string Name) y) =>
            string.Equals(x.Kind, y.Kind, StringComparison.Ordinal)
            && string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Kind, string Name) obj) =>
            HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(obj.Kind),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name));
    }
}
