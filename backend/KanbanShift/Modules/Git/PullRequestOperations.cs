using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KanbanShift.Infrastructure.Redaction;

namespace KanbanShift.Modules.Git;

internal sealed record PullRequestEdit(
    string? Title = null,
    string? Body = null,
    string[]? Reviewers = null,
    bool? Draft = null,
    string? State = null);

internal sealed record PullRequestComment(string Id, string Author, string Body, string? CreatedAt);

internal sealed record PullRequestThread(
    string Id,
    string? Path,
    int? Line,
    string Side,
    bool Resolved,
    bool Outdated,
    string? Url,
    IReadOnlyList<PullRequestComment> Comments);

internal sealed record PullRequestCheckLog(string Name, string Text, bool Truncated);

internal sealed record MergeRequirement(string Key, string State, string Text);

internal sealed record PullRequestMergeState(
    string? Head,
    IReadOnlyList<string> Methods,
    IReadOnlyList<MergeRequirement> Requirements,
    bool CanMerge,
    string? Url);

internal interface IPullRequestOperations
{
    string Kind { get; }

    Task EditAsync(RemoteTarget remote, int number, PullRequestEdit edit, CancellationToken ct);

    Task<IReadOnlyList<PullRequestThread>> ThreadsAsync(RemoteTarget remote, int number, CancellationToken ct);

    Task ReplyAsync(RemoteTarget remote, int number, string threadId, string body, CancellationToken ct);

    Task ResolveAsync(RemoteTarget remote, int number, string threadId, bool resolved, CancellationToken ct);

    Task<PullRequestCheckLog> CheckLogAsync(RemoteTarget remote, int number, string checkId, CancellationToken ct);

    Task RerunFailedAsync(RemoteTarget remote, int number, CancellationToken ct);

    Task<PullRequestMergeState> MergeStateAsync(RemoteTarget remote, int number, CancellationToken ct);

    Task<PullRequestMergeState> MergeStateAsync(RemoteTarget remote, int number, int unpushedCommits, CancellationToken ct);

    Task MergeAsync(RemoteTarget remote, int number, string method, string expectedHead, CancellationToken ct);
}

internal static partial class PullRequestOperationData
{
    private const int LogLimit = 200 * 1024;

