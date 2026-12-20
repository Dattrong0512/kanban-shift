using System.Text;
using System.Text.Json;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Sessions.Contracts;

/// <summary>Token usage snapshot extracted from a CLI session JSONL log.</summary>
public sealed record SessionLogTokenUsage(
    long InputTokens,
    long CacheCreationInputTokens,
    long CacheReadInputTokens,
    long OutputTokens,
    long TotalTokens,
    long? ContextWindow,
    decimal? ReportedCostUsd);

/// <summary>Single turn or API call usage entry from a CLI session JSONL log (reused by Phase 4 Usage aggregation).</summary>
public sealed record SessionLogTurnUsage(
    string? TurnId,
    long TimestampMs,
    string? Model,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheCreationTokens,
    decimal? CostUsd)
{
    public long TotalTokens => InputTokens + OutputTokens;
}

/// <summary>Aggregated usage entries read from one CLI session JSONL file.</summary>
public sealed record SessionLogUsageReport(
    ProviderKind Provider,
    string? CliSessionId,
    string? WorkspacePath,
    string? Model,
    IReadOnlyList<SessionLogTurnUsage> Turns,
    decimal? ReportedTotalCostUsd,
    string FilePath,
    long LastTimestampMs);

/// <summary>Latest card-level status derived incrementally from a terminal CLI session JSONL file.</summary>
public sealed record SessionLogSnapshot(
    ProviderKind Provider,
    string? CliSessionId,
    string? Model,
    string? Effort,
    string? LastLine,
    int? ContextPercent,
    bool NeedsUser,
    string? NeedsUserReason,
    bool TurnCompleted,
    bool HasError,
    long UpdatedAt,
    SessionLogTokenUsage? LatestUsage);

/// <summary>Incremental byte-offset tailer for a single CLI session JSONL file (never locks the file).</summary>
public interface ISessionLogTailer
{
    string FilePath { get; }

    long ByteOffset { get; }

    /// <summary>Reads any newly appended complete lines since the previous call and returns the latest snapshot when state changed.</summary>
    Task<SessionLogSnapshot?> PollAsync(CancellationToken ct = default);
}

/// <summary>One parsed conversation turn extracted from a CLI session JSONL log (never raw PTY screen bytes or raw tool stdout).</summary>
public sealed record SessionLogConversationTurn(
    string Role,
    long TimestampMs,
    string Text);

/// <summary>Incremental batch of conversation turns read from a CLI session JSONL file starting at a byte offset.</summary>
public sealed record SessionLogConversationBatch(
    ProviderKind Provider,
    string? CliSessionId,
    string? WorkspacePath,
    IReadOnlyList<SessionLogConversationTurn> Turns,
    long NewByteOffset,
    bool FileMissing,
    bool WasReset,
    long LastTimestampMs);

/// <summary>Reusable discovery and parsing facade for Claude Code and Codex session JSONL logs.</summary>
public interface ISessionLogReader
{
    /// <summary>Creates an incremental tailer for a CLI session JSONL file.</summary>
    ISessionLogTailer CreateTailer(ProviderKind provider, string filePath, string? permissionMode = null, string? defaultModel = null);

    /// <summary>Reads all deduplicated token/cost usage entries from a CLI session JSONL file.</summary>
    Task<SessionLogUsageReport?> ReadUsageAsync(ProviderKind provider, string filePath, CancellationToken ct = default);

    /// <summary>Incrementally reads user, assistant, and concise tool-call turns from a CLI session JSONL file starting at <paramref name="byteOffset"/>.</summary>
    Task<SessionLogConversationBatch> ReadConversationTurnsAsync(
        ProviderKind provider,
        string filePath,
        long byteOffset,
        CancellationToken ct = default) =>
        Task.FromResult(new SessionLogConversationBatch(provider, null, null, [], byteOffset, FileMissing: true, WasReset: false, LastTimestampMs: 0));
}

/// <summary>
/// Deterministic session-log file discovery for Claude Code and Codex (D5: ONLY touches session <c>.jsonl</c> logs,
/// never reads or probes any credential, auth, or settings files).
/// </summary>
public static class SessionLogLocator
{
    private const long CodexDiscoverySkewMs = 10_000;

    /// <summary>
    /// Computes Claude Code's deterministic project folder slug for a Windows workspace path.
    /// Every non-ASCII-alphanumeric character (including drive colon, backslashes, dots, spaces, and underscores) becomes <c>-</c>.
    /// </summary>
    public static string ClaudeWorkspaceSlug(string workspacePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspacePath);
        var normalized = NormalizeWorkspacePath(workspacePath);
        var sb = new StringBuilder(normalized.Length);
        foreach (var ch in normalized)
        {
            var isAlnum = ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9');
            sb.Append(isAlnum ? ch : '-');
        }

