namespace KanbanShift.Modules.Automation.Contracts;

public sealed record AutomationContext(string ProjectId, string TicketId, string Workspace, string Step);

public sealed record SkillCatalogEntry(string Name, long Version, string Description);

public sealed record SkillContent(string Name, long Version, string Body);

public sealed record ProjectReadToolInfo(string Name, string? Description, string Endpoint);

public interface IAutomation
{
    Task<string?> FireAsync(string eventName, AutomationContext context, CancellationToken ct = default);
    Task<IReadOnlyList<SkillCatalogEntry>> SkillCatalogAsync(string projectId, string stepName, string provider, CancellationToken ct = default);
    Task<SkillContent?> GetSkillAsync(string projectId, string skillName, string? stepName, string? provider, CancellationToken ct = default);
    Task<IReadOnlyList<string>> ReadToolsAsync(string projectId, CancellationToken ct);
    async Task<IReadOnlyList<ProjectReadToolInfo>> ReadToolInfosAsync(string projectId, CancellationToken ct) =>
        [.. (await ReadToolsAsync(projectId, ct).ConfigureAwait(false)).Select(name => new ProjectReadToolInfo(name, null, string.Empty))];
    Task<string?> CallAsync(string projectId, string toolName, IReadOnlyDictionary<string, object?> arguments, CancellationToken ct);
}
