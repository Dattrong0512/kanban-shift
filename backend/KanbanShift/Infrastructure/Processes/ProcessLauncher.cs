using System.ComponentModel;
using System.Diagnostics;
using KanbanShift.Infrastructure.MacOs;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Windows;

namespace KanbanShift.Infrastructure.Processes;

public sealed record ProcessSpec(
    string FileName,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    string Kind,
    IReadOnlyDictionary<string, string>? InjectEnvironment = null,
    bool RedirectStdin = true,
    bool NewProcessGroup = false,
    string? SessionId = null,
    string? WorkspaceId = null,
    string? RawArguments = null);

public sealed record CommandOutput(int? ExitCode, string Stdout, string Stderr, bool TimedOut);

/// <summary>A child process running inside its own session job. Disposing kills the whole tree.</summary>
public sealed class ManagedProcess : IAsyncDisposable
{
    internal ManagedProcess(Process process, JobObject job, string registryId, ProcessSpec spec, ProcessRegistry registry)
    {
        Process = process;
        Job = job;
        RegistryId = registryId;
        Spec = spec;
        _registry = registry;
    }

    private readonly ProcessRegistry _registry;
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _finishing;
    private volatile bool _killRequested;

    internal void OnExited() => _ = FinishAsync();

    public Process Process { get; }
    public JobObject Job { get; }
    public string RegistryId { get; }
    public ProcessSpec Spec { get; }

    /// <summary>
    /// Graceful stop for Ctrl+C-aware children (test runners, hooks): CTRL_BREAK to the process group, wait, then kill the job.
    /// Agents use their protocol interrupt instead (PoC-Process F3).
    /// </summary>
    public async Task StopAsync(TimeSpan grace, CancellationToken ct = default)
    {
        if (Process.HasExited)
        {
            await FinishAsync().ConfigureAwait(false);
            return;
        }
        if (Spec.NewProcessGroup)
        {
            if (!AskToStop(Process.Id))
            {
                // No shared console (e.g. console-less launcher): skip waiting for an undelivered CTRL_BREAK and terminate the job directly.
                await KillAsync().ConfigureAwait(false);
                return;
            }
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(grace);
        try
        {
            await Process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // grace elapsed
        }
        await KillAsync().ConfigureAwait(false);
    }

    /// <summary>On macOS every child leads its own group.</summary>
    private static bool AskToStop(int group) =>
        OperatingSystem.IsWindows()
            ? Kernel32.GenerateConsoleCtrlEvent(Kernel32.CTRL_BREAK_EVENT, (uint)group)
            : LibC.kill(-group, LibC.SIGTERM) == 0;

    /// <summary>Kill the whole tree immediately.</summary>
    public async Task KillAsync()
    {
        if (!Process.HasExited)
        {
            _killRequested = true;
        }

        Job.Terminate();
        try
        {
            await Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (!Process.HasExited)
            {
                return;
            }
        }

        await FinishAsync().ConfigureAwait(false);
    }

    private async Task FinishAsync()
    {
        if (Interlocked.Exchange(ref _finishing, 1) == 0)
        {
            try
            {
                int? exitCode = Process.HasExited ? Process.ExitCode : null;
                await _registry.MarkEndedAsync(RegistryId, _killRequested ? "killed" : "exited", exitCode).ConfigureAwait(false);
                _finished.SetResult();
            }
            catch (Exception ex)
            {
                _finished.SetException(ex);
            }
        }

        // The exit callback can win the race, but callers still have to wait for the registry write.
        await _finished.Task.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (!Process.HasExited)
        {
            await KillAsync().ConfigureAwait(false);
        }
        else
        {
            await FinishAsync().ConfigureAwait(false);
        }

        Job.Dispose();
        Process.Dispose();
    }
}

/// <summary>
/// D9 spawn sequence (PoC-Process): StartSuspended → assign session job → Resume. KillOnParentExit as a second layer,
/// no handle inheritance besides stdio, allowlisted environment, registered in the Process Registry.
/// </summary>
public sealed class ProcessLauncher(ProcessRegistry registry, SecretRedactor redactor)
{
    public Task<ManagedProcess> StartAsync(ProcessSpec spec, CancellationToken ct = default) =>
        StartAsync(spec, static (job, process) => job.Assign(process.SafeHandle), ct);

