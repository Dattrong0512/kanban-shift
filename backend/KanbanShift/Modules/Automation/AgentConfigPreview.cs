using KanbanShift.Modules.Automation.Contracts;
using KanbanShift.Modules.McpProxy.Contracts;
using KanbanShift.Modules.Memory.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Automation;

internal sealed record AgentConfigPreviewSkillEntry(
    string Id,
    string Name,
    long Version,
    string Scope,
    string Description,
    string Line,
    bool OverridesGlobal,
    string Step,
    IReadOnlyList<string> Steps,
    string Provider,
    IReadOnlyList<string> Providers);

internal sealed record AgentConfigPreviewSkills(
    IReadOnlyList<AgentConfigPreviewSkillEntry> Entries,
    int UsedChars,
    int BudgetChars,
    int OmittedCount,
    int TotalMatchingCount);

internal sealed record AgentConfigPreviewHook(
    string Id,
    string Name,
    string Event,
    string Step,
    IReadOnlyList<string> Steps,
    bool Blocking,
    string Scope,
    bool Trusted,
    bool Enabled,
    bool Active,
    bool OverridesGlobal);

internal sealed record AgentConfigPreviewPermissions(
    ApprovalMode ProjectDefaultApprovalMode,
    ApprovalMode EffectiveApprovalMode,
    bool ReadOnlyStep,
    BuiltInPermissionTiersDto BuiltIn,
    IReadOnlyList<PermissionRuleDto> ProjectRules);

internal sealed record AgentConfigPreviewMemory(
    int VerifiedCount,
    bool WouldInject);

internal sealed record AgentConfigPreviewResponse(
    string ProjectId,
    string Step,
    string Provider,
    AgentConfigPreviewSkills Skills,
    IReadOnlyList<AgentConfigPreviewHook> Hooks,
    AgentConfigPreviewPermissions Permissions,
    AgentMcpToolCatalog McpTools,
    AgentConfigPreviewMemory Memory);

/// <summary>
/// Strictly read-only aggregator for <c>GET /api/projects/{projectId}/agent-config/preview</c>.
/// Composes the exact production facades of Automation, Sessions, McpProxy, Memory, Providers, and Workflow
/// without duplicating policy rules or executing any hook, command, or agent (D14, D15, D21, D24, D25).
/// </summary>
internal sealed class AgentConfigPreviewService(
    AutomationStore automation,
    IApprovalPreferences approvals,
    IPermissionPolicyQuery permissions,
    IAgentMcpToolCatalog mcpTools,
    IMemory memory)
{
    public async Task<AgentConfigPreviewResponse> PreviewAsync(
        string projectId,
        WorkflowStepMetadata step,
        ProviderKind provider,
        CancellationToken ct)
    {
        var providerWire = ProviderWireNames.ToWireName(provider);

        var resolvedSkills = await automation.ResolveSkillsAsync(projectId, step.Name, providerWire, readOnly: true, ct).ConfigureAwait(false);
        var catalogEntries = resolvedSkills.Select(s => s.Entry).ToList();
        var layout = SkillCatalogFormatter.Build(catalogEntries);
        var previewSkillEntries = new List<AgentConfigPreviewSkillEntry>(layout.IncludedCount);
        for (var i = 0; i < layout.IncludedCount; i++)
        {
            var (rule, entry) = resolvedSkills[i];
            var steps = RepositoryManifestReader.SplitScopeTokens(rule.Rule.Step);
            var providers = RepositoryManifestReader.SplitScopeTokens(rule.Rule.Provider);
            previewSkillEntries.Add(new AgentConfigPreviewSkillEntry(
                rule.Id,
                entry.Name,
                entry.Version,
                rule.Scope,
                entry.Description,
                layout.IncludedLines[i],
                rule.OverridesGlobal,
                RepositoryManifestReader.JoinScopeTokens(steps),
                steps,
                RepositoryManifestReader.JoinScopeTokens(providers),
                providers));
        }

        var skillsPreview = new AgentConfigPreviewSkills(
            previewSkillEntries,
            layout.UsedChars,
            layout.BudgetChars,
            layout.OmittedCount,
            resolvedSkills.Count);

        var resolvedHooks = await automation.ResolveHooksForStepAsync(projectId, step.Name, step.HookEvents, ct).ConfigureAwait(false);
        var hooksPreview = resolvedHooks
            .Select(h => new AgentConfigPreviewHook(
                h.Id,
                h.Rule.Name,
                h.Rule.Event,
                h.Rule.Step,
                RepositoryManifestReader.SplitScopeTokens(h.Rule.Step),
                h.Rule.Blocking,
                h.Scope,
                h.Trusted,
                h.Enabled,
                h.Active,
                h.OverridesGlobal))
            .ToList();

        var projectDefaultApproval = await approvals.GetDefaultAsync(projectId, provider, ct).ConfigureAwait(false);
        var effectiveApproval = step.ReadOnlyStep ? ApprovalMode.ReadOnly : projectDefaultApproval;
        var builtInTiers = await permissions.GetBuiltInTiersAsync(projectId, ct).ConfigureAwait(false);
        var projectRules = await permissions.ListProjectRulesAsync(projectId, ct).ConfigureAwait(false);
        var permissionsPreview = new AgentConfigPreviewPermissions(
            projectDefaultApproval,
            effectiveApproval,
            step.ReadOnlyStep,
            builtInTiers,
            projectRules);

        var mcpCatalog = await mcpTools.ListForProjectAsync(projectId, step.Name, providerWire, ct).ConfigureAwait(false);

        var verifiedMemoryCount = await memory.CountVerifiedAsync(projectId, ct).ConfigureAwait(false);
        var memoryPreview = new AgentConfigPreviewMemory(
            verifiedMemoryCount,
            verifiedMemoryCount > 0 && step.InjectsMemory);

        return new AgentConfigPreviewResponse(
            projectId,
            step.Name,
            providerWire,
            skillsPreview,
            hooksPreview,
            permissionsPreview,
            mcpCatalog,
            memoryPreview);
    }
}
