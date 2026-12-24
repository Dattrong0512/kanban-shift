namespace KanbanShift.Modules.Workflow.Contracts;

/// <summary>
/// A run that may own evidence files (D34). <paramref name="Number"/> is 1 for the ticket's first run of its source.
/// While <paramref name="Running"/> is true its files are still being written and cannot be deleted.
/// </summary>
public sealed record EvidenceRun(string RunId, string TicketId, string ProjectId, int Number, string Result, long StartedAt, bool Running);

/// <summary>A file a run recorded and has not marked as deleted. The path is relative to <see cref="IEvidenceStore.Root"/>.</summary>
public sealed record EvidenceFileRecord(string Id, string RelativePath);

/// <summary>
/// Implemented by each module that keeps runs with evidence files, so one page can count and delete all of them.
/// The module owns its tables; the evidence manager owns the files.
/// </summary>
public interface IEvidenceSource
{
    /// <summary>test or qa.</summary>
    string Kind { get; }

    Task<IReadOnlyList<EvidenceRun>> ListRunsAsync(CancellationToken ct = default);

    Task<IReadOnlyList<EvidenceFileRecord>> ListFilesAsync(string runId, CancellationToken ct = default);

    /// <summary>Sets <c>deleted_at</c>. It never changes a result.</summary>
    Task MarkDeletedAsync(IReadOnlyList<string> fileIds, CancellationToken ct = default);
}

public static class EvidenceEvents
{
    /// <summary>A run of another module ended (ticket group): {kind, runId}. The "keep the latest runs" rule is applied then.</summary>
    public const string RunFinished = "EvidenceRunFinished";
}

/// <summary>Where evidence files live: one folder per run, outside every workspace.</summary>
public interface IEvidenceStore
{
    string Root { get; }

    string DirectoryOf(string ticketId, string runId);
}

/// <summary>One folder (or stray file) below the evidence root. Without a matching run, every run field is null.</summary>
public sealed record EvidenceEntryDto(string Key, int Files, long SizeBytes)
{
    /// <summary>test or qa; null for files that belong to no known run.</summary>
    public string? Kind { get; init; }

    public string? TicketId { get; init; }

    public string? IssueKey { get; init; }

    public string? Title { get; init; }

    public string? ProjectId { get; init; }

    public string? ProjectName { get; init; }

    public int? RunNumber { get; init; }

    public string? Result { get; init; }

    public long? StartedAt { get; init; }

    public bool Running { get; init; }

    /// <summary>Links inside the folder. They are never followed, counted or deleted.</summary>
    public int Links { get; init; }
}

public sealed record EvidenceSettingsDto(long WarnBytes, int? KeepRuns);

public sealed record EvidenceOverviewDto(long TotalBytes, int TotalFiles, IReadOnlyList<EvidenceEntryDto> Entries, EvidenceSettingsDto Settings)
{
    /// <summary>Why the evidence folder cannot be read, or null.</summary>
    public string? Problem { get; init; }
}

/// <summary>
/// Deletes evidence for good. <paramref name="Files"/> and <paramref name="SizeBytes"/> are what the user confirmed; when the folders no
/// longer match, nothing is deleted.
/// </summary>
public sealed record DeleteEvidenceRequest(IReadOnlyList<string>? Keys, int Files, long SizeBytes);

public sealed record EvidenceFailureDto(string Key, int Files, string Reason);

public sealed record DeleteEvidenceResult(int DeletedFiles, long DeletedBytes, IReadOnlyList<EvidenceFailureDto> Failures);

/// <summary>What a "keep the latest N runs" rule would delete now.</summary>
public sealed record EvidenceRetentionPreviewDto(int Runs, int Files, long SizeBytes);

/// <summary><paramref name="Files"/> and <paramref name="SizeBytes"/> repeat the confirmed preview when <paramref name="KeepRuns"/> is set.</summary>
public sealed record UpdateEvidenceSettingsRequest(long WarnBytes, int? KeepRuns, int Files = 0, long SizeBytes = 0);
