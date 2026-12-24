namespace KanbanShift.Modules.Automation.Contracts;

public sealed record AutomationContext(string ProjectId, string TicketId, string Workspace, string Step);

public sealed record SkillCatalogEntry(string Name, long Version, string Description);

public sealed record SkillContent(string Name, long Version, string Body);

public sealed record ProjectReadToolInfo(string Name, string? Description, string Endpoint);

/// <summary>Checks that KanbanShift itself runs at a hook event (D25, D35). They use no command, so there is nothing to trust.</summary>
public sealed record BuiltInHook(string Name, string Event, string Description);

public static class BuiltInHooks
{
    /// <summary>On or off per project through the workflow setting "protectTests".</summary>
    public static readonly BuiltInHook ProtectTests = new("protect-tests", "BeforeTesting",
        "Stops when existing tests or test settings were changed, renamed or deleted, until you approve the changes.");

    public static readonly IReadOnlyList<BuiltInHook> All = [ProtectTests];
}

public interface IAutomation
{
    /// <summary>Writes one run of a built-in check to the hook log.</summary>
    Task RecordBuiltInHookAsync(BuiltInHook hook, AutomationContext context, bool passed, string output, CancellationToken ct = default) => Task.CompletedTask;

    Task<string?> FireAsync(string eventName, AutomationContext context, CancellationToken ct = default);
    Task<IReadOnlyList<SkillCatalogEntry>> SkillCatalogAsync(string projectId, string stepName, string provider, CancellationToken ct = default);
    Task<SkillContent?> GetSkillAsync(string projectId, string skillName, string? stepName, string? provider, CancellationToken ct = default);
    Task<IReadOnlyList<string>> ReadToolsAsync(string projectId, CancellationToken ct);
    async Task<IReadOnlyList<ProjectReadToolInfo>> ReadToolInfosAsync(string projectId, CancellationToken ct) =>
        [.. (await ReadToolsAsync(projectId, ct).ConfigureAwait(false)).Select(name => new ProjectReadToolInfo(name, null, string.Empty))];
    Task<string?> CallAsync(string projectId, string toolName, IReadOnlyDictionary<string, object?> arguments, CancellationToken ct);
}
