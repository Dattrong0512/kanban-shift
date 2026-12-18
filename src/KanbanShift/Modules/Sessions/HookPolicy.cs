using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Sessions;

internal sealed class HookPolicy(BuiltInPermissionStore builtIns) : IHookPolicy
{
    public bool CanRun(string command, string workspace)
    {
        var policy = PermissionPolicy.EvaluateCommand(command, new PolicyContext(workspace, [], []));
        return policy.Verdict != PolicyVerdict.Deny;
    }

    public string? ForbiddenAllowRuleReason(string commandPattern, string workspace) =>
        PermissionPolicy.ForbiddenAllowPatternReason(commandPattern, workspace);

    public async Task<string?> ForbiddenAllowRuleReasonAsync(string projectId, string commandPattern, string workspace, CancellationToken ct = default)
    {
        var disabled = await builtIns.GetDisabledRuleIdsAsync(projectId, ct).ConfigureAwait(false);
        return PermissionPolicy.ForbiddenAllowPatternReason(commandPattern, workspace, disabled);
    }
}
