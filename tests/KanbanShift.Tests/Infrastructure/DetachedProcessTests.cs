using System.ComponentModel;
using System.Diagnostics;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Windows;

namespace KanbanShift.Tests;

public class DetachedProcessTests
{
    private const string HelperModeEnv = "KS_TEST_BREAKAWAY_MODE";
    private const string HelperOutFileEnv = "KS_TEST_BREAKAWAY_OUTFILE";

    [Fact]
    public void Quotes_windows_arguments_and_builds_the_command_line()
    {
        Assert.Equal("\"\"", DetachedProcessLauncher.QuoteArgument(""));
        Assert.Equal("--port", DetachedProcessLauncher.QuoteArgument("--port"));
        Assert.Equal("\"C:\\Program Files\\KanbanShift\\kanban-shift.exe\"", DetachedProcessLauncher.QuoteArgument(@"C:\Program Files\KanbanShift\kanban-shift.exe"));
        Assert.Equal("\"C:\\Program Files\\\\\"", DetachedProcessLauncher.QuoteArgument(@"C:\Program Files\"));
        Assert.Equal("\"C:\\a b\\\\\\\\\"", DetachedProcessLauncher.QuoteArgument(@"C:\a b\\"));
        Assert.Equal("\"say \\\"hello\\\"\"", DetachedProcessLauncher.QuoteArgument("say \"hello\""));
        Assert.Equal("\"a\\\\\\\"b\"", DetachedProcessLauncher.QuoteArgument("a\\\"b"));

        var cmdLine = DetachedProcessLauncher.BuildCommandLine(
            @"C:\Program Files\KanbanShift\kanban-shift.exe",
            ["--port", "1234", "--folder", @"C:\My Apps\kanban-shift.exe"]);
        Assert.Equal(
            "\"C:\\Program Files\\KanbanShift\\kanban-shift.exe\" --port 1234 --folder \"C:\\My Apps\\kanban-shift.exe\"",
            cmdLine);
    }

    [Fact(Skip = "macOS only", SkipUnless = nameof(TestOs.IsMac), SkipType = typeof(TestOs))]
    public async Task Detached_process_outlives_the_program_that_started_it()
    {
        using var dir = new TempDir();
        var file = Path.Combine(dir.Path, "allow.txt");
        using var job = new JobObject(allowBreakaway: true);
        using var parent = StartHelperInJob(Path.Combine(AppContext.BaseDirectory, "KanbanShift.Tests"), job, "allow", file);
        var line = await WaitForOutputFileAsync(file, parent, TimeSpan.FromSeconds(20));
        var detached = int.Parse(line["SURVIVED:".Length..], System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            parent.Kill();
            Assert.True(parent.WaitForExit(5000));
            await Task.Delay(250, TestContext.Current.CancellationToken);
            job.Dispose();
            Assert.True(ProcessInfo.IsAlive(detached), "The detached program must survive the end of its parent.");
        }
        finally
        {
            KillProcessQuietly(detached);
        }
    }

    [Fact(Skip = "Windows only", SkipUnless = nameof(TestOs.IsWindows), SkipType = typeof(TestOs))]
    public async Task Detached_process_breaks_away_from_allowBreakaway_job_while_default_job_traps_children()
    {
        using var dir = new TempDir();
        var testHostExe = Path.Combine(AppContext.BaseDirectory, TestOs.Exe("KanbanShift.Tests"));
        Assert.True(File.Exists(testHostExe), $"Expected test host executable at '{testHostExe}'.");

        // Part 1: Child inside JobObject(allowBreakaway: true) spawns grandchild via DetachedProcessLauncher.StartDetached.
        // Closing allowJob MUST kill the child while the detached grandchild SURVIVES.
        var allowOutFile = Path.Combine(dir.Path, "allow.txt");
        int? survivedPid = null;
        try
        {
            using var allowJob = new JobObject(allowBreakaway: true);
            using var child = StartHelperInJob(testHostExe, allowJob, "allow", allowOutFile);

            var line = await WaitForOutputFileAsync(allowOutFile, child, TimeSpan.FromSeconds(20));
            Assert.StartsWith("SURVIVED:", line, StringComparison.Ordinal);
            survivedPid = int.Parse(line["SURVIVED:".Length..], System.Globalization.CultureInfo.InvariantCulture);

            Assert.True(allowJob.Contains(child.Id), "Child helper should be inside allowJob.");
            Assert.False(allowJob.Contains(survivedPid.Value), "Detached grandchild must break away from allowJob.");
            Assert.True(ProcessInfo.IsAlive(survivedPid.Value), "Detached grandchild should be running.");

            // Close allowJob (KILL_ON_JOB_CLOSE): child must die, detached grandchild must survive.
            allowJob.Dispose();

            Assert.True(child.WaitForExit(5000), "Child inside allowJob should exit when allowJob closes.");
            await Task.Delay(250);
            Assert.True(ProcessInfo.IsAlive(survivedPid.Value), "Detached grandchild must survive allowJob closure.");
        }
        finally
        {
            if (survivedPid is { } pid)
            {
                KillProcessQuietly(pid);
            }
        }

        // Part 2: Child inside default JobObject() (allowBreakaway: false) MUST be denied CREATE_BREAKAWAY_FROM_JOB
        // (ERROR_ACCESS_DENIED = 5), and normal children MUST stay trapped and die when lockedJob closes.
        var lockedOutFile = Path.Combine(dir.Path, "locked.txt");
        int? trappedPid = null;
        try
        {
            using var lockedJob = new JobObject();
            using var child = StartHelperInJob(testHostExe, lockedJob, "locked", lockedOutFile);

            var line = await WaitForOutputFileAsync(lockedOutFile, child, TimeSpan.FromSeconds(20));
            Assert.StartsWith("DENIED:5;TRAPPED:", line, StringComparison.Ordinal);
            trappedPid = int.Parse(line["DENIED:5;TRAPPED:".Length..], System.Globalization.CultureInfo.InvariantCulture);

            Assert.True(lockedJob.Contains(child.Id), "Child helper should be inside lockedJob.");
            Assert.True(lockedJob.Contains(trappedPid.Value), "Grandchild in default JobObject must remain trapped.");

            lockedJob.Dispose();

            Assert.True(child.WaitForExit(5000), "Child inside lockedJob should exit when lockedJob closes.");
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (ProcessInfo.IsAlive(trappedPid.Value) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50);
            }

            Assert.False(ProcessInfo.IsAlive(trappedPid.Value), "Trapped grandchild must die when default JobObject closes.");
        }
        finally
        {
            if (trappedPid is { } pid)
            {
                KillProcessQuietly(pid);
            }
        }
    }

    [Fact]
    public async Task Breakaway_child_helper()
    {
        var mode = Environment.GetEnvironmentVariable(HelperModeEnv);
        var outFile = Environment.GetEnvironmentVariable(HelperOutFileEnv);
        if (string.IsNullOrEmpty(mode) || string.IsNullOrEmpty(outFile))
        {
            return;
        }

        if (mode == "allow")
        {
            var detachedPid = DetachedProcessLauncher.StartDetached(TestOs.Shell, TestOs.ShellArguments(TestOs.WaitInChild));
            await WriteAtomicallyAsync(outFile, $"SURVIVED:{detachedPid}");
            await Task.Delay(TimeSpan.FromSeconds(30));
            return;
        }

        if (mode == "locked")
        {
            var win32Error = 0;
            try
            {
                var unexpectedPid = DetachedProcessLauncher.StartDetached(TestOs.Shell, TestOs.ShellArguments("exit 0"));
                KillProcessQuietly(unexpectedPid);
            }
            catch (Win32Exception ex)
            {
                win32Error = ex.NativeErrorCode;
            }

            using var trapped = TestOs.StartShell(TestOs.WaitInChild);
            await WriteAtomicallyAsync(outFile, $"DENIED:{win32Error};TRAPPED:{trapped.Id}");
            await Task.Delay(TimeSpan.FromSeconds(30));
        }
    }

    private static Process StartHelperInJob(string testHostExe, JobObject job, string mode, string outFile)
    {
        var psi = new ProcessStartInfo(testHostExe)
        {
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            StartSuspended = true,
        };
        psi.ArgumentList.Add("-method");
        psi.ArgumentList.Add("KanbanShift.Tests.DetachedProcessTests.Breakaway_child_helper");
        psi.ArgumentList.Add("-reporter");
        psi.ArgumentList.Add("silent");
        psi.Environment[HelperModeEnv] = mode;
        psi.Environment[HelperOutFileEnv] = outFile;

        var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start breakaway child helper.");
        try
        {
            job.Assign(process.SafeHandle);
            process.SafeHandle.Resume();
            return process;
        }
        catch
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
            }

            process.Dispose();
            throw;
        }
    }

    private static async Task<string> WaitForOutputFileAsync(string outFile, Process child, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(outFile))
            {
                try
                {
                    return (await File.ReadAllTextAsync(outFile)).Trim();
                }
                catch (IOException)
                {
                    // The helper created the file and is still writing it.
                    await Task.Delay(50);
                    continue;
                }
            }

            if (child.HasExited)
            {
                throw new InvalidOperationException($"Breakaway helper exited early with code {child.ExitCode} before writing output.");
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Timed out waiting for breakaway helper output at '{outFile}'.");
    }

    private static async Task WriteAtomicallyAsync(string targetPath, string content)
    {
        var tmp = targetPath + ".tmp";
        await File.WriteAllTextAsync(tmp, content);
        File.Move(tmp, targetPath, overwrite: true);
    }

    private static void KillProcessQuietly(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(3000);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
        }
    }
}
