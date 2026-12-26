using System.ComponentModel;
using System.Diagnostics;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Infrastructure.Windows;

namespace KanbanShift.Cli;

/// <summary>
/// Gives the terminal back: the server goes on in a process without a window, and its icon next to the clock stops it (D12).
/// </summary>
internal static class BackgroundStart
{
    private const string ChildVariable = "KANBANSHIFT_BACKGROUND_CHILD";
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(60);

    /// <summary>`--no-browser` alone stays in the terminal, for scripts and to follow the events.</summary>
    public static bool IsWanted(CliArgs cli, bool hasConsole, bool isChild) =>
        hasConsole && !isChild && cli.WaitPid is null && (cli.Background || !cli.NoBrowser);

    /// <summary>True in the process that <see cref="RunAsync"/> started. It must never start another one.</summary>
    public static bool TakeChildMark()
    {
        var isChild = Environment.GetEnvironmentVariable(ChildVariable) == "1";
        Environment.SetEnvironmentVariable(ChildVariable, null);
        return isChild;
    }

    /// <returns>The exit code, or null when the system does not allow a separate process here and the caller must run the server itself.</returns>
    public static async Task<int?> RunAsync(CliArgs cli, InstanceIdentity identity, AppPaths paths)
    {
        var firstStart = !File.Exists(paths.Database);
        string? url;
        try
        {
            url = await StartAsync(cli, identity).ConfigureAwait(false);
        }
        catch (Win32Exception)
        {
            return null;
        }

        if (url is null)
        {
            Console.Error.WriteLine($"KanbanShift did not start. Details: {paths.Logs}");
            return CliCommands.ExitProblem;
        }

        Console.WriteLine($"KanbanShift {AppInfo.Version} listening on {url}");
        Console.WriteLine($"You can close this terminal. To stop: {CliArgs.HowToStop}");
        StartSummary.Write(paths, firstStart, cli.NoBrowser ? null : DesktopShortcut.EnsureForCurrentUser());
        return CliCommands.ExitOk;
    }

    /// <returns>The address of the server, or null when it did not start.</returns>
    /// <exception cref="Win32Exception">The system does not allow a separate process here.</exception>
    public static async Task<string?> StartAsync(CliArgs cli, InstanceIdentity identity)
    {
        int pid;
        try
        {
            Environment.SetEnvironmentVariable(ChildVariable, "1");
            pid = DetachedProcessLauncher.StartInBackground(Environment.ProcessPath!, Arguments(cli), Environment.CurrentDirectory);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ChildVariable, null);
        }

        return await WaitForUrlAsync(pid, identity).ConfigureAwait(false);
    }

    internal static IReadOnlyList<string> Arguments(CliArgs cli)
    {
        List<string> arguments = ["--background"];
        if (cli.NoBrowser)
        {
            arguments.Add("--no-browser");
        }

        if (cli.DesktopExe is not null)
        {
            arguments.Add("--desktop-exe");
            arguments.Add(cli.DesktopExe);
        }

        if (cli.ProjectPath is not null)
        {
            arguments.Add(cli.ProjectPath);
        }

        return arguments;
    }

    private static async Task<string?> WaitForUrlAsync(int pid, InstanceIdentity identity)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < StartLimit)
        {
            // The pipe answers a moment before the web server has its port.
            using var status = await InstancePipeClient.SendAsync(identity, new { command = "status" }, TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            if (InstancePipeClient.IsOk(status) && status!.RootElement.GetProperty("url").GetString() is { Length: > 0 } url
                && !url.EndsWith(":0", StringComparison.Ordinal))
            {
                return url;
            }

            if (!IsRunning(pid))
            {
                return null;
            }

            await Task.Delay(50).ConfigureAwait(false);
        }

        return null;
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }
}
