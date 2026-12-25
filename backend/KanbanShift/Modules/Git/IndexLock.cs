using KanbanShift.Infrastructure.MacOs;
using Microsoft.Win32.SafeHandles;

namespace KanbanShift.Modules.Git;

/// <param name="Exists">A lock file is there now.</param>
/// <param name="AgeSeconds">Time since the last write to it.</param>
/// <param name="Reason">Why it cannot be removed now; null when it can.</param>
internal sealed record IndexLockState(bool Exists, long AgeSeconds, string? Reason);

/// <summary>
/// The <c>index.lock</c> of one checkout. Git leaves it behind when it is killed during a write. It is only removed when the user
/// asks for it (D26). A linked worktree has its own lock in its own Git directory.
/// </summary>
internal static class IndexLock
{
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(60);

    private static string? PathOf(string checkout) =>
        WorkspaceGitCache.TryResolveGitDirs(checkout, out var gitDir, out _) ? Path.Combine(gitDir, "index.lock") : null;

    public static bool Exists(string checkout) => PathOf(checkout) is { } path && File.Exists(path);

    public static IndexLockState Read(string checkout, DateTime utcNow)
    {
        if (PathOf(checkout) is not { } path || !File.Exists(path))
        {
            return Gone;
        }

        var age = utcNow - File.GetLastWriteTimeUtc(path);

        if (age <= StaleAfter)
        {
            return TooYoung(age);
        }

        try
        {
            using var handle = OpenAlone(path, FileOptions.None);
            age = utcNow - File.GetLastWriteTimeUtc(handle);
            return age > StaleAfter ? new IndexLockState(true, Seconds(age), null) : TooYoung(age);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Gone;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new IndexLockState(true, Seconds(age), "A running program is using the lock. Wait for it to finish.");
        }
    }

    /// <summary>Removes a stale lock, or says why not. Checks everything again, because the user may have waited before confirming.</summary>
    public static void Remove(string checkout, DateTime utcNow)
    {
        var state = Read(checkout, utcNow);

        if (!state.Exists)
        {
            return;
        }

        if (state.Reason is not null)
        {
            throw new GitOperationException("lock_in_use", state.Reason);
        }

        try
        {
            using var handle = OpenAlone(PathOf(checkout)!, FileOptions.DeleteOnClose);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Already gone.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new GitOperationException("lock_in_use", "The lock could not be removed. A running program is using it.", ex.Message);
        }
    }

    /// <summary>A running Git keeps its handle open. Windows then refuses to open the file exclusively; macOS has to be asked.</summary>
    private static SafeFileHandle OpenAlone(string path, FileOptions options) =>
        OperatingSystem.IsMacOS() && MacProcess.HasOpen(path)
            ? throw new IOException("Another program has the file open.")
            : File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, options);

    private static IndexLockState Gone => new(false, 0, "This checkout has no Git lock now. Try again.");

    private static IndexLockState TooYoung(TimeSpan age) =>
        new(true, Seconds(age), $"The lock is only {Seconds(age)} seconds old. Wait until it is older than {StaleAfter.TotalSeconds:0} seconds.");

    private static long Seconds(TimeSpan age) => Math.Max(0, (long)age.TotalSeconds);
}
