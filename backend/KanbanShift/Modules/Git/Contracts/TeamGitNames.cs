using System.Text.RegularExpressions;

namespace KanbanShift.Modules.Git.Contracts;

/// <summary>
/// D38: the names that agent teams use inside a repository. Nothing below them belongs to the user, so lists and watchers leave them out.
/// </summary>
public static partial class TeamGitNames
{
    public const string RefPrefix = "refs/kanbanshift/";

    /// <summary>
    /// Every worker's worktree is locked with this reason, followed by <c>&lt;run id&gt;/&lt;position&gt;</c>. Git keeps the reason, so the app also
    /// knows its own worktrees after a crash, and never removes one of the user.
    /// </summary>
    public const string LockReasonPrefix = "KanbanShift worker ";

    /// <summary>The refs of one run: <c>snapshot</c>, <c>worker-1</c>, and what an integration needs.</summary>
    public static string RunRefs(string runId) => RefPrefix + "runs/" + runId + "/";

    /// <summary>
    /// The complete result of an integration. It is stored before the first file is written, so an agent can compare with it when the app stopped
    /// halfway.
    /// </summary>
    public static string MergedRef(string runId) => RunRefs(runId) + "merged";

    /// <summary>True for a worktree that a team run made for one of its workers.</summary>
    public static bool IsWorker(WorktreeInfo worktree) => worktree.LockReason?.StartsWith(LockReasonPrefix, StringComparison.Ordinal) == true;

    /// <summary>A short folder name, because Windows limits the length of a path. A ticket key needs a digit after the dash, so the two never meet.</summary>
    public static string WorkerFolder(string runId, int position) => runId[^6..].ToLowerInvariant() + "-w" + position;

    /// <summary>True for a path inside a Git directory that only a team run changes: its refs, and the data that Git keeps about its worktrees.</summary>
    public static bool IsInternalPath(string pathInsideGitDirectory)
    {
        var path = pathInsideGitDirectory.Replace('\\', '/').Trim('/') + "/";
        return path.StartsWith(RefPrefix, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("logs/" + RefPrefix, StringComparison.OrdinalIgnoreCase)
            || (path.StartsWith("worktrees/", StringComparison.OrdinalIgnoreCase) && WorkerFolderPattern().IsMatch(path.Split('/')[1]));
    }

    // Git appends a number to the name when another worktree already uses it.
    [GeneratedRegex(@"^[0-9a-z]{6}-w\d+[a-z]?\d*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WorkerFolderPattern();
}
