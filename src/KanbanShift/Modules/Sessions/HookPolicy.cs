using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Sessions;

internal sealed class HookPolicy : IHookPolicy
{
    public bool CanRun(string command, string workspace)
    {
        var policy = PermissionPolicy.EvaluateCommand(command, new PolicyContext(workspace, [], []));
        return policy.Verdict != PolicyVerdict.Deny;
    }
}
