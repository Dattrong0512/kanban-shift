using System.Diagnostics;
using KanbanShift.Infrastructure.MacOs;

namespace KanbanShift.Infrastructure.Processes;

/// <summary>
/// Opens a visible console for commands the user must run themselves (provider login, D5): KanbanShift never sees the
/// credentials. Tests replace it to capture the command instead of opening a window.
/// </summary>
public interface ITerminalLauncher
{
    /// <summary>
    /// Opens the command in a visible console window and returns a task that completes when that console process exits.
    /// </summary>
    Task Open(string title, string executable, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken ct = default);
}

public sealed class TerminalLauncher : ITerminalLauncher
{
    public Task Open(string title, string executable, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken ct = default)
    {
        if (OperatingSystem.IsMacOS())
        {
            return MacTerminalApp.OpenAsync(title, executable, arguments, environment, ct);
        }

        // UseShellExecute opens a new console window; environment for the command is set inside it.
        // /c closes automatically once the command succeeds so KanbanShift can re-probe auth right away;
        // || pause keeps the window open on failure so the user can read the error output.
        var psi = new ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            BuildCommandArguments(title, executable, arguments, environment))
        {
            UseShellExecute = true,
        };

        // A separate console window owned by the user, deliberately outside the session job objects.
        var process = Process.Start(psi);
        if (process is null)
        {
            return Task.CompletedTask;
        }

        return WaitForExitAndDisposeAsync(process, ct);
    }

    internal static string BuildCommandArguments(string title, string executable, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var setup = environment is null ? "" : string.Concat(environment.Select(kv => $"set \"{kv.Key}={kv.Value}\" && "));
        var args = arguments.Count == 0 ? "" : " " + string.Join(' ', arguments);
        return $"/c title {title} && {setup}\"{executable}\"{args} || pause";
    }

    private static async Task WaitForExitAndDisposeAsync(Process process, CancellationToken ct)
    {
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutdown cancellation: leave the user-owned console window running and stop waiting.
        }
        catch (InvalidOperationException)
        {
            // Process already exited or had no waitable handle.
        }
        finally
        {
            process.Dispose();
        }
    }
}
