using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using KanbanShift.Infrastructure.MacOs;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Terminals;
using Microsoft.Win32.SafeHandles;

namespace KanbanShift.Infrastructure.Windows;

/// <summary>Launch parameters for a Windows ConPTY interactive child process (D2, D4, D9, D33).</summary>
public sealed record ConPtySpec(
    string FileName,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    string Kind,
    short Cols = 120,
    short Rows = 32,
    IReadOnlyDictionary<string, string>? InjectEnvironment = null,
    string? SessionId = null,
    string? WorkspaceId = null);

/// <summary>
/// A running child process attached to a Windows Pseudo Console (ConPTY) inside its own Job Object (D9).
/// Output bytes stream via <paramref name="onOutput"/>; input bytes are never logged or stored.
/// Disposing terminates the entire process tree, closes the ConPTY, and updates the Process Registry.
/// </summary>
public sealed class ConPtyProcess : ITerminalProcess
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly ProcessRegistry _registry;
    private readonly SafeProcessHandle _processHandle;
    private readonly MacTerminal? _macTerminal;
    private readonly FileStream _inputStream;
    private readonly FileStream _outputStream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Lock _ptyLock = new();
    private readonly TaskCompletionSource<int?> _processExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _readTask;
    private readonly Task _exitCompletionTask;
    private readonly RegisteredWaitHandle? _waitRegistration;
    private readonly NativeWaitHandle? _waitHandle;
    private bool _handleRefAdded;
    private nint _pseudoConsole;
    private int _finished;
    private int _disposed;
    private volatile bool _killRequested;
    private int? _exitCode;

    internal ConPtyProcess(
        int pid,
        SafeProcessHandle processHandle,
        JobObject job,
        nint pseudoConsole,
        SafeFileHandle inputWriteHandle,
        SafeFileHandle outputReadHandle,
        string registryId,
        ConPtySpec spec,
        ProcessRegistry registry,
        Action<ReadOnlyMemory<byte>> onOutput,
        Action<int?>? onExited)
    {
        Pid = pid;
        _processHandle = processHandle;
        Job = job;
        _pseudoConsole = pseudoConsole;
        _inputStream = new FileStream(inputWriteHandle, FileAccess.Write, bufferSize: 4096, isAsync: false);
        _outputStream = new FileStream(outputReadHandle, FileAccess.Read, bufferSize: 8192, isAsync: false);
        RegistryId = registryId;
        Spec = spec;
        _registry = registry;

        _processHandle.DangerousAddRef(ref _handleRefAdded);
        _waitHandle = new NativeWaitHandle(_processHandle);
        _waitRegistration = ThreadPool.RegisterWaitForSingleObject(
            _waitHandle,
            static (state, timedOut) => ((ConPtyProcess)state!).OnNativeProcessExited(timedOut),
            this,
            Timeout.Infinite,
            executeOnlyOnce: true);

        _readTask = Task.Factory.StartNew(
            () => ReadLoop(onOutput),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        _exitCompletionTask = Task.Run(() => CompleteExitLifecycleAsync(onExited));
    }

    internal ConPtyProcess(MacTerminal terminal, JobObject job, string registryId, ConPtySpec spec, ProcessRegistry registry, Action<ReadOnlyMemory<byte>> onOutput,
        Action<int?>? onExited)
    {
        Pid = terminal.Process.Id;
        _macTerminal = terminal;
        _processHandle = terminal.Process.SafeHandle;
        Job = job;
        _inputStream = new FileStream(terminal.Input, FileAccess.Write, bufferSize: 0, isAsync: false);
        _outputStream = new FileStream(terminal.Output, FileAccess.Read, bufferSize: 0, isAsync: false);
        RegistryId = registryId;
        Spec = spec;
        _registry = registry;
        _readTask = Task.Factory.StartNew(() => ReadLoop(onOutput), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        _exitCompletionTask = Task.Run(() => CompleteExitLifecycleAsync(onExited));
        _ = WaitForMacExitAsync(terminal.Process);
    }

    private async Task WaitForMacExitAsync(Process process)
    {
        await process.WaitForExitAsync().ConfigureAwait(false);
        _exitCode = process.ExitCode;
        _processExited.TrySetResult(_exitCode);
    }

    public int Pid { get; }

    public JobObject Job { get; }

    public string RegistryId { get; }

    public ConPtySpec Spec { get; }

    public int? ExitCode => _exitCode;

    public bool HasExited => _processExited.Task.IsCompleted;

    public bool OutlivesApp => false;

    public Task LeaveAsync() => KillAsync();

    /// <summary>Writes raw terminal input (keystrokes/paste) to the ConPTY input pipe. Never logged.</summary>
    public Task WriteInputAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(text))
        {
            return Task.CompletedTask;
        }

        return WriteInputAsync(Utf8NoBom.GetBytes(text), ct);
    }

    public async Task WriteInputAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
    {
        if (bytes.IsEmpty || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || HasExited)
            {
                return;
            }

            await _inputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await _inputStream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Process or ConPTY closed while writing.
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Resizes the Windows Pseudo Console to the requested character grid.</summary>
    public void Resize(short cols, short rows)
    {
        var clampedCols = Math.Clamp(cols, (short)20, (short)500);
        var clampedRows = Math.Clamp(rows, (short)5, (short)200);
        lock (_ptyLock)
        {
            if (_macTerminal is not null && !HasExited)
            {
                _macTerminal.Resize(clampedCols, clampedRows);
            }

            if (_pseudoConsole == 0)
            {
                return;
            }

            var size = new Kernel32.COORD
            {
                X = clampedCols,
                Y = clampedRows,
            };
            var hr = Kernel32.ResizePseudoConsole(_pseudoConsole, size);
            if (hr != 0)
            {
                throw new Win32Exception(hr, $"ResizePseudoConsole failed (0x{hr:X8}).");
            }
        }
    }

    /// <summary>Terminates the entire process tree (Job Object) and closes the ConPTY cleanly.</summary>
    public async Task KillAsync()
    {
        if (!HasExited)
        {
            _killRequested = true;
            Job.Terminate(1);
        }

        try
        {
            await _processExited.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Force close the ConPTY even if the process handle has not signalled yet.
        }

        ClosePseudoConsoleOnce();
        try
        {
            await _exitCompletionTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await FinishRegistryAsync(_killRequested ? "killed" : "exited").ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        if (!HasExited)
        {
            await KillAsync().ConfigureAwait(false);
        }
        else
        {
            ClosePseudoConsoleOnce();
            try
            {
                await _exitCompletionTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                await FinishRegistryAsync(_killRequested ? "killed" : "exited").ConfigureAwait(false);
            }
        }

        try
        {
            _inputStream.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Already closed.
        }

        try
        {
            _outputStream.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Already closed.
        }

        try
        {
            await _readTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Reader thread unblocks once handle disposal finishes.
        }

        _waitRegistration?.Unregister(null);
        _waitHandle?.Dispose();
        if (_handleRefAdded)
        {
            _processHandle.DangerousRelease();
            _handleRefAdded = false;
        }

        Job.Dispose();
        _processHandle.Dispose();
        _macTerminal?.Dispose();
        _writeLock.Dispose();
    }

    private void OnNativeProcessExited(bool timedOut)
    {
        if (timedOut)
        {
            return;
        }

        var code = TryReadExitCode(_processHandle);
        if (!_killRequested && ConPtyLauncher.IsBatchShim(Spec.FileName))
        {
            var remaining = GetRemainingJobProcessIds();
            if (remaining.Count > 0)
            {
                _ = Task.Run(() => WaitForShimChildrenAsync(code));
                return;
            }
        }

        _exitCode = code;
        _processExited.TrySetResult(code);
    }

    private List<int> GetRemainingJobProcessIds()
    {
        try
        {
            var ids = Job.ProcessIds();
            var alive = new List<int>(ids.Length);
            foreach (var pid in ids)
            {
                if (pid != Pid && pid > 0)
                {
                    alive.Add(pid);
                }
            }

            return alive;
        }
        catch (Exception ex) when (ex is Win32Exception or ObjectDisposedException)
        {
            return [];
        }
    }

    private async Task WaitForShimChildrenAsync(int? rootExitCode)
    {
        int? lastChildExitCode = null;
        while (!_killRequested && Volatile.Read(ref _disposed) == 0)
        {
            var remaining = GetRemainingJobProcessIds();
            if (remaining.Count == 0)
            {
                break;
            }

            var waitedAny = false;
            foreach (var childPid in remaining)
            {
                using var handle = ProcessInfo.Open(childPid);
                if (handle is null || handle.IsInvalid)
                {
                    continue;
                }

                waitedAny = true;
                var childCode = await WaitForProcessHandleExitAsync(handle).ConfigureAwait(false);
                if (childCode is not null)
                {
                    lastChildExitCode = childCode;
                }
            }

            if (!waitedAny)
            {
                break;
            }
        }

        var finalCode = lastChildExitCode ?? rootExitCode;
        _exitCode = finalCode;
        _processExited.TrySetResult(finalCode);
    }

    private static async Task<int?> WaitForProcessHandleExitAsync(SafeProcessHandle handle)
    {
        var existing = TryReadExitCode(handle);
        if (existing is not null)
        {
            return existing;
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var waitHandle = new NativeWaitHandle(handle);
        var reg = ThreadPool.RegisterWaitForSingleObject(
            waitHandle,
            static (state, _) => ((TaskCompletionSource<bool>)state!).TrySetResult(true),
            tcs,
            Timeout.Infinite,
            executeOnlyOnce: true);
        try
        {
            await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            reg.Unregister(null);
        }

        return TryReadExitCode(handle);
    }

    private static int? TryReadExitCode(SafeProcessHandle handle)
    {
        if (handle.IsInvalid || handle.IsClosed)
        {
            return null;
        }

        if (Kernel32.GetExitCodeProcess(handle.DangerousGetHandle(), out var rawCode) && rawCode != Kernel32.STILL_ACTIVE)
        {
            return unchecked((int)rawCode);
        }

        return null;
    }

    private async Task CompleteExitLifecycleAsync(Action<int?>? onExited)
    {
        var code = await _processExited.Task.ConfigureAwait(false);
        if (code is null && _macTerminal is null)
        {
            code = TryReadExitCode(_processHandle);
            _exitCode = code;
        }

        // ClosePseudoConsole flushes remaining buffered output and closes ConPTY's write pipe so ReadLoop receives EOF.
        ClosePseudoConsoleOnce();
        try
        {
            await _readTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Ensure the reader stops even if a grandchild held an extra reference before job termination.
            Job.Terminate(1);
        }

        await FinishRegistryAsync(_killRequested ? "killed" : "exited").ConfigureAwait(false);
        onExited?.Invoke(code);
    }

    private void ClosePseudoConsoleOnce()
    {
        lock (_ptyLock)
        {
            if (_pseudoConsole != 0)
            {
                Kernel32.ClosePseudoConsole(_pseudoConsole);
                _pseudoConsole = 0;
            }
        }
    }

    private void ReadLoop(Action<ReadOnlyMemory<byte>> onOutput)
    {
        var buffer = new byte[8192];
        try
        {
            while (true)
            {
                var read = _outputStream.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    break;
                }

                onOutput(buffer.AsMemory(0, read));
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Pipe closed as ConPTY shut down.
        }
    }

    private async Task FinishRegistryAsync(string status)
    {
        if (Interlocked.Exchange(ref _finished, 1) == 1)
        {
            return;
        }

        try
        {
            await _registry.MarkEndedAsync(RegistryId, status, _exitCode).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Database already closed during host shutdown.
        }
    }

    private sealed class NativeWaitHandle : WaitHandle
    {
        public NativeWaitHandle(SafeProcessHandle processHandle)
        {
            SafeWaitHandle = new SafeWaitHandle(processHandle.DangerousGetHandle(), ownsHandle: false);
        }
    }
}

/// <summary>
/// Spawns a Windows ConPTY child process using the D9 crash-safe sequence:
/// anonymous pipes -> CreatePseudoConsole -> PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE ->
/// CreateProcessW(CREATE_SUSPENDED, no inherited handles, D4 allowlisted environment) ->
/// AssignProcessToJobObject -> ProcessRegistry.RegisterAsync -> ResumeThread.
/// </summary>
public sealed class ConPtyLauncher(ProcessRegistry registry, SecretRedactor redactor)
{
    public async Task<ConPtyProcess> StartAsync(
        ConPtySpec spec,
        Action<ReadOnlyMemory<byte>> onOutput,
        Action<int?>? onExited = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var cols = Math.Clamp(spec.Cols, (short)20, (short)500);
        var rows = Math.Clamp(spec.Rows, (short)5, (short)200);
        if (!OperatingSystem.IsWindows())
        {
            return await StartOnMacAsync(spec, cols, rows, onOutput, onExited, ct).ConfigureAwait(false);
        }

        nint inputRead = 0;
        nint inputWrite = 0;
        nint outputRead = 0;
        nint outputWrite = 0;
        nint pseudoConsole = 0;
        nint attributeList = 0;
        var attributeListInitialized = false;
        nint commandLineBuffer = 0;
        nint environmentBuffer = 0;
        nint threadHandle = 0;
        SafeProcessHandle? processHandle = null;
        SafeFileHandle? inputWriteSafe = null;
        SafeFileHandle? outputReadSafe = null;
        JobObject? job = null;
        var assignedToJob = false;

        try
        {
            if (!Kernel32.CreatePipe(out inputRead, out inputWrite, 0, 0))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreatePipe (input) failed.");
            }

            if (!Kernel32.CreatePipe(out outputRead, out outputWrite, 0, 0))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreatePipe (output) failed.");
            }

            var size = new Kernel32.COORD
            {
                X = cols,
                Y = rows,
            };
            var hr = Kernel32.CreatePseudoConsole(size, inputRead, outputWrite, 0, out pseudoConsole);
            if (hr != 0)
            {
                throw new Win32Exception(hr, $"CreatePseudoConsole failed (0x{hr:X8}).");
            }

            // ConPTY holds its own references to these two ends; closing our copies guarantees EOF on exit.
            CloseRawHandle(ref inputRead);
            CloseRawHandle(ref outputWrite);

            nint attrSize = 0;
            Kernel32.InitializeProcThreadAttributeList(0, 1, 0, ref attrSize);
            if (attrSize <= 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "InitializeProcThreadAttributeList size query failed.");
            }

            attributeList = Marshal.AllocHGlobal(attrSize);
            if (!Kernel32.InitializeProcThreadAttributeList(attributeList, 1, 0, ref attrSize))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "InitializeProcThreadAttributeList failed.");
            }

            attributeListInitialized = true;

            // Win32 contract: for PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, lpValue is the HPCON handle itself (not &hPC).
            if (!Kernel32.UpdateProcThreadAttribute(
                    attributeList,
                    0,
                    Kernel32.PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE,
                    pseudoConsole,
                    (nint)nint.Size,
                    0,
                    0))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "UpdateProcThreadAttribute(PSEUDOCONSOLE) failed.");
            }

            // Set STARTF_USESTDHANDLES with null handles so Windows does not copy the parent's redirected stdio pipes
            // when the host runs without a console (e.g. test runners or GUI launches); ConPTY binds real console handles instead.
            var startup = new Kernel32.STARTUPINFOEXW
            {
                StartupInfo = new Kernel32.STARTUPINFOW
                {
                    cb = Marshal.SizeOf<Kernel32.STARTUPINFOEXW>(),
                    dwFlags = Kernel32.STARTF_USESTDHANDLES,
                },
                lpAttributeList = attributeList,
            };

            var (applicationName, commandLine) = BuildProcessCommand(spec.FileName, spec.Arguments);
            commandLineBuffer = Marshal.StringToHGlobalUni(commandLine);

            var env = BuildTerminalEnvironment(spec.InjectEnvironment);
            environmentBuffer = AllocateUnicodeEnvironmentBlock(env);

            job = new JobObject();
            const uint flags = Kernel32.EXTENDED_STARTUPINFO_PRESENT
                               | Kernel32.CREATE_UNICODE_ENVIRONMENT
                               | Kernel32.CREATE_SUSPENDED;
            if (!Kernel32.CreateProcessW(
                    applicationName,
                    commandLineBuffer,
                    0,
                    0,
                    bInheritHandles: false,
                    flags,
                    environmentBuffer,
                    spec.WorkingDirectory,
                    ref startup,
                    out var processInfo))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), $"CreateProcessW failed for '{spec.FileName}'.");
            }

            processHandle = new SafeProcessHandle(processInfo.hProcess, ownsHandle: true);
            threadHandle = processInfo.hThread;

            job.Assign(processHandle);
            assignedToJob = true;

            var startTicks = ProcessInfo.CreationTimeUtcTicks(processHandle)
                             ?? throw new InvalidOperationException("ConPTY process vanished before resume.");
            var redactedCommandLine = redactor.Redact(commandLine);
            var registryId = await registry.RegisterAsync(
                spec.Kind,
                (int)processInfo.dwProcessId,
                startTicks,
                redactedCommandLine,
                spec.SessionId,
                spec.WorkspaceId,
                ct).ConfigureAwait(false);

            inputWriteSafe = new SafeFileHandle(inputWrite, ownsHandle: true);
            inputWrite = 0;
            outputReadSafe = new SafeFileHandle(outputRead, ownsHandle: true);
            outputRead = 0;

            var conPty = new ConPtyProcess(
                (int)processInfo.dwProcessId,
                processHandle,
                job,
                pseudoConsole,
                inputWriteSafe,
                outputReadSafe,
                registryId,
                spec,
                registry,
                onOutput,
                onExited);

            // Transfer ownership to ConPtyProcess before resuming the thread.
            processHandle = null;
            job = null;
            pseudoConsole = 0;
            inputWriteSafe = null;
            outputReadSafe = null;

            if (Kernel32.ResumeThread(threadHandle) == unchecked((uint)-1))
            {
                var err = Marshal.GetLastPInvokeError();
                await conPty.DisposeAsync().ConfigureAwait(false);
                throw new Win32Exception(err, "ResumeThread failed for ConPTY process.");
            }

            CloseRawHandle(ref threadHandle);
            return conPty;
        }
        catch
        {
            if (assignedToJob)
            {
                job?.Terminate(1);
            }
            else if (processHandle is not null && !processHandle.IsInvalid && !processHandle.IsClosed)
            {
                Kernel32.TerminateProcess(processHandle.DangerousGetHandle(), 1);
            }

            CloseRawHandle(ref threadHandle);
            processHandle?.Dispose();
            job?.Dispose();
            if (pseudoConsole != 0)
            {
                Kernel32.ClosePseudoConsole(pseudoConsole);
            }

            inputWriteSafe?.Dispose();
            outputReadSafe?.Dispose();
            CloseRawHandle(ref inputRead);
            CloseRawHandle(ref inputWrite);
            CloseRawHandle(ref outputRead);
            CloseRawHandle(ref outputWrite);
            throw;
        }
        finally
        {
            if (attributeListInitialized)
            {
                Kernel32.DeleteProcThreadAttributeList(attributeList);
            }

            if (attributeList != 0)
            {
                Marshal.FreeHGlobal(attributeList);
            }

            if (commandLineBuffer != 0)
            {
                Marshal.FreeHGlobal(commandLineBuffer);
            }

            if (environmentBuffer != 0)
            {
                Marshal.FreeHGlobal(environmentBuffer);
            }
        }
    }

    /// <summary>The same order as on Windows: start suspended, follow, register, resume.</summary>
    private async Task<ConPtyProcess> StartOnMacAsync(ConPtySpec spec, short cols, short rows, Action<ReadOnlyMemory<byte>> onOutput, Action<int?>? onExited,
        CancellationToken ct)
    {
        var job = new JobObject();
        MacTerminal? terminal = null;
        try
        {
            var environment = BuildTerminalEnvironment(spec.InjectEnvironment);
            environment[ProcessTree.MarkVariable] = job.Mark!;
            environment.TryAdd("LANG", "en_US.UTF-8");
            terminal = MacTerminal.Start(spec, environment, cols, rows);
            job.Assign(terminal.Process.SafeHandle);
            var startTicks = ProcessInfo.CreationTimeUtcTicks(terminal.Process.Id) ?? throw new InvalidOperationException("The terminal process vanished before resume.");
            var commandLine = redactor.Redact(BuildCommandLine(spec.FileName, spec.Arguments));
            var registryId = await registry.RegisterAsync(spec.Kind, terminal.Process.Id, startTicks, commandLine, spec.SessionId, spec.WorkspaceId, ct).ConfigureAwait(false);
            var running = new ConPtyProcess(terminal, job, registryId, spec, registry, onOutput, onExited);
            if (OperatingSystem.IsMacOS())
            {
                terminal.Process.SafeHandle.Resume();
            }

            return running;
        }
        catch
        {
            terminal?.Process.Kill();
            job.Dispose();
            terminal?.Dispose();
            throw;
        }
    }

    internal static Dictionary<string, string> BuildTerminalEnvironment(IReadOnlyDictionary<string, string>? inject)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["TERM"] = "xterm-256color",
            ["COLORTERM"] = "truecolor",
        };
        if (inject is not null)
        {
            foreach (var (key, value) in inject)
            {
                merged[key] = value;
            }
        }

        return ChildEnvironment.Build(merged);
    }

    internal static (string? ApplicationName, string CommandLine) BuildProcessCommand(string fileName, IReadOnlyList<string> arguments)
    {
        if (IsBatchShim(fileName))
        {
            var cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var inner = BuildCommandLine(fileName, arguments, forBatchShim: true);
            return (cmdExe, $"\"{cmdExe}\" /d /s /c \"{inner}\"");
        }

        return (null, BuildCommandLine(fileName, arguments));
    }

    internal static bool IsBatchShim(string fileName) =>
        fileName.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

    internal static string BuildCommandLine(string fileName, IReadOnlyList<string> arguments, bool forBatchShim = false)
    {
        var sb = new StringBuilder();
        AppendWindowsArgument(sb, fileName, forBatchShim);
        foreach (var arg in arguments)
        {
            sb.Append(' ');
            AppendWindowsArgument(sb, arg, forBatchShim);
        }

        return sb.ToString();
    }

    internal static void AppendWindowsArgument(StringBuilder sb, string argument, bool forBatchShim = false)
    {
        if (argument.Length == 0)
        {
            sb.Append("\"\"");
            return;
        }

        var needsQuotes = false;
        foreach (var c in argument)
        {
            if (c is ' ' or '\t' or '\n' or '\v' or '"'
                || (forBatchShim && c is '&' or '|' or '<' or '>' or '^' or '(' or ')' or '%'))
            {
                needsQuotes = true;
                break;
            }
        }

        if (!needsQuotes)
        {
            sb.Append(argument);
            return;
        }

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
    }

    private static nint AllocateUnicodeEnvironmentBlock(IReadOnlyDictionary<string, string> environment)
    {
        var sb = new StringBuilder();
        foreach (var kv in environment.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
        }

        if (sb.Length == 0)
        {
            sb.Append('\0');
        }

        sb.Append('\0');
        var chars = sb.ToString().ToCharArray();
        var byteCount = chars.Length * sizeof(char);
        var ptr = Marshal.AllocHGlobal(byteCount);
        Marshal.Copy(chars, 0, ptr, chars.Length);
        return ptr;
    }

    private static void CloseRawHandle(ref nint handle)
    {
        if (handle != 0)
        {
            Kernel32.CloseHandle(handle);
            handle = 0;
        }
    }
}
