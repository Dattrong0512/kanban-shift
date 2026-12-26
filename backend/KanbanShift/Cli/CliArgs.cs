using System.Globalization;

namespace KanbanShift.Cli;

public enum CliCommand
{
    Launch, Help, Version, Doctor, Status, Stop, Update,

    /// <summary>For KanbanShift Desktop: start the server when needed and write its address as one line of JSON.</summary>
    Desktop,

    /// <summary>For KanbanShift Desktop: stop the server unless something works, and write the result as one line of JSON. Terminal agents go on.</summary>
    StopWhenIdle,
}

public sealed record CliArgs(
    CliCommand Command,
    string? ProjectPath,
    bool NoBrowser,
    string? Error,
    int? WaitPid = null,
    string? ReplaceExePath = null,
    bool Background = false,
    string? DesktopExe = null)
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
        ["--desktop"] = CliCommand.Desktop,
        ["--stop"] = CliCommand.StopWhenIdle,
    };

    /// <summary>
    /// <c>kanban-shift [command | path] [--no-browser]</c>. Commands win over folder names; use <c>.\doctor</c> for a folder called "doctor".
    /// </summary>
    public static CliArgs Parse(IReadOnlyList<string> args, string currentDirectory)
    {
        var noBrowser = false;
        var background = false;
        CliCommand? command = null;
        string? path = null;
        int? waitPid = null;
        string? replaceExePath = null;
        string? desktopExe = null;

        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (string.Equals(a, "--no-browser", StringComparison.OrdinalIgnoreCase))
            {
                noBrowser = true;
                continue;
            }

            if (string.Equals(a, "--background", StringComparison.OrdinalIgnoreCase))
            {
                background = true;
                continue;
            }

            if (command == CliCommand.StopWhenIdle && string.Equals(a, "--when-idle", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(a, "--desktop-exe", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Count || !Path.IsPathFullyQualified(args[i + 1]))
                {
                    return new CliArgs(CliCommand.Help, null, noBrowser, "Option '--desktop-exe' requires a full path.");
                }

                desktopExe = args[++i];
                continue;
            }

            if (string.Equals(a, "--wait-pid", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Count)
                {
                    return new CliArgs(CliCommand.Help, null, noBrowser, "Option '--wait-pid' requires a positive integer PID.");
                }

                var rawPid = args[++i];
                if (!int.TryParse(rawPid, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedPid) || parsedPid <= 0)
                {
                    return new CliArgs(CliCommand.Help, null, noBrowser, $"Invalid value '{rawPid}' for '--wait-pid'. Expected a positive integer.");
                }

                waitPid = parsedPid;
                continue;
            }

            if (string.Equals(a, "--replace-exe", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Count)
                {
                    return new CliArgs(CliCommand.Help, null, noBrowser, "Option '--replace-exe' requires a file path.");
                }

                var rawReplace = args[++i];
                if (string.IsNullOrWhiteSpace(rawReplace) || !Path.IsPathFullyQualified(rawReplace))
                {
                    return new CliArgs(CliCommand.Help, null, noBrowser, $"Invalid value '{rawReplace}' for '--replace-exe'. Expected a full path.");
                }

                try
                {
                    replaceExePath = Path.GetFullPath(rawReplace);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    return new CliArgs(CliCommand.Help, null, noBrowser, $"'{rawReplace}' is not a valid path for '--replace-exe'.");
                }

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

        return new CliArgs(command ?? CliCommand.Launch, path, noBrowser, null, waitPid, replaceExePath, background, desktopExe);
    }

    public static string HowToStop { get; } = OperatingSystem.IsWindows()
        ? "right-click the KanbanShift icon next to the clock, then Stop KanbanShift."
        : "click the KanbanShift icon in the menu bar, then Stop KanbanShift.";

    public static string HelpText { get; } = $"""
        KanbanShift — shift tickets into code. Local-first agentic Kanban for Windows and macOS.

        Usage:
          kanban-shift                 Start (or reuse) the local server in the background and open the dashboard
          kanban-shift .               Open the dashboard and offer to add the Git repository in this folder
          kanban-shift <path>          Same, for another folder
          kanban-shift doctor          Check this computer, SQLite, Git, Claude Code and Codex
          kanban-shift status          Show whether the background server is running
          kanban-shift stop            Stop the background server safely (agents and child processes included)
          kanban-shift update          Check GitHub Releases for a newer version and show how to update
          kanban-shift --version       Print the version
          kanban-shift --help          Show this help

        Options:
          --no-browser                 Start in this terminal, show the events and open no browser tab
          --background                 With --no-browser: start in the background

        To stop: {HowToStop}

        Data folder: {(OperatingSystem.IsWindows() ? @"%LOCALAPPDATA%\KanbanShift" : "~/Library/Application Support/KanbanShift")} (override with KANBANSHIFT_HOME).
        Docs: https://github.com/Dattrong0512/kanban-shift
        """;
}
