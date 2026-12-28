using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Terminals.Contracts;

/// <summary>A CLI that a chat runs in a terminal (D42). The chat owns it: it holds the workspace and the agent slot.</summary>
/// <param name="SessionId">The chat. The terminal gets the same id.</param>
/// <param name="Owner">The program whose end also ends this one, or null.</param>
/// <param name="State">What the next run of the app needs to go on. It stays in the memory of the terminal service and is never stored.</param>
/// <param name="Visible">False for a helper without a screen, such as a server. It has no terminal in the UI.</param>
public sealed record TerminalProgramRequest(
    string SessionId,
    string ProjectId,
    string? TicketId,
    ProviderKind Provider,
    string? ProfileId,
    string? Model,
    string? Effort,
    bool ReadOnly,
    string? CliSessionId,
    string WorkspacePath,
    string? CodexHome,
    string FileName,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string>? Environment,
    string? State,
    string? Owner = null,
    bool Visible = true);

public interface ITerminalProgram
{
    string Id { get; }

    /// <summary>What was given at the start or saved last.</summary>
    string? State { get; }

    /// <summary>Ends with the exit code. It never ends when the app only stops following the program.</summary>
    Task<int?> Exited { get; }

    /// <summary>The program asked for bracketed paste, so it can tell pasted text from keys.</summary>
    bool AcceptsPaste { get; }

    Task WriteAsync(string text, CancellationToken ct = default);

    Task SaveStateAsync(string state, CancellationToken ct = default);

    /// <summary>Ends the program and everything it started.</summary>
    Task StopAsync();
}

/// <summary>Runs programs in the terminal service, where they outlive the app (D41).</summary>
public interface ITerminalPrograms
{
    /// <summary>False without the terminal service: chats then run without a terminal, as before.</summary>
    bool Available { get; }

    /// <summary>The ids of all programs that still run, also those of an earlier run of the app.</summary>
    Task<IReadOnlyList<string>> ListAsync(CancellationToken ct = default);

    /// <param name="onOutput">Gets every byte in order.</param>
    Task<ITerminalProgram> StartAsync(TerminalProgramRequest request, Action<ReadOnlyMemory<byte>> onOutput, CancellationToken ct = default);

    /// <summary>A program that went on while the app was closed, or null when it is gone.</summary>
    Task<ITerminalProgram?> AdoptAsync(string id, Action<ReadOnlyMemory<byte>> onOutput, CancellationToken ct = default);
}
