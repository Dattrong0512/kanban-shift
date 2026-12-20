namespace KanbanShift.Modules.Sessions.Contracts;

public interface IHookPolicy
{
    bool CanRun(string command, string workspace);

    string? ForbiddenAllowRuleReason(string commandPattern, string workspace);

    Task<string?> ForbiddenAllowRuleReasonAsync(string projectId, string commandPattern, string workspace, CancellationToken ct = default);
}
