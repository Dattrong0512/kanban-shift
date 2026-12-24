using System.Text.RegularExpressions;

namespace KanbanShift.Modules.Workflow.TestRuns;

/// <summary>A report that cannot be read. The message is shown to the user.</summary>
internal sealed class TestReportException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A file or inline content that a test attached.</summary>
internal sealed record ParsedAttachment(string Name, string? Path, byte[]? Body, int Attempt);

/// <summary>One test as its report describes it: not redacted, not limited, paths as written.</summary>
internal sealed record ParsedTest(string Title, string Status)
{
    public const string Passed = "passed";
    public const string Failed = "failed";
    public const string Flaky = "flaky";
    public const string Skipped = "skipped";

    public string? Suite { get; init; }

    public string? File { get; init; }

    public int? Line { get; init; }

    /// <summary>The file belongs to the test's identity. False when it only comes from a stack trace, which a passed test does not have.</summary>
    public bool IsFileKnown { get; init; }

    /// <summary>Playwright project name.</summary>
    public string? Project { get; init; }

    public double DurationMs { get; init; }

    public int Retries { get; init; }

    public string? Expected { get; init; }

    public string? Actual { get; init; }

    public string? Error { get; init; }

    public string? Log { get; init; }

    public IReadOnlyList<string> Steps { get; init; } = [];

    public IReadOnlyList<string> Tags { get; init; } = [];

    public IReadOnlyList<ParsedAttachment> Attachments { get; init; } = [];
}

/// <summary>Reads expected and actual values out of assertion messages.</summary>
internal static partial class AssertionText
{
    /// <summary>Longer messages are cut before the patterns run.</summary>
    private const int MaxLength = 64_000;

    public static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        var value = text.Length > MaxLength ? text[..MaxLength] : text;
        return Ansi().Replace(value, "").Replace("\r\n", "\n", StringComparison.Ordinal).Trim('\n');
    }

    /// <summary>Null for both when the message has no such pair: nothing is guessed.</summary>
    public static (string? Expected, string? Actual) Read(string message)
    {
        if (ButWas().Match(message) is { Success: true } java)
        {
            return (java.Groups[1].Value, java.Groups[2].Value);
        }

        var lines = message.Split('\n');
        var (expected, actual) = (Labelled(lines, ExpectedLine()), Labelled(lines, ActualLine()));
        if (expected is not null && actual is not null)
        {
            return (expected, actual);
        }

        // Jest and Playwright print objects as one block: "-" lines are expected only, "+" lines are received only.
        var start = Array.FindIndex(lines, l => ExpectedLegend().IsMatch(l));
        if (start < 0 || start + 1 >= lines.Length || !ReceivedLegend().IsMatch(lines[start + 1]))
        {
            return (expected, actual);
        }

        var block = lines.Skip(start + 2).SkipWhile(string.IsNullOrWhiteSpace).TakeWhile(l => l.Length > 0 && l[0] is ' ' or '-' or '+' or '@').ToList();
        return block.Count == 0
            ? (expected, actual)
            : (Side(block, '+'), Side(block, '-'));
    }

    private static string? Labelled(string[] lines, Regex pattern) =>
        lines.Select(l => pattern.Match(l)).FirstOrDefault(m => m.Success)?.Groups[1].Value.TrimEnd();

    private static string Side(List<string> block, char other)
    {
        // The marker is followed by one space.
        var marker = block.All(l => l.Length < 2 || l[1] == ' ') ? 2 : 1;
        return string.Join('\n', block.Where(l => l[0] != other && l[0] != '@').Select(l => l.Length <= marker ? "" : l[marker..])).TrimEnd();
    }

    [GeneratedRegex(@"\x1B\[[0-9;?]*[A-Za-z]")]
    private static partial Regex Ansi();

    [GeneratedRegex(@"^\s*Expected(?: (?:string|substring|pattern|value|path|length))?: +(.+)$")]
    private static partial Regex ExpectedLine();

    [GeneratedRegex(@"^\s*(?:Received|Actual|But was)(?: (?:string|value|path|length))?: +(.+)$")]
    private static partial Regex ActualLine();

    [GeneratedRegex(@"^\s*- Expected\b")]
    private static partial Regex ExpectedLegend();

    [GeneratedRegex(@"^\s*\+ Received\b")]
    private static partial Regex ReceivedLegend();

    [GeneratedRegex(@"[Ee]xpected: ?<([^\n]{0,2000}?)> but was: ?<([^\n]{0,2000}?)>")]
    private static partial Regex ButWas();
}
