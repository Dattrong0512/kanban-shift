using KanbanShift.Modules.Git.Contracts;

namespace KanbanShift.Modules.Git;

/// <summary>Parses <c>git status --porcelain=v2 -z --branch</c> (stable, NUL-separated machine format).</summary>
internal static class GitStatusParser
{
    public static WorkingTreeStatus Parse(string output, long? lastFetchedAt, bool hasRemote = true)
    {
        string? branch = null;
        string? head = null;
        string? upstream = null;
        var ahead = 0;
        var behind = 0;
        var files = new List<FileChange>();

        var records = output.Split('\0');

        for (var i = 0; i < records.Length; i++)
        {
            var record = records[i];

            if (record.Length == 0)
            {
                continue;
            }

            if (record.StartsWith("# ", StringComparison.Ordinal))
            {
                ParseHeader(record, ref branch, ref head, ref upstream, ref ahead, ref behind);
                continue;
            }

            switch (record[0])
            {
                case '1':
                    {
                        // 1 XY sub mH mI mW hH hI path
                        var parts = record.Split(' ', 9);
                        files.AddRange(Classify(parts[8], null, parts[1], parts[2]));
                        break;
                    }
                case '2':
                    {
                        // 2 XY sub mH mI mW hH hI Xscore path  \0 origPath
                        var parts = record.Split(' ', 10);
                        var original = i + 1 < records.Length ? records[++i] : null;
                        files.AddRange(Classify(parts[9], original, parts[1], parts[2]));
                        break;
                    }
                case 'u':
                    {
                        // u XY sub m1 m2 m3 mW h1 h2 h3 path
                        var parts = record.Split(' ', 11);
                        files.Add(new FileChange(parts[10], null, parts[1][0], parts[1][1], FileChangeKind.Conflicted));
                        break;
                    }
                case '?':
                    {
                        files.Add(new FileChange(record[2..], null, '?', '?', FileChangeKind.Untracked));
                        break;
                    }
            }
        }

        var detached = branch == "(detached)";
        var hasCommits = head is not null && head != "(initial)";

        return new WorkingTreeStatus(
            detached ? null : branch,
            detached,
            hasCommits ? head : null,
            upstream,
            ahead,
            behind,
            hasCommits,
            files,
            lastFetchedAt,
            hasRemote);
    }

    private static void ParseHeader(string record, ref string? branch, ref string? head, ref string? upstream, ref int ahead, ref int behind)
    {
        var parts = record.Split(' ');

        if (parts.Length < 3)
        {
            return;
        }

        switch (parts[1])
        {
            case "branch.oid":
                head = parts[2];
                break;
            case "branch.head":
                branch = parts[2];
                break;
            case "branch.upstream":
                upstream = parts[2];
                break;
            case "branch.ab" when parts.Length >= 4:
                _ = int.TryParse(parts[2].TrimStart('+'), out ahead);
                _ = int.TryParse(parts[3].TrimStart('-'), out behind);
                break;
        }
    }

    /// <summary>A file can be both staged and unstaged (e.g. staged, then edited again): report both.</summary>
    private static IEnumerable<FileChange> Classify(string path, string? original, string xy, string sub)
    {
        var submodule = sub[0] == 'S';
        var x = xy[0];
        var y = xy[1];

        if (x != '.')
        {
            yield return new FileChange(path, original, x, y, FileChangeKind.Staged) { Submodule = submodule };
        }

        if (y != '.')
        {
            yield return new FileChange(path, original, x, y, FileChangeKind.Unstaged) { Submodule = submodule };
        }
    }
}
