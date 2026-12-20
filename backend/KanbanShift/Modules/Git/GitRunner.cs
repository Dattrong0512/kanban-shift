using System.Collections;
using System.Diagnostics;
using System.Text;
using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Infrastructure.Processes;

namespace KanbanShift.Modules.Git;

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
    private static readonly AsyncLocal<Action<string, IReadOnlyList<string>>?> SpawnObserver = new();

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

    public static async Task<GitResult> RunAsync(
        string workingDirectory,
        IEnumerable<string> args,
        TimeSpan? timeout = null,
        IReadOnlyDictionary<string, string>? environment = null,
        bool readOnly = false,
        bool literalPathspecs = false,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var git = GitPath.Value ?? throw new GitOperationException("git_missing", "Git is not installed or not on PATH.");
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

        foreach (var arg in argList)
        {
            psi.ArgumentList.Add(arg);
        }

        psi.Environment.Clear();
        foreach (var (key, value) in BuildEnvironment(environment))
        {
            psi.Environment[key] = value;
        }

        ct.ThrowIfCancellationRequested();

        using var process = Process.Start(psi) ?? throw new GitOperationException("git_failed", "Could not start git.");
        SpawnObserver.Value?.Invoke(workingDirectory, argList);
        process.StandardInput.Close();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout ?? DefaultTimeout);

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
        var result = await RunAsync(workingDirectory, args, timeout, environment, readOnly, literalPathspecs, ct).ConfigureAwait(false);

        if (!result.Ok)
        {
            throw new GitOperationException(errorCode, result.Message, result.Stderr);
        }

        return result.Stdout;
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