    [GeneratedRegex(@"\A[A-Za-z0-9_+/=-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex NodeIdPattern();

    [GeneratedRegex(@"\A(?:[a-fA-F0-9]{40}|[a-fA-F0-9]{64})\z", RegexOptions.CultureInvariant)]
    private static partial Regex CommitPattern();

    [GeneratedRegex(@"(?:^|\s|\()(?:(?:HTTP(?:/\d+(?:\.\d+)?)?|status(?: code)?)[ :]+)?(?<status>[45]\d\d)(?=$|[\s):])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HttpStatusPattern();

    [GeneratedRegex(@"(?:\x1B\]|\u009D)[^\x07\x1B\u009C]*(?:\x07|\x1B\\|\u009C)|(?:\x1B\[|\u009B)[0-?]*[ -/]*[@-~]|\x1B[ -/]*[@-Z\\-_]", RegexOptions.CultureInvariant)]
    private static partial Regex AnsiPattern();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(?:[.,]\d+)?(?:Z|[+-]\d{2}:?\d{2})?[ \t]+", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex TimestampPattern();

    internal static string Repository(RemoteTarget remote)
    {
        var (host, repository) = PullRequestRemote.ParseUrl($"https://{remote.Host}/{remote.Repository}");
        if (!host.Equals(remote.Host, StringComparison.OrdinalIgnoreCase) || repository != remote.Repository)
        {
            throw new GitOperationException("unsupported_remote", "The remote repository is invalid.");
        }

        return repository;
    }

    internal static string Number(int number)
    {
        if (number <= 0)
        {
            throw new GitOperationException("invalid_id", "The pull request number is invalid.");
        }

        return number.ToString(CultureInfo.InvariantCulture);
    }

    internal static bool IsNumericId(string? value) =>
        value is { Length: > 0 }
        && value.All(char.IsAsciiDigit)
        && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
        && id > 0;

    internal static string NodeId(string value)
    {
        if (!NodeIdPattern().IsMatch(value))
        {
            throw new GitOperationException("invalid_id", "The review thread identifier is invalid.");
        }

        return value;
    }

    internal static bool IsCommit(string? value) => value is not null && CommitPattern().IsMatch(value);

    internal static bool SameHead(string? left, string? right) =>
        left is not null && right is not null && left.Equals(right, StringComparison.OrdinalIgnoreCase);

    internal static bool HasStatus(RemoteCliResult result, int status)
    {
        var expected = status.ToString(CultureInfo.InvariantCulture);
        return HttpStatusPattern().Matches(result.Stderr + "\n" + result.Stdout)
            .Any(match => match.Groups["status"].Value == expected);
    }

    internal static bool HeadMoved(RemoteCliResult result) =>
        HasStatus(result, 409)
        || result.Stderr.Contains("Head branch was modified", StringComparison.OrdinalIgnoreCase)
        || result.Stdout.Contains("Head branch was modified", StringComparison.OrdinalIgnoreCase);

    internal static void ValidateEdit(PullRequestEdit edit)
    {
        if (edit.State is not (null or "open" or "closed"))
        {
            throw new GitOperationException("invalid_state", "Use open or closed for the pull request state.");
        }

        if (edit.Reviewers?.Any(string.IsNullOrWhiteSpace) == true)
        {
            throw new GitOperationException("invalid_reviewer", "A reviewer login cannot be empty.");
        }
    }

    internal static void EnsureMerge(PullRequestMergeState state, string method, string expectedHead)
    {
        if (state.Head is not null && !SameHead(state.Head, expectedHead))
        {
            throw MovedHeadException();
        }

        var blocker = state.Requirements.FirstOrDefault(requirement => requirement.State is "unmet" or "unknown");
        if (blocker is not null)
        {
            throw new GitOperationException("requirements", blocker.Text);
        }

        if (!state.Methods.Contains(method, StringComparer.Ordinal))
        {
            throw new GitOperationException("requirements", "This repository does not allow the selected merge method.");
        }
    }

    internal static GitOperationException MovedHeadException() =>
        new("head_moved", "The pull request head changed. Refresh before merging.");

    internal static GitOperationException NoLogException() =>
        new("no_log", "This check has no log here. Open it on the web.");

    internal static PullRequestCheckLog Log(string name, string raw, SecretRedactor redactor)
    {
        var clean = redactor.Redact(TimestampPattern().Replace(AnsiPattern().Replace(raw, ""), ""));
        var bytes = Encoding.UTF8.GetBytes(clean);
        if (bytes.Length <= LogLimit)
        {
            return new PullRequestCheckLog(name, clean, false);
        }

        var start = bytes.Length - LogLimit;
        while ((bytes[start] & 0xC0) == 0x80)
        {
            start++;
        }

        return new PullRequestCheckLog(name, Encoding.UTF8.GetString(bytes.AsSpan(start)), true);
    }

    internal static JsonElement ReadJson(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return default;
        }
    }

    internal static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property)
            ? property
            : default;

    internal static string? Text(JsonElement value, string name)
    {
        var property = Property(value, name);
        return property.ValueKind == JsonValueKind.String ? property.GetString() : null;
    }

    internal static bool? Boolean(JsonElement value, string name) => Property(value, name).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    internal static int? Integer(JsonElement value, string name)
    {
        var property = Property(value, name);
        return property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var number) ? number : null;
    }

    internal static string? NumericId(JsonElement value, string name)
    {
        var property = Property(value, name);
        var raw = property.ValueKind == JsonValueKind.Number ? property.GetRawText() : Text(value, name);
        return IsNumericId(raw) ? raw : null;
    }

    internal static JsonElement[]? Items(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? [.. value.EnumerateArray()] : null;
}
