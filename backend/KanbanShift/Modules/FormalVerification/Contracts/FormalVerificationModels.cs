namespace KanbanShift.Modules.FormalVerification.Contracts;

/// <summary>A value of a counterexample, such as role = guest.</summary>
public sealed record FormalValueDto(string Name, string Value);

/// <summary>
/// One rule of the ticket. Result: holds (no counterexample exists in the model), violated (<paramref name="Counterexample"/> breaks it),
/// unknown (the solver gave up) or invalid (the model is wrong or contradicts itself). <paramref name="Source"/> names the code that the model describes.
/// <paramref name="Note"/> says when the agent corrected the model after a counterexample. <paramref name="Script"/> is what Z3 got.
/// </summary>
public sealed record FormalCheckDto(int Number, string Title, string? Criterion, string Rule, string Source, string Result,
    IReadOnlyList<FormalValueDto> Counterexample, string? Explanation, string? Note, string Script);

/// <summary>
/// Status: running, completed, failed, cancelled or interrupted. Phase while running: installing, modelling or solving.
/// <paramref name="Stale"/>: the code changed since.
/// </summary>
public sealed record FormalRunDto(string Id, string Status, string Phase, string? Detail, string? Summary, IReadOnlyList<FormalCheckDto> Checks,
    int Revision, bool Stale, long StartedAt, long? EndedAt);

/// <summary>Formal verification of one ticket. <paramref name="Automatic"/>: it starts with every Testing step of the project.</summary>
public sealed record FormalVerificationDto(bool SolverFound, string SolverVersion, bool Automatic, FormalRunDto? Run);

public sealed record SaveFormalSettingsRequest(bool Automatic);

/// <summary>A case that breaks a rule in the model, for a test in the real app.</summary>
public sealed record FormalCounterexample(string Title, string Rule, string Case);

public interface IFormalVerification
{
    /// <summary>Counterexamples of the latest complete run, or nothing when the code changed since.</summary>
    Task<IReadOnlyList<FormalCounterexample>> CounterexamplesAsync(string ticketId, CancellationToken ct = default);
}

public static class FormalVerificationEvents
{
    /// <summary>A run started, moved on or ended (project + ticket groups): {runId, status, phase}.</summary>
    public const string Changed = "FormalVerificationChanged";
}

public sealed class FormalVerificationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
