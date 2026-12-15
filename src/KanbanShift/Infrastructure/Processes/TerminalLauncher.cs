using System.Diagnostics;

namespace KanbanShift.Infrastructure.Processes;

/// <summary>
/// Opens a visible console for commands the user must run themselves (provider login, D5): KanbanShift never sees the
/// credentials. Tests replace it to capture the command instead of opening a window.
/// </summary>
public interface ITerminalLauncher
{
    void Open(string title, string executable, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment = null);
}

public sealed class TerminalLauncher : ITerminalLauncher
{
    public void Open(string title, string executable, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment = null)
    {
        // UseShellExecute opens a new console window; environment for the command is set inside it.
        var setup = environment is null ? "" : string.Concat(environment.Select(kv => $"set \"{kv.Key}={kv.Value}\" && "));
        var command = $"title {title} && {setup}\"{executable}\" {string.Join(' ', arguments)}";
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/k " + command)
        {
            UseShellExecute = true,
        };

        // A separate console window owned by the user, deliberately outside the session job objects.
        Process.Start(psi)?.Dispose();
    }
}
