namespace KanbanShift.Infrastructure.Processes;

internal static class ExecutableFile
{
    private const UnixFileMode AnyExecute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    /// <summary>True for a program that starts without cmd.exe, which would read special characters of an argument as commands.</summary>
    public static bool IsProgram(string path) =>
        OperatingSystem.IsWindows()
            ? path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            : File.Exists(path) && (File.GetUnixFileMode(path) & AnyExecute) != 0;
}
