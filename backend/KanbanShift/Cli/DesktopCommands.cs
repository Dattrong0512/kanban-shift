using System.ComponentModel;
using System.Text.Json;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Infrastructure.Windows;

namespace KanbanShift.Cli;

/// <summary>
/// What KanbanShift Desktop asks this program (D41). The answer is one line of JSON. The server is never a child of the window, so it goes on when
/// the window closes.
/// </summary>
internal static class DesktopCommands
{
    public static async Task<int> StartAsync(CliArgs cli, InstanceIdentity identity)
    {
        using var running = await AskAsync(identity, cli.DesktopExe, TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        if (running is not null)
        {
            return InstancePipeClient.IsOk(running)
                ? Forward(running)
                : Fail("An older KanbanShift is running.", $"Stop it first: {CliArgs.HowToStop}");
        }

        var logs = AppPaths.Default().Logs;
        try
        {
            var start = cli with { Command = CliCommand.Launch, NoBrowser = true };
            if (await BackgroundStart.StartAsync(start, identity).ConfigureAwait(false) is null)
            {
                return Fail("KanbanShift did not start.", $"Details: {logs}");
            }
        }
        catch (Win32Exception ex)
        {
            return Fail("Windows did not start KanbanShift.", ex.Message);
        }

        using var started = await AskAsync(identity, cli.DesktopExe, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        return InstancePipeClient.IsOk(started) ? Forward(started!) : Fail("KanbanShift started but does not answer.", $"Details: {logs}");
    }

    public static async Task<int> StopWhenIdleAsync(CliArgs cli, InstanceIdentity identity)
    {
        using var answer = await InstancePipeClient.SendAsync(identity, new
        {
            command = "stop",
            whenIdle = true,
            keepTerminals = true,
            terminalProtocol = cli.TerminalProtocol,
        }, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        if (answer is not null && !InstancePipeClient.IsOk(answer))
        {
            return Fail("KanbanShift did not stop.", "Try again.");
        }

        if (answer is not null && answer.RootElement.TryGetProperty("stopped", out var stopped) && stopped.ValueKind == JsonValueKind.False)
        {
            return Forward(answer);
        }

        return await SingleInstance.WaitUntilFreeAsync(identity, TimeSpan.FromSeconds(30)).ConfigureAwait(false)
            ? Write(new { ok = true, stopped = true })
            : Fail("KanbanShift is still stopping.", "Try again in a moment.");
    }

    /// <summary>For the tray. The Desktop program shows the window that is open already, or opens one.</summary>
    public static void OpenWindow(LaunchContext launch, BrowserLauncher browser)
    {
        if (launch.DesktopExe is not { } desktop)
        {
            browser.OpenNewSession();
            return;
        }

        try
        {
            DetachedProcessLauncher.StartInBackground(desktop, [], Path.GetDirectoryName(desktop));
        }
        catch (Win32Exception)
        {
            browser.OpenNewSession();
        }
    }

    private static Task<JsonDocument?> AskAsync(InstanceIdentity identity, string? desktopExe, TimeSpan timeout) =>
        InstancePipeClient.SendAsync(identity, new
        {
            command = "open-desktop",
            desktopExe,
        }, timeout);

    private static int Forward(JsonDocument answer)
    {
        Console.WriteLine(answer.RootElement.GetRawText());
        return CliCommands.ExitOk;
    }

    private static int Fail(string message, string hint)
    {
        Write(new { ok = false, message, hint });
        return CliCommands.ExitProblem;
    }

    private static int Write<T>(T answer)
    {
        Console.WriteLine(JsonSerializer.Serialize(answer));
        return CliCommands.ExitOk;
    }
}
