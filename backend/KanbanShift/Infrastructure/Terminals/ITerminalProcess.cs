namespace KanbanShift.Infrastructure.Terminals;

/// <summary>A program in a terminal: in this process (ConPTY or a macOS pseudo terminal), or in the terminal daemon (D41).</summary>
public interface ITerminalProcess : IAsyncDisposable
{
    int Pid { get; }

    int? ExitCode { get; }

    bool HasExited { get; }

    /// <summary>True when the program goes on after KanbanShift stopped.</summary>
    bool OutlivesApp { get; }

    /// <summary>Keystrokes and pasted text. Never logged.</summary>
    Task WriteInputAsync(string text, CancellationToken ct = default);

    void Resize(short cols, short rows);

    /// <summary>Ends the program and everything it started.</summary>
    Task KillAsync();

    /// <summary>Stops following a program that <see cref="OutlivesApp"/>. It goes on, and no exit is reported.</summary>
    Task LeaveAsync();
}
