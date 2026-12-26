using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.BrowserQa.Contracts;

/// <summary>
/// One application of a project (D36). <paramref name="WorkingDirectory"/> is a folder of the repository, empty for its root.
/// <paramref name="LoginPath"/> is a path of the application, such as /login.
/// </summary>
public sealed record QaApplicationDto(string Id, string Name, string WorkingDirectory, string StartCommand, string Url, string? LoginPath,
    int TimeLimitMinutes, long ApprovedAt, IReadOnlyList<QaAccountDto> Accounts, IReadOnlyList<QaParameterDto> Parameters);

/// <summary>A test account. The password itself never leaves the host.</summary>
public sealed record QaAccountDto(string Id, string Name, string Username, string Role, bool HasPassword);

/// <summary>An environment variable of the start command. <paramref name="Value"/> is null for a secret.</summary>
public sealed record QaParameterDto(string Id, string Key, string? Value, bool Secret);

/// <summary><paramref name="Approved"/> must be true for a new or changed command: the user confirmed that KanbanShift may run it.</summary>
public sealed record SaveQaApplicationRequest(string? Name, string? WorkingDirectory, string? StartCommand, string? Url, string? LoginPath,
    int? TimeLimitMinutes, bool Approved, IReadOnlyList<SaveQaAccountRequest>? Accounts, IReadOnlyList<SaveQaParameterRequest>? Parameters);

/// <summary>A null password keeps the stored one of <paramref name="Id"/>. An empty one removes it.</summary>
public sealed record SaveQaAccountRequest(string? Id, string? Name, string? Username, string? Password, string? Role);

/// <summary>A null value of a secret keeps the stored one of <paramref name="Id"/>.</summary>
public sealed record SaveQaParameterRequest(string? Id, string? Key, string? Value, bool Secret);

/// <summary>An application that the agent found in the repository. Nothing is saved or run until the user confirms it.</summary>
public sealed record QaSuggestionDto(string Name, string WorkingDirectory, string StartCommand, string Url, string? LoginPath, string? Reason);

/// <summary>Result of Test connection. <paramref name="Output"/> is the end of the application's output when it did not work.</summary>
public sealed record QaConnectionDto(bool Ok, string Message, string? Output);

/// <summary>The Browser QA settings of a project.</summary>
public sealed record QaProjectDto(BrowserQaSetupDto Setup, IReadOnlyList<QaApplicationDto> Applications);

/// <summary>
/// What the user ticked for a run, and what else the agent should check. Without <paramref name="Provider"/> the agent of the ticket's review
/// tests, then the one that writes the code.
/// </summary>
public sealed record StartBrowserQaRequest(IReadOnlyList<QaSelection>? Applications, string? Instructions, ProviderKind? Provider = null);

/// <summary><paramref name="Guest"/> also tests without signing in.</summary>
public sealed record QaSelection(string Id, IReadOnlyList<string>? AccountIds, bool Guest);

/// <summary>One application and account that a run covered. <paramref name="Account"/> is null for a guest.</summary>
public sealed record QaScopeDto(string Application, string? Account);

/// <summary>An agent and, when it cannot test now, the reason the user sees.</summary>
public sealed record BrowserQaProviderDto(ProviderKind Kind, string Name, bool Available, string? Reason);

/// <summary>
/// What is on this computer. <paramref name="Browser"/> is null when the first run has to download one. A development build
/// has no CLI: KanbanShift installs <paramref name="CliPackage"/> itself, which needs Node.js (<paramref name="NodeFound"/>).
/// </summary>
public sealed record BrowserQaSetupDto(bool CliFound, string? CliVersion, string CliPackage, bool NodeFound, string? Browser,
    IReadOnlyList<BrowserQaProviderDto> Providers);

/// <summary>Result: passed, failed or notTested.</summary>
public sealed record BrowserQaCriterionDto(string Key, string Text, string Result, string? Note);

/// <summary>Kind: screenshot or log. <paramref name="Deleted"/> means the user deleted the file; the row stays.</summary>
public sealed record BrowserQaFileDto(string Id, string Kind, string Name, string Label, long SizeBytes, bool Deleted);

/// <summary>Severity: critical, high, medium or low. <paramref name="Place"/> names the application and account that showed it.</summary>
public sealed record BrowserQaBugDto(string Id, int Number, string Title, string Severity, string? Criterion, IReadOnlyList<string> Steps,
    string Expected, string Actual, string? ScreenshotId, string? Place);

/// <summary>
/// Status: running, completed, failed, cancelled or interrupted. Phase while running: installing, startingApp, openingBrowser, testing or finishing.
/// Only a completed run says anything about the app: bugs of a run that stopped early are real, a missing bug is not.
/// </summary>
public sealed record BrowserQaRunDto(string Id, int Number, string Status, string Phase, string? Code, string? Detail, string? Summary,
    IReadOnlyList<BrowserQaCriterionDto> Criteria, IReadOnlyList<BrowserQaBugDto> Bugs, IReadOnlyList<BrowserQaFileDto> Files, int Actions,
    bool WorkspaceChanged, int Revision, long StartedAt, long? EndedAt, IReadOnlyList<QaScopeDto> Scope,
    string? Instructions, ProviderKind Provider, string? SessionId);

/// <summary>Browser QA of one ticket: the setup, what can be tested and its latest run.</summary>
public sealed record BrowserQaDto(BrowserQaSetupDto Setup, IReadOnlyList<QaApplicationDto> Applications, BrowserQaRunDto? Run);

public static class BrowserQaEvents
{
    /// <summary>A run started, moved on, found a bug or ended (project + ticket groups): {runId, status, phase}.</summary>
    public const string Changed = "BrowserQaChanged";
}

public sealed class BrowserQaException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
