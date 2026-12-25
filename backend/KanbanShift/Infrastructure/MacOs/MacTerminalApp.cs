using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;

namespace KanbanShift.Infrastructure.MacOs;

/// <summary>Opens a command in the Terminal app, where the user signs in to a provider (D5).</summary>
internal static class MacTerminalApp
{
    /// <summary>Completes when the command ended or the window closed: the script then removes itself.</summary>
    [UnsupportedOSPlatform("windows")]
    public static async Task OpenAsync(string title, string executable, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment, CancellationToken ct)
    {
        var script = Path.Combine(Path.GetTempPath(), $"kanban-shift-{Guid.NewGuid():N}.command");
        await File.WriteAllTextAsync(script, Script(title, executable, arguments, environment), ct).ConfigureAwait(false);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using (var open = Process.Start(new ProcessStartInfo("/usr/bin/open", ["-a", "Terminal", script]))!)
        {
            await open.WaitForExitAsync(ct).ConfigureAwait(false);
            if (open.ExitCode != 0)
            {
                File.Delete(script);
                return;
            }
        }

        while (File.Exists(script))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
        }
    }

    internal static string Script(string title, string executable, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment)
    {
        var script = new StringBuilder("#!/bin/bash\ntrap 'rm -f \"$0\"' EXIT\ntrap 'exit 1' HUP INT TERM\ncd \"$HOME\"\nclear\n");
        script.Append("printf '\\033]0;%s\\007' ").Append(Quote(title)).Append('\n');
        foreach (var (key, value) in environment ?? new Dictionary<string, string>())
        {
            script.Append("export ").Append(key).Append('=').Append(Quote(value)).Append('\n');
        }

        // The PATH of KanbanShift: a script of npm needs to find Node.js.
        script.Append("export PATH=").Append(Quote(Environment.GetEnvironmentVariable("PATH") ?? "")).Append('\n');
        script.AppendJoin(' ', arguments.Prepend(executable).Select(Quote));
        // The window stays open after an error so that the user can read it.
        script.Append(" || read -r -p 'Press Enter to close. '\n");
        return script.ToString();
    }

    private static string Quote(string text) => "'" + text.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
