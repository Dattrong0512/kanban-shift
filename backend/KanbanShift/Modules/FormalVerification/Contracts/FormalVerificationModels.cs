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
public sealed record FormalVerificationDto(bool SolverFound, string SolverVersion, bool Automatic, FormalRunDto? Run)
{
    /// <summary>What the verification says about the code as it is now (<see cref="FormalStates"/>).</summary>
    public string State { get; init; } = FormalStates.Missing;

    /// <summary>The user's reason why the verification does not apply to this code, or null.</summary>
    public FormalWaiverDto? Waiver { get; init; }
}

public sealed record FormalWaiverDto(string Reason, long ApprovedAt);

public static class FormalStates
{
    /// <summary>Nothing was checked for this code.</summary>
    public const string Missing = "missing";

    public const string Running = "running";

    /// <summary>No rule can be broken in the model. It says nothing about the running app.</summary>
    public const string Passed = "passed";

    public const string Counterexample = "counterexample";

    /// <summary>The check did not come to a result. That is not the same as finding nothing.</summary>
    public const string Unchecked = "unchecked";

    /// <summary>The agent found no rule that can be checked. The user confirms it.</summary>
    public const string NoRules = "noRules";

    /// <summary>The user said why the verification does not apply.</summary>
    public const string Waived = "waived";
}

/// <param name="State">One of <see cref="FormalStates"/>.</param>
/// <param name="Detail">In words for the user.</param>
/// <param name="Fingerprint">The code it is about. Null when the workspace could not be read.</param>
public sealed record FormalVerdict(string State, string Detail, string? Fingerprint)
{
    public bool AllowsDone => State is FormalStates.Passed or FormalStates.Waived;
}

public sealed record SaveFormalSettingsRequest(bool Automatic);

/// <summary>A case that breaks a rule in the model, for a test in the real app.</summary>
public sealed record FormalCounterexample(string Title, string Rule, string Case);

public interface IFormalVerification
{
    /// <summary>The latest run with its rules, and the user's reason when the verification does not apply.</summary>
    Task<FormalVerificationDto> GetAsync(string ticketId, CancellationToken ct = default);

    /// <summary>Counterexamples of the latest complete run, or nothing when the code changed since.</summary>
    Task<IReadOnlyList<FormalCounterexample>> CounterexamplesAsync(string ticketId, CancellationToken ct = default);

    /// <summary>What the verification says about the ticket's code as it is now.</summary>
    Task<FormalVerdict> JudgeAsync(string ticketId, CancellationToken ct = default);

    /// <summary>Starts a run when the code as it is now has none. A run for older code is stopped. Throws <see cref="FormalVerificationException"/>.</summary>
    Task EnsureStartedAsync(string ticketId, CancellationToken ct = default);

    /// <summary>The user decided that the verification does not apply to the code as it is now, and why.</summary>
    Task WaiveAsync(string ticketId, string reason, CancellationToken ct = default);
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