        return sb.ToString();
    }

    /// <summary>Returns <c>%USERPROFILE%\.claude\projects</c>.</summary>
    public static string DefaultClaudeProjectsRoot()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".claude", "projects");
    }

    /// <summary>
    /// Locates a Claude Code session JSONL file (<c>&lt;projectsRoot&gt;\&lt;workspace-slug&gt;\&lt;sessionId&gt;.jsonl</c>).
    /// Falls back to scanning immediate project subdirectories for <c>&lt;sessionId&gt;.jsonl</c> if casing or junctions differ.
    /// </summary>
    public static string? FindClaudeSessionLog(string? workspacePath, string? cliSessionId, string? claudeProjectsRoot = null)
    {
        if (!IsSafeSessionId(cliSessionId))
        {
            return null;
        }

        var root = string.IsNullOrWhiteSpace(claudeProjectsRoot) ? DefaultClaudeProjectsRoot() : claudeProjectsRoot;
        if (!Directory.Exists(root))
        {
            return null;
        }

        var fileName = cliSessionId + ".jsonl";
        if (!string.IsNullOrWhiteSpace(workspacePath))
        {
            try
            {
                var slug = ClaudeWorkspaceSlug(workspacePath);
                var direct = Path.Combine(root, slug, fileName);
                if (File.Exists(direct))
                {
                    return direct;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Invalid workspace path; continue to safe directory scan by session id.
            }
        }

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var candidate = Path.Combine(dir, fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return null;
    }

    /// <summary>
    /// Locates a Codex rollout JSONL file under <c>&lt;codexHomePath&gt;\sessions\...\rollout-*.jsonl</c>.
    /// When <paramref name="cliSessionId"/> is provided, matches ONLY that exact session ID (by filename or
    /// <c>session_meta.id</c>) and returns <c>null</c> when missing — never guessing an unrelated recent file.
    /// Never accesses any file outside the <c>sessions</c> directory.
    /// </summary>
    public static string? FindCodexRolloutLog(
        string? codexHomePath,
        string? cliSessionId = null,
        string? workspacePath = null,
        long? startedAfterMs = null,
        IReadOnlySet<string>? excludeSessionIds = null)
    {
        if (string.IsNullOrWhiteSpace(codexHomePath))
        {
            return null;
        }

        return FindCodexRolloutLogInDirectory(
            Path.Combine(codexHomePath, "sessions"), cliSessionId, workspacePath, startedAfterMs, excludeSessionIds);
    }

    internal static string? FindCodexRolloutLogInDirectory(
        string sessionsRoot,
        string? cliSessionId,
        string? workspacePath = null,
        long? startedAfterMs = null,
        IReadOnlySet<string>? excludeSessionIds = null)
    {
        var hasExplicitId = !string.IsNullOrWhiteSpace(cliSessionId);
        if (hasExplicitId && !IsSafeSessionId(cliSessionId))
        {
            return null;
        }

        if (!Directory.Exists(sessionsRoot))
        {
            return null;
        }

        List<FileInfo> files;
        try
        {
            files = Directory.EnumerateFiles(sessionsRoot, "rollout-*.jsonl", SearchOption.AllDirectories)
                .Select(p => new FileInfo(p))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (files.Count == 0)
        {
            return null;
        }

        if (hasExplicitId)
        {
            var exactSuffix = "-" + cliSessionId + ".jsonl";
            var exactName = cliSessionId + ".jsonl";
            var matched = files
                .Where(f => f.Name.EndsWith(exactSuffix, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(f.Name, exactName, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault();
            if (matched is not null)
            {
                return matched.FullName;
            }

            foreach (var file in files.OrderByDescending(f => f.LastWriteTimeUtc))
            {
                var meta = ReadCodexSessionMeta(file.FullName);
                if (string.Equals(meta.SessionId, cliSessionId, StringComparison.OrdinalIgnoreCase))
                {
                    return file.FullName;
                }
            }

            return null;
        }

        var cutoffUtc = startedAfterMs is { } ms
            ? DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(0, ms - CodexDiscoverySkewMs)).UtcDateTime
            : DateTime.MinValue;
        var normalizedWorkspace = string.IsNullOrWhiteSpace(workspacePath) ? null : NormalizeWorkspacePath(workspacePath);

        FileInfo? fallback = null;
        foreach (var file in files.OrderByDescending(f => f.LastWriteTimeUtc))
        {
            if (file.LastWriteTimeUtc < cutoffUtc && file.CreationTimeUtc < cutoffUtc)
            {
                continue;
            }

            var meta = ReadCodexSessionMeta(file.FullName);
            var candidateId = meta.SessionId ?? ExtractCodexSessionIdFromFileName(file.Name);
            if (excludeSessionIds is not null
                && !string.IsNullOrWhiteSpace(candidateId)
                && excludeSessionIds.Contains(candidateId))
            {
                continue;
            }

            if (normalizedWorkspace is null)
            {
                return file.FullName;
            }

            if (meta.Cwd is not null && string.Equals(NormalizeWorkspacePath(meta.Cwd), normalizedWorkspace, StringComparison.OrdinalIgnoreCase))
            {
                return file.FullName;
            }

            if (excludeSessionIds is null)
            {
                fallback ??= meta.Cwd is null ? file : null;
            }
        }

        return fallback?.FullName;
    }

    /// <summary>
    /// Discovers a newly created Codex rollout file and session ID matching <paramref name="workspacePath"/> and
    /// <paramref name="startedAfterMs"/> while excluding any session IDs already owned by other terminals.
    /// Returns <c>null</c> when zero or multiple ambiguous unowned candidates match.
    /// </summary>
    public static (string FilePath, string SessionId)? DiscoverCodexRolloutSession(
        string? codexHomePath,
        string workspacePath,
        long startedAfterMs,
        IReadOnlySet<string> excludeSessionIds)
    {
        if (string.IsNullOrWhiteSpace(codexHomePath) || string.IsNullOrWhiteSpace(workspacePath))
        {
            return null;
        }

        var sessionsRoot = Path.Combine(codexHomePath, "sessions");
        if (!Directory.Exists(sessionsRoot))
        {
            return null;
        }

        List<FileInfo> files;
        try
        {
            files = Directory.EnumerateFiles(sessionsRoot, "rollout-*.jsonl", SearchOption.AllDirectories)
                .Select(p => new FileInfo(p))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (files.Count == 0)
        {
            return null;
        }

        var cutoffUtc = DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(0, startedAfterMs - CodexDiscoverySkewMs)).UtcDateTime;
        var normalizedWorkspace = NormalizeWorkspacePath(workspacePath);
        var matches = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in files.OrderByDescending(f => f.LastWriteTimeUtc))
        {
            if (file.LastWriteTimeUtc < cutoffUtc && file.CreationTimeUtc < cutoffUtc)
            {
                continue;
            }

            var meta = ReadCodexSessionMeta(file.FullName);
            if (meta.Cwd is null || !string.Equals(NormalizeWorkspacePath(meta.Cwd), normalizedWorkspace, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var sessionId = meta.SessionId ?? ExtractCodexSessionIdFromFileName(file.Name);
            if (!IsSafeSessionId(sessionId) || excludeSessionIds.Contains(sessionId!))
            {
                continue;
            }

            matches.TryAdd(sessionId!, file.FullName);
            if (matches.Count > 1)
            {
                // Ambiguous concurrent Codex sessions in the same workspace: leave empty instead of guessing.
                return null;
            }
        }

        if (matches.Count != 1)
        {
            return null;
        }

        var match = matches.First();
        return (match.Value, match.Key);
    }

    internal static string? ExtractCodexSessionIdFromFileName(string fileName)
    {
        if (!fileName.StartsWith("rollout-", StringComparison.OrdinalIgnoreCase)
            || !fileName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var stem = fileName["rollout-".Length..^".jsonl".Length];

        // Typical Codex rollout stem: YYYY-MM-DDTHH-mm-ss-<sessionId> (19 chars for timestamp + '-').
        if (stem.Length > 20 && stem[4] == '-' && stem[7] == '-' && (stem[10] is 'T' or 't') && stem[13] == '-' && stem[16] == '-' && stem[19] == '-')
        {
            var candidate = stem[20..];
            return IsSafeSessionId(candidate) ? candidate : null;
        }

        return null;
    }

    /// <summary>Enumerates all Codex rollout JSONL files under <c>&lt;codexHomePath&gt;\sessions</c>.</summary>
    public static IReadOnlyList<string> EnumerateCodexRolloutLogs(string? codexHomePath)
    {
        if (string.IsNullOrWhiteSpace(codexHomePath))
        {
            return [];
        }

        var sessionsRoot = Path.Combine(codexHomePath, "sessions");
        if (!Directory.Exists(sessionsRoot))
        {
            return [];
        }

        try
        {
            return [.. Directory.EnumerateFiles(sessionsRoot, "rollout-*.jsonl", SearchOption.AllDirectories)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    internal static bool IsSafeSessionId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128)
        {
            return false;
        }

        if (id.Contains("..", StringComparison.Ordinal) || id.Contains('/', StringComparison.Ordinal) || id.Contains('\\', StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var ch in id)
        {
            var valid = ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_';
            if (!valid)
            {
                return false;
            }
        }

        return true;
    }

    private static string NormalizeWorkspacePath(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            if (full.Length > 3)
            {
                full = Path.TrimEndingDirectorySeparator(full);
            }

            return full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.TrimEnd('\\', '/');
        }
    }

    private static (string? SessionId, string? Cwd) ReadCodexSessionMeta(string filePath)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096);
            for (var i = 0; i < 6; i++)
            {
                var line = reader.ReadLine();
                if (line is null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (root.TryGetProperty("type", out var typeProp) && typeProp.GetString() == "session_meta"
                    && root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object)
                {
                    string? sessionId = null;
                    if (payload.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                    {
                        sessionId = idProp.GetString();
                    }
                    else if (payload.TryGetProperty("session_id", out var sidProp) && sidProp.ValueKind == JsonValueKind.String)
                    {
                        sessionId = sidProp.GetString();
                    }

                    string? cwd = null;
                    if (payload.TryGetProperty("cwd", out var cwdProp) && cwdProp.ValueKind == JsonValueKind.String)
                    {
                        cwd = cwdProp.GetString();
                    }

                    return (sessionId, cwd);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return (null, null);
        }

        return (null, null);
    }
}
