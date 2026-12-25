using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace KanbanShift.Infrastructure.Windows;

/// <summary>
/// Launches a detached child process that breaks away from the current app Job Object (D2, D9).
/// Used for self-update restart handoffs and for programs that the user opens: both survive the exit of KanbanShift.
/// </summary>
public static class DetachedProcessLauncher
{
    private const int ErrorAccessDenied = 5;

    public static int StartDetached(string executablePath, IReadOnlyList<string> arguments, string? workingDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(arguments);
        if (!OperatingSystem.IsWindows())
        {
            var start = new ProcessStartInfo(Path.GetFullPath(executablePath), arguments)
            {
                WorkingDirectory = workingDirectory ?? "",
                StartDetached = true,
                InheritedHandles = [],
            };
            using var process = Process.Start(start)!;
            return process.Id;
        }

        return StartCommandLine(executablePath, BuildCommandLine(Path.GetFullPath(executablePath), arguments), workingDirectory, Kernel32.CREATE_BREAKAWAY_FROM_JOB);
    }

    /// <summary>Like <see cref="StartDetached"/>, but also starts when the job of this process does not let go of its children, such as in some editors.</summary>
    internal static int StartInBackground(string executablePath, IReadOnlyList<string> arguments, string? workingDirectory)
    {
        try
        {
            return StartDetached(executablePath, arguments, workingDirectory);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorAccessDenied)
        {
            return StartCommandLine(executablePath, BuildCommandLine(Path.GetFullPath(executablePath), arguments), workingDirectory, 0);
        }
    }

    /// <summary>For Windows programs that read their arguments in their own way. The caller quotes them.</summary>
    internal static int StartDetachedRaw(string executablePath, string arguments) =>
        StartCommandLine(executablePath, QuoteArgument(Path.GetFullPath(executablePath)) + " " + arguments, null, Kernel32.CREATE_BREAKAWAY_FROM_JOB);

    private static int StartCommandLine(string executablePath, string commandLine, string? workingDirectory, uint jobFlag)
    {
        var fullExecutablePath = Path.GetFullPath(executablePath);
        var currentDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory;

        var startupInfo = new Kernel32.STARTUPINFOW
        {
            cb = Marshal.SizeOf<Kernel32.STARTUPINFOW>(),
        };

        var creationFlags = jobFlag | Kernel32.CREATE_NEW_PROCESS_GROUP | Kernel32.DETACHED_PROCESS | Kernel32.CREATE_NO_WINDOW;

        var commandLineBuffer = Marshal.StringToHGlobalUni(commandLine);
        try
        {
            if (!Kernel32.CreateProcessW(
                    fullExecutablePath,
                    commandLineBuffer,
                    0,
                    0,
                    bInheritHandles: false,
                    creationFlags,
                    0,
                    currentDirectory,
                    ref startupInfo,
                    out var processInfo))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), $"CreateProcessW failed for '{fullExecutablePath}'.");
            }

            if (processInfo.hThread != 0)
            {
                Kernel32.CloseHandle(processInfo.hThread);
            }

            if (processInfo.hProcess != 0)
            {
                Kernel32.CloseHandle(processInfo.hProcess);
            }

            return unchecked((int)processInfo.dwProcessId);
        }
        finally
        {
            Marshal.FreeHGlobal(commandLineBuffer);
        }
    }

    public static string BuildCommandLine(string executablePath, IReadOnlyList<string> arguments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(arguments);

        var sb = new StringBuilder();
        sb.Append(QuoteArgument(executablePath));
        foreach (var argument in arguments)
        {
            sb.Append(' ');
            sb.Append(QuoteArgument(argument));
        }

        return sb.ToString();
    }

    public static string QuoteArgument(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);

        if (argument.Length == 0)
        {
            return "\"\"";
        }

        var needsQuotes = false;
        foreach (var c in argument)
        {
            if (c is ' ' or '\t' or '\n' or '\v' or '"')
            {
                needsQuotes = true;
                break;
            }
        }

        if (!needsQuotes)
        {
            return argument;
        }

        var sb = new StringBuilder(argument.Length + 2);
        sb.Append('"');

        var i = 0;
        while (i < argument.Length)
        {
            var backslashes = 0;
            while (i < argument.Length && argument[i] == '\\')
            {
                backslashes++;
                i++;
            }

            if (i == argument.Length)
            {
                sb.Append('\\', backslashes * 2);
                break;
            }

            if (argument[i] == '"')
            {
                sb.Append('\\', (backslashes * 2) + 1);
                sb.Append('"');
            }
            else
            {
                sb.Append('\\', backslashes);
                sb.Append(argument[i]);
            }

            i++;
        }

        sb.Append('"');
        return sb.ToString();
    }
}
