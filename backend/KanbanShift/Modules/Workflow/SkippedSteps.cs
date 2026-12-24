using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow;

/// <summary>D26: the steps the user chose to skip. Stored as a number, so the values never change.</summary>
[Flags]
internal enum SkippedSteps
{
    None = 0,
    Explain = 1,
    Plan = 2,
    PlanReview = 4,
    Implement = 8,
    Testing = 16,
    CodeReview = 32,
}

internal static class SkippedStepsExtensions
{
    private static readonly (Column Column, SkippedSteps Flag, string Name)[] Steps =
    [
        (Column.Explain, SkippedSteps.Explain, "Explain"),
        (Column.Plan, SkippedSteps.Plan, "Plan"),
        (Column.PlanReview, SkippedSteps.PlanReview, "Plan Review"),
        (Column.Implement, SkippedSteps.Implement, "Implement"),
        (Column.Testing, SkippedSteps.Testing, "Testing"),
        (Column.CodeReview, SkippedSteps.CodeReview, "Code Review"),
    ];

    public static SkippedSteps Flag(this Column column) => Array.Find(Steps, s => s.Column == column).Flag;

    public static bool Has(this SkippedSteps skipped, SkippedSteps step) => (skipped & step) != 0;

    /// <summary>Only the steps before <paramref name="column"/>: a ticket that is at a step again has not skipped it.</summary>
    public static SkippedSteps Before(this SkippedSteps skipped, Column column)
    {
        foreach (var step in Steps)
        {
            if (WorkflowDecider.Index(step.Column) >= WorkflowDecider.Index(column))
            {
                skipped &= ~step.Flag;
            }
        }

        return skipped;
    }

    public static IReadOnlyList<Column> Columns(this SkippedSteps skipped) => [.. Steps.Where(s => skipped.Has(s.Flag)).Select(s => s.Column)];

    public static string Names(this SkippedSteps skipped) => string.Join(", ", Steps.Where(s => skipped.Has(s.Flag)).Select(s => s.Name));
}
