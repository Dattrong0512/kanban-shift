using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Infrastructure.Processes;

namespace KanbanShift.Modules.Git;

internal sealed record BatchBlobResult(
    bool Found,
    bool TooLarge,
    bool BudgetExceeded,
    bool IsBlob,
    long Size,
    byte[]? Content);

internal sealed record GitResult(int ExitCode, string Stdout, string Stderr)
{
    public bool Ok => ExitCode == 0;

    /// <summary>First non-empty line of stderr (or stdout), for user-facing errors.</summary>
    public string Message
    {
        get
        {
            var text = string.IsNullOrWhiteSpace(Stderr) ? Stdout : Stderr;
            var line = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
            return line ?? $"git exited with code {ExitCode}";
        }
    }
}

/// <summary>
/// Runs git with fixed, non-shell arguments. Every call:
/// - has a timeout and kills the process tree when it expires;
/// - is stopped on cancellation only when it changes nothing: a killed write would leave a stale index.lock behind;
/// - uses the D4 allowlisted child environment plus narrow Git/SSH/proxy variables (never inheriting parent API keys or GIT_DIR/GIT_INDEX_FILE);
/// - never prompts in a terminal (GIT_TERMINAL_PROMPT=0) and prints English messages (LC_ALL=C) so output is parseable;
/// - enables long paths for this invocation only (D29: never written to the user's config).
/// </summary>
internal static class GitRunner
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan NetworkTimeout = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan HookTimeout = TimeSpan.FromMinutes(10);

    private static readonly HashSet<string> GitAllowedParentVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        "SSH_AUTH_SOCK",
        "SSH_AGENT_PID",
        "GIT_SSH",
        "GIT_SSH_COMMAND",
        "HTTP_PROXY",
        "HTTPS_PROXY",
        "ALL_PROXY",
        "NO_PROXY",
    };

    private static readonly Lazy<string?> GitPath = new(() => CommandProbe.Find("git"));

    /// <summary>
    /// The program behind the wrapper, for questions only: it puts the user's own <c>bin</c> folder before Git's tools,
    /// so commands that run hooks or an SSH client keep the wrapper.
    /// </summary>
    private static readonly Lazy<string?> ReadOnlyGitPath = new(() => WithoutWrapper(GitPath.Value));
    private static readonly AsyncLocal<Action<string, IReadOnlyList<string>>?> SpawnObserver = new();

    private static int _activeWrites;

    /// <summary>
    /// Waits until no command that changes a repository runs. The app-level job kills every child when the host exits (D9),
    /// and Git killed during a write leaves its lock file.
    /// </summary>
    internal static async Task WritesFinishedAsync(CancellationToken ct)
    {
        while (Volatile.Read(ref _activeWrites) > 0)
        {
            await Task.Delay(25, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Git for Windows puts <c>cmd\git.exe</c> on PATH, which only starts the real program: two processes per call.</summary>
    internal static string? WithoutWrapper(string? found)
    {
        var folder = Path.GetDirectoryName(found);

        if (folder is null || !Path.GetFileName(folder).Equals("cmd", StringComparison.OrdinalIgnoreCase))
        {
            return found;
        }

        var real = Path.Combine(Path.GetDirectoryName(folder)!, "mingw64", "bin", "git.exe");
        return File.Exists(real) ? real : found;
    }

    internal static IDisposable TrackSpawns(Action<string, IReadOnlyList<string>> observer)
    {
        var previous = SpawnObserver.Value;
        SpawnObserver.Value = previous is null
            ? observer
            : (dir, args) =>
            {
                previous(dir, args);
                observer(dir, args);
            };
        return new SpawnScope(previous);
    }

    private sealed class SpawnScope(Action<string, IReadOnlyList<string>>? previous) : IDisposable
    {
        public void Dispose() => SpawnObserver.Value = previous;
    }

    /// <summary>Only a real program: a batch file would read special characters of a title or branch name as commands.</summary>
    internal static string? TryFindGitHubCli() =>
        CommandProbe.Find("gh") is { } path && ExecutableFile.IsProgram(path) ? path : null;

    internal static string FindGitHubCli() =>
        TryFindGitHubCli()
        ?? throw new GitOperationException("gh_missing", "Install GitHub CLI and run gh auth login.");

    internal static string? TryFindGitLabCli() =>
        CommandProbe.Find("glab") is { } path && ExecutableFile.IsProgram(path) ? path : null;

    internal static string FindGitLabCli(string? host = null)
    {
        var login = string.IsNullOrWhiteSpace(host)
            ? "glab auth login"
            : $"glab auth login --hostname {host}";
        return TryFindGitLabCli()
            ?? throw new GitOperationException("glab_missing", $"Install GitLab CLI and run {login}.");
    }

    public static async Task<GitResult> RunAsync(
        string workingDirectory,
        IEnumerable<string> args,
        TimeSpan? timeout = null,
        IReadOnlyDictionary<string, string>? environment = null,
        bool readOnly = false,
        bool literalPathspecs = false,
        bool github = false,
        bool writesFiles = false,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        // A private index (D6) belongs to one run, so that run may be stopped like a read, unless it changes the user's files.
        var ownIndex = environment?.ContainsKey("GIT_INDEX_FILE") == true;
        var isWrite = !readOnly && (!ownIndex || writesFiles);
        var git = github
            ? FindGitHubCli()
            : (readOnly ? ReadOnlyGitPath : GitPath).Value
            ?? throw new GitOperationException("git_missing", "Git is not installed or not on PATH.");
        var argList = args as IReadOnlyList<string> ?? [.. args];

        var psi = new ProcessStartInfo(git)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };

        if (!github)
        {
            if (readOnly)
            {
                // Status/diff must not take index.lock while the user (or an agent) runs git.
                psi.ArgumentList.Add("--no-optional-locks");
            }

            if (literalPathspecs)
            {
                // Treat file-selection pathspecs literally so characters like [id] do not act as globs.
                psi.ArgumentList.Add("--literal-pathspecs");
            }

            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("core.quotepath=false");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("color.ui=never");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("core.longpaths=true");
        }

        foreach (var arg in argList)
        {
            psi.ArgumentList.Add(arg);
        }

        psi.Environment.Clear();
        foreach (var (key, value) in BuildEnvironment(environment))
        {
            psi.Environment[key] = value;
        }

        if (github)
        {
            psi.Environment["GH_PROMPT_DISABLED"] = "1";
            psi.Environment["GH_NO_UPDATE_NOTIFIER"] = "1";
        }

        ct.ThrowIfCancellationRequested();

        if (isWrite)
        {
            Interlocked.Increment(ref _activeWrites);
        }

        try
        {
            using var process = Process.Start(psi) ?? throw new GitOperationException("git_failed", "Could not start git.");
            SpawnObserver.Value?.Invoke(workingDirectory, argList);
            process.StandardInput.Close();

            var result = await WaitAsync(process, timeout ?? DefaultTimeout, isWrite ? CancellationToken.None : ct).ConfigureAwait(false);

            if (!result.Ok && !ownIndex && IsIndexLocked(workingDirectory, result.Stderr))
            {
                throw new GitOperationException("index_locked",
                    $"An index.lock file blocks Git in {Path.GetFileName(Path.TrimEndingDirectorySeparator(workingDirectory))}. "
                    + "Another Git command may be running there. Wait for it to finish and try again.",
                    result.Stderr);
            }

            return result;
        }
        finally
        {
            if (isWrite)
            {
                Interlocked.Decrement(ref _activeWrites);
            }
        }
    }

    private static bool IsIndexLocked(string workingDirectory, string stderr)
    {
        bool Has(string text) => stderr.Contains(text, StringComparison.OrdinalIgnoreCase);

        if (Has("index.lock") && Has("File exists"))
        {
            return true;
        }

        // Some commands, such as stash, do not name the lock. Without a lock file the cause is something else.
        return (Has("index.lock") || Has("could not write index") || Has("unable to write new index file") || Has("unable to write new_index file"))
            && IndexLock.Exists(workingDirectory);
    }

    private static async Task<GitResult> WaitAsync(Process process, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(cts.Token);

        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            ObserveCancelledRead(stdoutTask);
            ObserveCancelledRead(stderrTask);

            if (ct.IsCancellationRequested)
            {
                throw;
            }

            throw new GitOperationException("git_timeout", "Git did not finish in time.");
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        return new GitResult(process.ExitCode, stdout, stderr);
    }

    /// <summary>Runs git and throws <see cref="GitOperationException"/> with git's message when it fails.</summary>
    public static async Task<string> RunCheckedAsync(
        string workingDirectory,
        IEnumerable<string> args,
        string errorCode,
        TimeSpan? timeout = null,
        IReadOnlyDictionary<string, string>? environment = null,
        bool readOnly = false,
        bool literalPathspecs = false,
        CancellationToken ct = default)
    {
        // Retry only idempotent index operations, never commits, hooks or network commands.
        var retryIndex = errorCode is "stage_failed" or "unstage_failed";
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var result = await RunAsync(workingDirectory, args, timeout, environment, readOnly, literalPathspecs, ct: ct).ConfigureAwait(false);
                if (!result.Ok)
                {
                    throw new GitOperationException(errorCode, result.Message, result.Stderr);
                }

                return result.Stdout;
            }
            catch (GitOperationException ex) when (retryIndex && ex.Code == "index_locked" && attempt < 4)
            {
                await Task.Delay(100 << attempt, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Fetches multiple Git objects in a single <c>git cat-file --batch</c> subprocess using raw binary stream I/O
    /// and concurrent stdin/stdout pipes (zero N+1 spawns, bounded memory for oversized or over-budget blobs).
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, BatchBlobResult>> CatFileBatchAsync(
        string workingDirectory,
        IReadOnlyList<string> objectSpecs,
        long maxBlobBytes,
        long maxTotalBytes = long.MaxValue,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var results = new Dictionary<string, BatchBlobResult>(StringComparer.Ordinal);

        if (objectSpecs.Count == 0)
        {
            return results;
        }

        var uniqueSpecs = new List<string>(objectSpecs.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var spec in objectSpecs)
        {
            if (string.IsNullOrEmpty(spec)
                || spec.Contains('\n', StringComparison.Ordinal)
                || spec.Contains('\r', StringComparison.Ordinal)
                || spec.Contains('\0', StringComparison.Ordinal))
            {
                continue;
            }

            if (seen.Add(spec))
            {
                uniqueSpecs.Add(spec);
            }
        }

        if (uniqueSpecs.Count == 0)
        {
            return results;
        }

        var git = ReadOnlyGitPath.Value ?? throw new GitOperationException("git_missing", "Git is not installed or not on PATH.");
        string[] observerArgs = ["cat-file", "--batch"];
        string[] processArgs =
        [
            "--no-optional-locks",
            "-c",
            "core.quotepath=false",
            "-c",
            "color.ui=never",
            "-c",
            "core.longpaths=true",
            "cat-file",
            "--batch",
        ];

        return await CatFileBatchCoreAsync(
            git,
            processArgs,
            observerArgs,
            workingDirectory,
            uniqueSpecs,
            maxBlobBytes,
            maxTotalBytes,
            timeout,
            ct).ConfigureAwait(false);
    }

    internal static async Task<Dictionary<string, BatchBlobResult>> CatFileBatchCoreAsync(
        string executable,
        IReadOnlyList<string> processArgs,
        IReadOnlyList<string>? observerArgs,
        string workingDirectory,
        List<string> uniqueSpecs,
        long maxBlobBytes = long.MaxValue,
        long maxTotalBytes = long.MaxValue,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var results = new Dictionary<string, BatchBlobResult>(StringComparer.Ordinal);
        var psi = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardErrorEncoding = new UTF8Encoding(false),
        };

        foreach (var arg in processArgs)
        {
            psi.ArgumentList.Add(arg);
        }

        psi.Environment.Clear();
        foreach (var (key, value) in BuildEnvironment(null))
        {
            psi.Environment[key] = value;
        }

        ct.ThrowIfCancellationRequested();

        using var process = Process.Start(psi) ?? throw new GitOperationException("git_failed", "Could not start git.");
        if (observerArgs is not null)
        {
            SpawnObserver.Value?.Invoke(workingDirectory, observerArgs);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout ?? DefaultTimeout);
        var token = cts.Token;

        var writeTask = WriteBatchSpecsAsync(process.StandardInput, uniqueSpecs, token);
        var readTask = ReadBatchResponsesAsync(process.StandardOutput.BaseStream, uniqueSpecs, maxBlobBytes, maxTotalBytes, results, token);
        var stderrTask = process.StandardError.ReadToEndAsync(token);

        try
        {
            await Task.WhenAll(writeTask, readTask, stderrTask).ConfigureAwait(false);
            await process.WaitForExitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            ObserveCancelledTask(writeTask);
            ObserveCancelledTask(readTask);
            ObserveCancelledRead(stderrTask);

            if (ct.IsCancellationRequested)
            {
                throw;
            }

            throw new GitOperationException("git_timeout", "Git did not finish in time.");
        }
        catch (IOException ex)
        {
            TryKill(process);
            ObserveCancelledTask(writeTask);
            ObserveCancelledTask(readTask);
            ObserveCancelledRead(stderrTask);

            var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : null;
            var message = !string.IsNullOrWhiteSpace(stderr)
                ? stderr.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? ex.Message
                : ex.Message;
            throw new GitOperationException("diff_failed", message, stderr);
        }

        if (process.ExitCode != 0)
        {
            var stderr = await stderrTask.ConfigureAwait(false);
            var message = stderr.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0)
                ?? $"git exited with code {process.ExitCode}";
            throw new GitOperationException("diff_failed", message, stderr);
        }

        return results;
    }

    private static async Task WriteBatchSpecsAsync(StreamWriter stdin, List<string> specs, CancellationToken ct)
    {
        try
        {
            var stream = stdin.BaseStream;
            byte[] newline = [(byte)'\n'];

            foreach (var spec in specs)
            {
                var bytes = Encoding.UTF8.GetBytes(spec);
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                await stream.WriteAsync(newline, ct).ConfigureAwait(false);
            }

            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Child process exited early; exit code and stderr are reported by caller.
        }
        finally
        {
            try
            {
                stdin.Close();
            }
            catch (ObjectDisposedException)
            {
                // Already closed.
            }
        }
    }

    private static async Task ReadBatchResponsesAsync(
        Stream stdout,
        List<string> specs,
        long maxBlobBytes,
        long maxTotalBytes,
        Dictionary<string, BatchBlobResult> results,
        CancellationToken ct)
    {
        var reader = new BinaryStreamReader(stdout);
        long totalRead = 0;

        foreach (var spec in specs)
        {
            var header = await reader.ReadLineAsync(ct).ConfigureAwait(false);

            if (header is null)
            {
                break;
            }

            if (IsMissingHeader(header, spec))
            {
                results[spec] = new BatchBlobResult(false, false, false, false, 0, null);
                continue;
            }

            if (!TryParseBatchHeader(header, out var objectType, out var size))
            {
                results[spec] = new BatchBlobResult(false, false, false, false, 0, null);
                continue;
            }

            var isBlob = string.Equals(objectType, "blob", StringComparison.Ordinal);

            if (!isBlob)
            {
                await reader.DiscardExactAsync(size + 1, ct).ConfigureAwait(false);
                results[spec] = new BatchBlobResult(true, false, false, false, size, null);
                continue;
            }

            if (size > maxBlobBytes)
            {
                await reader.DiscardExactAsync(size + 1, ct).ConfigureAwait(false);
                results[spec] = new BatchBlobResult(true, true, false, true, size, null);
                continue;
            }

            if (size > maxTotalBytes - totalRead)
            {
                await reader.DiscardExactAsync(size + 1, ct).ConfigureAwait(false);
                results[spec] = new BatchBlobResult(true, false, true, true, size, null);
                continue;
            }

            var content = size == 0 ? [] : new byte[size];

            if (size > 0)
            {
                await reader.ReadExactAsync(content, ct).ConfigureAwait(false);
            }

            await reader.DiscardExactAsync(1, ct).ConfigureAwait(false);
            totalRead += size;
            results[spec] = new BatchBlobResult(true, false, false, true, size, content);
        }
    }

    private static bool IsMissingHeader(string header, string spec)
    {
        if (header.Equals(spec + " missing", StringComparison.Ordinal)
            || header.Equals(spec + " ambiguous", StringComparison.Ordinal))
        {
            return true;
        }

        return header.EndsWith(" missing", StringComparison.Ordinal)
            || header.EndsWith(" ambiguous", StringComparison.Ordinal);
    }

    private static bool TryParseBatchHeader(string header, out string objectType, out long size)
    {
        objectType = "";
        size = 0;

        var firstSpace = header.IndexOf(' ', StringComparison.Ordinal);
        if (firstSpace <= 0)
        {
            return false;
        }

        var secondSpace = header.IndexOf(' ', firstSpace + 1);
        if (secondSpace <= firstSpace + 1)
        {
            return false;
        }

        var oid = header.AsSpan(0, firstSpace);
        if (oid.Length is not (40 or 64))
        {
            return false;
        }

        foreach (var ch in oid)
        {
            if (!Uri.IsHexDigit(ch))
            {
                return false;
            }
        }

        objectType = header[(firstSpace + 1)..secondSpace];
        return long.TryParse(header.AsSpan(secondSpace + 1), NumberStyles.None, CultureInfo.InvariantCulture, out size);
    }

    private static void ObserveCancelledTask(Task task) =>
        _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

    private sealed class BinaryStreamReader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[16 * 1024];
        private int _offset;
        private int _count;

        public async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            using var line = new MemoryStream(128);

            while (true)
            {
                if (_offset >= _count)
                {
                    _count = await stream.ReadAsync(_buffer, ct).ConfigureAwait(false);
                    _offset = 0;

                    if (_count == 0)
                    {
                        return line.Length == 0 ? null : DecodeHeader(line);
                    }
                }

                var span = _buffer.AsSpan(_offset, _count - _offset);
                var nl = span.IndexOf((byte)'\n');

                if (nl >= 0)
                {
                    if (nl > 0)
                    {
                        line.Write(span[..nl]);
                    }

                    _offset += nl + 1;
                    return DecodeHeader(line);
                }

                line.Write(span);
                _offset = _count;
            }
        }

        public async Task ReadExactAsync(byte[] destination, CancellationToken ct)
        {
            var written = 0;

            while (written < destination.Length)
            {
                if (_offset < _count)
                {
                    var take = Math.Min(_count - _offset, destination.Length - written);
                    Buffer.BlockCopy(_buffer, _offset, destination, written, take);
                    _offset += take;
                    written += take;
                    continue;
                }

                var read = await stream.ReadAsync(destination.AsMemory(written, destination.Length - written), ct).ConfigureAwait(false);

                if (read == 0)
                {
                    throw new EndOfStreamException("Unexpected end of stream while reading git cat-file --batch output.");
                }

                written += read;
            }
        }

        public async Task DiscardExactAsync(long remaining, CancellationToken ct)
        {
            while (remaining > 0)
            {
                if (_offset < _count)
                {
                    var take = (int)Math.Min(_count - _offset, remaining);
                    _offset += take;
                    remaining -= take;
                    continue;
                }

                _count = await stream.ReadAsync(_buffer, ct).ConfigureAwait(false);
                _offset = 0;

                if (_count == 0)
                {
                    return;
                }
            }
        }

        private static string DecodeHeader(MemoryStream line)
        {
            var length = (int)line.Length;
            var raw = line.GetBuffer();

            if (length > 0 && raw[length - 1] == (byte)'\r')
            {
                length--;
            }

            return Encoding.UTF8.GetString(raw, 0, length);
        }
    }

    private static Dictionary<string, string> BuildEnvironment(IReadOnlyDictionary<string, string>? environment)
    {
        var inject = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var key = (string)entry.Key;
            if (GitAllowedParentVariables.Contains(key) || key.StartsWith("GCM_", StringComparison.OrdinalIgnoreCase))
            {
                inject[key] = (string?)entry.Value ?? string.Empty;
            }
        }

        inject["GIT_TERMINAL_PROMPT"] = "0";
        inject["LC_ALL"] = "C";
        inject["LANGUAGE"] = "C";
        inject["GIT_PAGER"] = "cat";
        inject["GIT_EDITOR"] = "true";

        if (environment is not null)
        {
            foreach (var (key, value) in environment)
            {
                inject[key] = value;
            }
        }

        return ChildEnvironment.Build(inject);
    }

    private static void ObserveCancelledRead(Task<string> readTask) =>
        _ = readTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

    private static void TryKill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }
    }
}

/// <summary>A git operation the user asked for could not be done. <see cref="Code"/> is stable for the UI.</summary>
public sealed class GitOperationException(string code, string message, string? detail = null) : Exception(message)
{
    public string Code { get; } = code;

    public string? Detail { get; } = detail;
}
