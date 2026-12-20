namespace KanbanShift.Cli;

public enum CliCommand
{
    Launch, Help, Version, Doctor, Status, Stop, Update
}

public sealed record CliArgs(CliCommand Command, string? ProjectPath, bool NoBrowser, string? Error)
{
    private static readonly Dictionary<string, CliCommand> Words = new(StringComparer.OrdinalIgnoreCase)
    {
        ["help"] = CliCommand.Help,
        ["--help"] = CliCommand.Help,
        ["-h"] = CliCommand.Help,
        ["/?"] = CliCommand.Help,
        ["--version"] = CliCommand.Version,
        ["-v"] = CliCommand.Version,
        ["version"] = CliCommand.Version,
        ["doctor"] = CliCommand.Doctor,
        ["status"] = CliCommand.Status,
        ["stop"] = CliCommand.Stop,
        ["update"] = CliCommand.Update,
    };

    /// <summary>
    /// <c>kanban-shift [command | path] [--no-browser]</c>. Commands win over folder names; use <c>.\doctor</c> for a folder called "doctor".
    /// </summary>
    public static CliArgs Parse(IReadOnlyList<string> args, string currentDirectory)
    {
        var noBrowser = false;
        CliCommand? command = null;
        string? path = null;
        foreach (var a in args)
        {
            if (string.Equals(a, "--no-browser", StringComparison.OrdinalIgnoreCase))
            {
                noBrowser = true;
                continue;
            }
            if (command is null && path is null && Words.TryGetValue(a, out var c))
            {
                command = c;
                continue;
            }
            if (a.StartsWith('-'))
            {
                return new CliArgs(CliCommand.Help, null, noBrowser, $"Unknown option '{a}'.");
            }

            if (command is not null || path is not null)
            {
                return new CliArgs(CliCommand.Help, null, noBrowser, $"Unexpected argument '{a}'.");
            }

            string full;
            try
            {
                full = Path.GetFullPath(a, currentDirectory);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return new CliArgs(CliCommand.Help, null, noBrowser, $"'{a}' is not a valid path.");
            }
            if (!Directory.Exists(full))
            {
                return new CliArgs(CliCommand.Help, null, noBrowser, $"Unknown command or folder '{a}'.");
            }

            path = Path.TrimEndingDirectorySeparator(full);
        }
        return new CliArgs(command ?? CliCommand.Launch, path, noBrowser, null);
    }

    public const string HelpText = """
        KanbanShift — shift tickets into code. Local-first agentic Kanban for Windows.

        Usage:
          kanban-shift                 Start (or reuse) the local server and open the dashboard
          kanban-shift .               Open the dashboard and offer to add the Git repository in this folder
          kanban-shift <path>          Same, for another folder
          kanban-shift doctor          Check Windows, SQLite, Git, Claude Code, Codex and long paths
          kanban-shift status          Show whether the background server is running
          kanban-shift stop            Stop the background server safely (agents and child processes included)
          kanban-shift update          Check GitHub Releases for a newer version and show how to update
          kanban-shift --version       Print the version
          kanban-shift --help          Show this help

        Options:
          --no-browser                 Start without opening a browser tab

        Data folder: %LOCALAPPDATA%\KanbanShift (override with KANBANSHIFT_HOME).
        Docs: https://github.com/Dattrong0512/kanban-shift
        """;
}
