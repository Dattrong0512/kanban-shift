namespace KanbanShift.Modules.Workflow.Contracts;

/// <summary>Why a test run or a single test failed (D34). The cause decides what happens next; it never turns a failure into a pass.</summary>
public static class TestCauses
{
    public const string CodeBug = "codeBug";
    public const string Regression = "regression";
    public const string TestOutdated = "testOutdated";
    public const string Environment = "environment";
    public const string TestProtection = "testProtection";
    public const string Flaky = "flaky";
    public const string Unknown = "unknown";
}

/// <summary>Which tests keep screenshots, videos and traces.</summary>
public static class EvidenceModes
{
    public const string All = "all";
    public const string Failures = "failures";
}

/// <summary>One evidence file. <paramref name="DeletedAt"/> is set when the user removed the file; the result stays.</summary>
public sealed record TestEvidenceDto(string Id, string? TestCaseId, string Kind, string Label, string ContentType, long SizeBytes, long? DeletedAt);

/// <summary>One test of a run. <paramref name="Status"/>: passed, failed, flaky or skipped.</summary>
public sealed record TestCaseDto(
    string Id,
    string Key,
    string Title,
    string? Suite,
    string? File,
    int? Line,
    string? Browser,
    string Status,
    bool Regression,
    long DurationMs,
    int Retries,
    string? Expected,
    string? Actual,
    string? Error,
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> CriterionIds)
{
    /// <summary>The verification command that ran this test.</summary>
    public string CommandName { get; init; } = "";

    /// <summary>One of <see cref="TestCauses"/>, or null for a test that did not fail.</summary>
    public string? Cause { get; init; }

    public string? CauseDetail { get; init; }

    /// <summary>rule, agent or user.</summary>
    public string? CauseSource { get; init; }
}

/// <summary>What one command's report said. The totals count every test, also those that were not stored.</summary>
public sealed record TestSummaryDto(int Passed, int Failed, int Flaky, int Skipped, int Stored)
{
    public IReadOnlyList<string> Browsers { get; init; } = [];

    /// <summary>What was left out or could not be read, in plain words.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    public int Total => Passed + Failed + Flaky + Skipped;
}
