namespace KanbanShift.Modules.BrowserQa;

/// <summary>Limits of Browser QA. Tests replace the CLI, the browser and the waits.</summary>
public sealed class BrowserQaOptions
{
    public const int DefaultTimeLimitMinutes = 20;
    public const int MinTimeLimitMinutes = 2;
    public const int MaxTimeLimitMinutes = 60;

    /// <summary>A playwright-cli.exe or playwright-cli.js to use instead of the one on PATH.</summary>
    public string? CliPath { get; init; }

    /// <summary>msedge, chrome or the downloaded chromium instead of the installed one.</summary>
    public string? BrowserChannel { get; init; }

    public string? PathVariableOverride { get; init; }

    /// <summary>Overrides the limits of the applications.</summary>
    public TimeSpan? TimeLimit { get; init; }

    public TimeSpan AppStartTimeout { get; init; } = TimeSpan.FromMinutes(3);

    public TimeSpan InstallTimeout { get; init; } = TimeSpan.FromMinutes(5);

    public TimeSpan DetectTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Applications times accounts of one run. Each one is a browser.</summary>
    public int MaxWindows { get; init; } = 12;

    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public int MaxActions { get; init; } = 400;

    public int MaxScreenshots { get; init; } = 60;

    public int MaxBugs { get; init; } = 50;
}
