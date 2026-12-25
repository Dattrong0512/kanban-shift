using System.Diagnostics;
using System.Text;
using KanbanShift.Infrastructure.Processes;

namespace KanbanShift.Infrastructure.MacOs;

/// <summary>The shell that the user chose for this Mac.</summary>
internal static class MacShell
{
    private const string Marker = "KANBANSHIFT_ENVIRONMENT";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    public static string UserShell() =>
        Environment.GetEnvironmentVariable("SHELL") is { Length: > 0 } shell && Path.IsPathRooted(shell) && ExecutableFile.IsProgram(shell) ? shell : "/bin/zsh";

    /// <summary>
    /// The user's private folder for caches, in <c>/var/folders</c>. The path of a socket may have 103 bytes, which a folder below the home folder can
    /// exceed, and macOS removes old files from the temporary folder next to it.
    /// </summary>
    public static string CacheFolder()
    {
        var name = new byte[1024];
        var length = (int)LibC.confstr(LibC.CS_DARWIN_USER_CACHE_DIR, name, (nuint)name.Length);
        return length > 1 && length <= name.Length
            ? Encoding.UTF8.GetString(name, 0, length - 1)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches");
    }

    /// <summary>
    /// An app that Finder starts gets a PATH without Homebrew, Node.js and the agents. The user's shell knows the real one.
    /// In a terminal the PATH is already right.
    /// </summary>
    public static void UseLoginPath()
    {
        if (!OperatingSystem.IsMacOS() || Environment.GetEnvironmentVariable("TERM") is { Length: > 0 })
        {
            return;
        }

        if (ReadLoginPath(UserShell()) is { } path)
        {
            Environment.SetEnvironmentVariable("PATH", path);
        }
    }

    /// <returns>The PATH after the shell read the user's profile, or null when it did not answer.</returns>
    internal static string? ReadLoginPath(string shell)
    {
        // The profile may print a greeting, so the answer starts after the marker.
        var start = new ProcessStartInfo(shell)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[] { "-i", "-l", "-c", $"echo {Marker}; /usr/bin/env" })
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(start)!;
            process.StandardInput.Close();
            process.ErrorDataReceived += static (_, _) => { };
            process.BeginErrorReadLine();
            var output = process.StandardOutput.ReadToEndAsync();
            if (!output.Wait(Limit))
            {
                process.Kill(entireProcessTree: true);
                return null;
            }

            return output.Result.Split('\n')
                .SkipWhile(line => line != Marker)
                .FirstOrDefault(line => line.StartsWith("PATH=", StringComparison.Ordinal))?["PATH=".Length..] is { Length: > 0 } path
                ? path
                : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or AggregateException)
        {
            return null;
        }
    }
}
