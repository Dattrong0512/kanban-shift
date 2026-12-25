namespace KanbanShift.Infrastructure.Processes;

/// <summary>Runs one command line that the user approved in the shell of this platform.</summary>
internal static class CommandShell
{
    /// <summary>For texts that tell a person or an agent which shell reads the command.</summary>
    public static string Description => OperatingSystem.IsWindows() ? "cmd.exe on Windows" : "/bin/sh on macOS";

    public static ProcessSpec Spec(string command, string directory, string kind, IReadOnlyDictionary<string, string>? environment, bool redirectStdin = true) =>
        OperatingSystem.IsWindows()
            ? new ProcessSpec(Path.Combine(Environment.SystemDirectory, "cmd.exe"), [], directory, kind, environment, redirectStdin, NewProcessGroup: true,
                RawArguments: $"/d /s /c \"{command}\"")
            : new ProcessSpec("/bin/sh", ["-c", command], directory, kind, environment, redirectStdin, NewProcessGroup: true);
}
