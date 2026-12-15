namespace KanbanShift.Modules.Onboarding.Contracts;

public enum CheckState
{
    Ok, Warning, Missing, Error
}

public sealed record EnvironmentCheck(string Id, string Label, CheckState State, string Summary, string? Detail = null, string? Fix = null);

public sealed record EnvironmentReport(IReadOnlyList<EnvironmentCheck> Checks)
{
    /// <summary>Hard requirements only (Windows x64). Git and providers are warnings: the dashboard still opens.</summary>
    public bool Healthy => Checks.All(c => c.State != CheckState.Error);
}
