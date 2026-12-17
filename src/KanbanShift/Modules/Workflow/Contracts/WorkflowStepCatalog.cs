namespace KanbanShift.Modules.Workflow.Contracts;

/// <summary>
/// Authoritative workflow step metadata shared by the workflow engine and the agent-config preview:
/// canonical wire name, read-only vs write execution mode (D15), memory injection rule (D22/D24),
/// and the exact lifecycle hook events that can fire during the step (D25).
/// </summary>
public sealed record WorkflowStepMetadata(
    Column Column,
    string Name,
    bool IsAgentStep,
    bool ReadOnlyStep,
    bool InjectsMemory,
    IReadOnlySet<string> HookEvents);

public static class WorkflowStepCatalog
{
    private static readonly Dictionary<Column, WorkflowStepMetadata> ByColumn = new()
    {
        [Column.Backlog] = new(
            Column.Backlog,
            "backlog",
            IsAgentStep: false,
            ReadOnlyStep: true,
            InjectsMemory: false,
            HookEvents: new HashSet<string>(StringComparer.Ordinal)
            {
                "BeforeTicketStart",
            }),
        [Column.Explain] = new(
            Column.Explain,
            "explain",
            IsAgentStep: true,
            ReadOnlyStep: true,
            InjectsMemory: true,
            HookEvents: new HashSet<string>(StringComparer.Ordinal)
            {
                "BeforeWorkflowStart",
                "BeforeStepStart",
                "BeforeAgentStart",
                "AfterAgentResponse",
                "AfterStepComplete",
                "OnError",
                "OnSessionCancelled",
            }),
        [Column.Plan] = new(
            Column.Plan,
            "plan",
            IsAgentStep: true,
            ReadOnlyStep: true,
            InjectsMemory: true,
            HookEvents: new HashSet<string>(StringComparer.Ordinal)
            {
                "BeforeStepStart",
                "BeforeAgentStart",
                "AfterAgentResponse",
                "AfterStepComplete",
                "OnReworkRequested",
                "OnError",
                "OnSessionCancelled",
            }),
        [Column.PlanReview] = new(
            Column.PlanReview,
            "planReview",
            IsAgentStep: true,
            ReadOnlyStep: true,
            InjectsMemory: true,
            HookEvents: new HashSet<string>(StringComparer.Ordinal)
            {
                "BeforeStepStart",
                "BeforeAgentStart",
                "AfterAgentResponse",
                "AfterStepComplete",
                "OnPlanRejected",
                "OnError",
                "OnSessionCancelled",
            }),
        [Column.Implement] = new(
            Column.Implement,
            "implement",
            IsAgentStep: true,
            ReadOnlyStep: false,
            InjectsMemory: true,
            HookEvents: new HashSet<string>(StringComparer.Ordinal)
            {
                "BeforeStepStart",
                "BeforeAgentStart",
                "AfterAgentResponse",
                "AfterStepComplete",
                "OnReworkRequested",
                "OnError",
                "OnSessionCancelled",
            }),
        [Column.Testing] = new(
            Column.Testing,
            "testing",
            IsAgentStep: false,
            ReadOnlyStep: true,
            InjectsMemory: false,
            HookEvents: new HashSet<string>(StringComparer.Ordinal)
            {
                "BeforeStepStart",
                "BeforeTesting",
                "AfterTesting",
                "AfterStepComplete",
                "OnError",
                "OnSessionCancelled",
            }),
        [Column.CodeReview] = new(
            Column.CodeReview,
            "codeReview",
            IsAgentStep: true,
            ReadOnlyStep: true,
            InjectsMemory: true,
            HookEvents: new HashSet<string>(StringComparer.Ordinal)
            {
                "BeforeStepStart",
                "BeforeAgentStart",
                "AfterAgentResponse",
                "AfterStepComplete",
                "OnCodeRejected",
                "OnError",
                "OnSessionCancelled",
            }),
        [Column.Done] = new(
            Column.Done,
            "done",
            IsAgentStep: false,
            ReadOnlyStep: true,
            InjectsMemory: false,
            HookEvents: new HashSet<string>(StringComparer.Ordinal)
            {
                "AfterWorkflowComplete",
            }),
    };

    private static readonly Dictionary<string, WorkflowStepMetadata> ByName =
        ByColumn.Values.ToDictionary(v => v.Name, StringComparer.OrdinalIgnoreCase);

    public static WorkflowStepMetadata Get(Column column) => ByColumn[column];

    public static bool TryParse(string? value, out WorkflowStepMetadata metadata)
    {
        if (!string.IsNullOrWhiteSpace(value) && ByName.TryGetValue(value.Trim(), out var found))
        {
            metadata = found;
            return true;
        }

        metadata = default!;
        return false;
    }
}
