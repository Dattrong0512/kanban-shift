namespace KanbanShift.Modules.BrowserQa.Contracts;

/// <summary>How Browser QA starts one project's app. Saving it is the user's approval of the command.</summary>
public sealed record BrowserQaSettingsDto(string StartCommand, string Url, int TimeLimitMinutes, long ApprovedAt);

/// <summary><paramref name="Approved"/> must be true: the user confirmed that KanbanShift may run this command.</summary>
public sealed record SaveBrowserQaSettingsRequest(string? StartCommand, string? Url, int? TimeLimitMinutes, bool Approved);

/// <summary>A provider and, when it cannot run Browser QA, the reason the user sees.</summary>
public sealed record BrowserQaProviderDto(string Name, bool Available, string? Reason);

/// <summary>What is on this computer. <paramref name="Browser"/> is null when neither Edge nor Chrome is installed.</summary>
public sealed record BrowserQaSetupDto(bool CliFound, string? CliVersion, string InstallCommand, string? Browser,
    IReadOnlyList<BrowserQaProviderDto> Providers);

/// <summary>Result: passed, failed or notTested.</summary>
public sealed record BrowserQaCriterionDto(string Key, string Text, string Result, string? Note);

/// <summary>Kind: screenshot or log. <paramref name="Deleted"/> means the user deleted the file; the row stays.</summary>
public sealed record BrowserQaFileDto(string Id, string Kind, string Name, string Label, long SizeBytes, bool Deleted);

/// <summary>Severity: critical, high, medium or low.</summary>
public sealed record BrowserQaBugDto(string Id, int Number, string Title, string Severity, string? Criterion, IReadOnlyList<string> Steps,
    string Expected, string Actual, string? ScreenshotId);

/// <summary>
/// Status: running, completed, failed, cancelled or interrupted. Phase while running: startingApp, openingBrowser, testing or finishing.
/// Only a completed run says anything about the app: bugs of a run that stopped early are real, a missing bug is not.
/// </summary>
public sealed record BrowserQaRunDto(string Id, int Number, string Status, string Phase, string? Code, string? Detail, string? Summary,
    IReadOnlyList<BrowserQaCriterionDto> Criteria, IReadOnlyList<BrowserQaBugDto> Bugs, IReadOnlyList<BrowserQaFileDto> Files, int Actions,
    bool WorkspaceChanged, int Revision, long StartedAt, long? EndedAt);

/// <summary>Browser QA of one ticket: the setup and its latest run.</summary>
public sealed record BrowserQaDto(BrowserQaSetupDto Setup, BrowserQaSettingsDto? Settings, BrowserQaRunDto? Run);

public static class BrowserQaEvents
{
    /// <summary>A run started, moved on, found a bug or ended (project + ticket groups): {runId, status, phase}.</summary>
    public const string Changed = "BrowserQaChanged";
}

public sealed class BrowserQaException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