    internal async Task<ManagedProcess> StartAsync(ProcessSpec spec, Action<JobObject, Process> assignToJob, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(spec.FileName)
        {
            WorkingDirectory = spec.WorkingDirectory,
            UseShellExecute = false,
            // Share the parent console when a new process group needs CTRL_BREAK and a console exists;
            // otherwise hide the window so console-less launches never flash a console (PoC-Process F3).
            CreateNoWindow = !(spec.NewProcessGroup && OperatingSystem.IsWindows() && Kernel32.GetConsoleWindow() != 0),
            RedirectStandardInput = spec.RedirectStdin,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
            InheritedHandles = [],
        };
        if (OperatingSystem.IsWindows())
        {
            psi.StartSuspended = true;
            psi.KillOnParentExit = true;
            psi.CreateNewProcessGroup = spec.NewProcessGroup;
        }
        else if (OperatingSystem.IsMacOS())
        {
            psi.StartSuspended = true;
            psi.StartDetached = true; // A session of its own, which JobObject follows.
        }

        if (spec.RawArguments is not null)
        {
            // cmd.exe /s /c "<command>" needs the command verbatim; ArgumentList would escape its quotes as \".
            psi.Arguments = spec.RawArguments;
        }
        else
        {
            foreach (var a in spec.Arguments)
            {
                psi.ArgumentList.Add(a);
            }
        }

        psi.Environment.Clear();
        foreach (var (k, v) in ChildEnvironment.Build(spec.InjectEnvironment))
        {
            psi.Environment[k] = v;
        }

        var job = new JobObject();
        // A caller that follows the process with a job of its own sets the mark of that job.
        if (job.Mark is { } mark && !psi.Environment.ContainsKey(ProcessTree.MarkVariable))
        {
            psi.Environment[ProcessTree.MarkVariable] = mark;
        }

        Process? p = null;
        var assigned = false;
        try
        {
            p = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {spec.FileName}.");
            assignToJob(job, p);
            assigned = true;
            var startTicks = ProcessInfo.CreationTimeUtcTicks(p.SafeHandle) ?? throw new InvalidOperationException("Process vanished before resume.");
            var commandLine = redactor.Redact(spec.RawArguments is not null ? spec.FileName + " " + spec.RawArguments
                : string.Join(' ', new[] { spec.FileName }.Concat(spec.Arguments.Select(Quote))));
            var id = await registry.RegisterAsync(spec.Kind, p.Id, startTicks, commandLine, spec.SessionId, spec.WorkspaceId, ct).ConfigureAwait(false);
            var managed = new ManagedProcess(p, job, id, spec, registry);
            p.EnableRaisingEvents = true;
            p.Exited += (_, _) => managed.OnExited();
            Resume(p);
            return managed;
        }
        catch
        {
            if (assigned)
            {
                job.Terminate();
            }
            else if (p is not null)
            {
                KillUnassigned(p);
            }

            job.Dispose();
            p?.Dispose();
            throw;
        }
    }

    private static void Resume(Process process)
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            process.SafeHandle.Resume();
        }
    }

    private static void KillUnassigned(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(2000);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Process already exited or cannot be killed.
        }
    }

    /// <summary>Runs a short command to completion (version/auth probes) inside a job, killing it after <paramref name="timeout"/>.</summary>
    public async Task<CommandOutput> RunToEndAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken ct = default)
    {
        await using var p = await StartAsync(spec with { RedirectStdin = false }, ct).ConfigureAwait(false);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var stdout = p.Process.StandardOutput.ReadToEndAsync(cts.Token);
        var stderr = p.Process.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            await p.Process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return new CommandOutput(p.Process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false), false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await p.KillAsync().ConfigureAwait(false);
            return new CommandOutput(null, "", "", true);
        }
    }

    private static string Quote(string a) => a.Contains(' ', StringComparison.Ordinal) ? $"\"{a}\"" : a;
}
