namespace KanbanShift.Modules.Automation.Contracts;

public sealed record AutomationContext(string ProjectId, string TicketId, string Workspace, string Step);

public interface IAutomation
{
    Task<string?> FireAsync(string eventName, AutomationContext context, CancellationToken ct = default);
    Task<string> SkillsAsync(string projectId, string stepName, string provider, CancellationToken ct = default);
    Task<IReadOnlyList<string>> ReadToolsAsync(string projectId, CancellationToken ct);
    Task<string?> CallAsync(string projectId, string toolName, IReadOnlyDictionary<string, object?> arguments, CancellationToken ct);
}
