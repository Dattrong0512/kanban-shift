using System.Diagnostics;
using System.Text;
using KanbanShift.Infrastructure.Diagnostics;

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
/// - never prompts in a terminal (GIT_TERMINAL_PROMPT=0) and prints English messages (LC_ALL=C) so output is parseable;
/// - ignores GIT_DIR / GIT_WORK_TREE / GIT_INDEX_FILE inherited from the parent (only the caller may set them);
/// - enables long paths for this invocation only (D29: never written to the user's config).
/// </summary>
internal static class GitRunner
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan NetworkTimeout = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan HookTimeout = TimeSpan.FromMinutes(10);

    private static readonly string[] InheritedVariablesToDrop =
    [
        "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES",
        "GIT_NAMESPACE", "GIT_PREFIX", "GIT_COMMON_DIR",
    ];

    private static readonly Lazy<string?> GitPath = new(() => CommandProbe.Find("git"));

    public static bool IsAvailable => GitPath.Value is not null;

    public static async Task<GitResult> RunAsync(
        string workingDirectory,
        IEnumerable<string> args,
        TimeSpan? timeout = null,
        IReadOnlyDictionary<string, string>? environment = null,
        bool readOnly = false,
        CancellationToken ct = default)
    {
        var git = GitPath.Value ?? throw new GitOperationException("git_missing", "Git is not installed or not on PATH.");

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

        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.quotepath=false");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("color.ui=never");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.longpaths=true");

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        foreach (var name in InheritedVariablesToDrop)
        {
            psi.Environment.Remove(name);
        }

        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["LC_ALL"] = "C";
        psi.Environment["LANGUAGE"] = "C";
        psi.Environment["GIT_PAGER"] = "cat";
        psi.Environment["GIT_EDITOR"] = "true";

        if (environment is not null)
        {
            foreach (var (key, value) in environment)
            {
                psi.Environment[key] = value;
            }
        }

        using var process = Process.Start(psi) ?? throw new GitOperationException("git_failed", "Could not start git.");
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
        CancellationToken ct = default)
    {
        var result = await RunAsync(workingDirectory, args, timeout, environment, readOnly, ct).ConfigureAwait(false);

        if (!result.Ok)
        {
            throw new GitOperationException(errorCode, result.Message, result.Stderr);
        }

        return result.Stdout;
    }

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
