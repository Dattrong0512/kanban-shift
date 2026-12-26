namespace KanbanShift.Modules.Git;

internal readonly record struct AnchorResult(int? Line, bool Outdated);

internal sealed record CommentAnchorData(string Snippet, string Before, string After);

internal static class CommentAnchor
{
    private const int MaxSnippetLines = 40;
    private const int ContextLines = 3;

    internal static AnchorResult Find(
        string snippet,
        int line,
        string? before,
        string? after,
        string currentText)
    {
        var pattern = NormalizeLines(snippet);
        var lines = NormalizeLines(currentText);
        var beforeLines = string.IsNullOrEmpty(before) ? [] : NormalizeLines(before);
        var afterLines = string.IsNullOrEmpty(after) ? [] : NormalizeLines(after);
        var needsContext = snippet.Count(static character => !char.IsWhiteSpace(character)) < 3;

        var prefixLengths = BuildPrefixLengths(pattern);
        var matched = 0;
        int? bestLine = null;
        var bestDistance = long.MaxValue;
        var bestContextScore = -1;

        for (var index = 0; index < lines.Length; index++)
        {
            while (matched > 0 && lines[index] != pattern[matched])
            {
                matched = prefixLengths[matched - 1];
            }

            if (lines[index] != pattern[matched])
            {
                continue;
            }

            matched++;

            if (matched != pattern.Length)
            {
                continue;
            }

            var start = index + 1 - pattern.Length;
            var candidateLine = start + 1;
            matched = prefixLengths[matched - 1];

            var distance = Math.Abs((long)candidateLine - line);

            if (distance > bestDistance)
            {
                continue;
            }

            var contextScore = ScoreContext(lines, start, index + 1, beforeLines, afterLines);

            if (needsContext && contextScore == 0)
            {
                continue;
            }

            if (distance == 0)
            {
                return new AnchorResult(line, false);
            }

            if (distance < bestDistance || contextScore > bestContextScore)
            {
                bestLine = candidateLine;
                bestDistance = distance;
                bestContextScore = contextScore;
            }
        }

        return new AnchorResult(bestLine, bestLine is null);
    }

    internal static CommentAnchorData Take(string text, int line, int endLine)
    {
        var lines = SplitLines(text);
        ArgumentOutOfRangeException.ThrowIfLessThan(line, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(line, lines.Length);
        ArgumentOutOfRangeException.ThrowIfLessThan(endLine, line);

        var start = line - 1;
        var count = Math.Min(MaxSnippetLines, Math.Min(endLine, lines.Length) - start);
        var end = start + count;
        var beforeStart = Math.Max(0, start - ContextLines);
        var afterCount = Math.Min(ContextLines, lines.Length - end);

        return new CommentAnchorData(
            string.Join("\n", lines, start, count),
            string.Join("\n", lines, beforeStart, start - beforeStart),
            string.Join("\n", lines, end, afterCount));
    }

    private static string[] SplitLines(string text) =>
        text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    private static string[] NormalizeLines(string text) =>
        Array.ConvertAll(SplitLines(text), static line => line.TrimEnd());

    private static int[] BuildPrefixLengths(string[] pattern)
    {
        // Reuse matching prefixes when repeated lines overlap.
        var prefixLengths = new int[pattern.Length];
        var matched = 0;

        for (var index = 1; index < pattern.Length; index++)
        {
            while (matched > 0 && pattern[index] != pattern[matched])
            {
                matched = prefixLengths[matched - 1];
            }

            if (pattern[index] == pattern[matched])
            {
                matched++;
            }

            prefixLengths[index] = matched;
        }

        return prefixLengths;
    }

    private static int ScoreContext(string[] lines, int start, int end, string[] before, string[] after)
    {
        var score = 0;
        var beforeCount = Math.Min(ContextLines, Math.Min(start, before.Length));
        var afterCount = Math.Min(ContextLines, Math.Min(lines.Length - end, after.Length));

        for (var offset = 1; offset <= beforeCount; offset++)
        {
            if (lines[start - offset] == before[before.Length - offset])
            {
                score++;
            }
        }

        for (var offset = 0; offset < afterCount; offset++)
        {
            if (lines[end + offset] == after[offset])
            {
                score++;
            }
        }

        return score;
    }
}
