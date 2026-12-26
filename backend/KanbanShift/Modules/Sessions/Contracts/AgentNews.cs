using System.Text.Json.Serialization;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Sessions.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter<NewsKind>))]
public enum NewsKind
{
    [JsonStringEnumMemberName("started")]
    Started,
    [JsonStringEnumMemberName("finished")]
    Finished,
    [JsonStringEnumMemberName("failed")]
    Failed,
    [JsonStringEnumMemberName("paused")]
    Paused,
    [JsonStringEnumMemberName("asleep")]
    Asleep,
    [JsonStringEnumMemberName("message")]
    Message,
    [JsonStringEnumMemberName("test")]
    Test,
    [JsonStringEnumMemberName("review")]
    Review,
    [JsonStringEnumMemberName("git")]
    Git,
}

/// <summary>Something an agent or the workflow did. <paramref name="Id"/> is unique and never changes.</summary>
public sealed record NewsItem(string Id, long At, string TicketId, ProviderKind? Agent, string? AgentName, NewsKind Kind, string Text);

[JsonConverter(typeof(JsonStringEnumConverter<NeedKind>))]
public enum NeedKind
{
    [JsonStringEnumMemberName("approval")]
    Approval,
    [JsonStringEnumMemberName("question")]
    Question,
    [JsonStringEnumMemberName("decision")]
    Decision,
    [JsonStringEnumMemberName("testsFailed")]
    TestsFailed,
    [JsonStringEnumMemberName("conflict")]
    Conflict,
    [JsonStringEnumMemberName("ciFailed")]
    CiFailed,
    [JsonStringEnumMemberName("quota")]
    Quota,
    [JsonStringEnumMemberName("failed")]
    Failed,
}

/// <summary>Something that stands still until the user acts.</summary>
public sealed record NeedItem(string Id, long Since, string TicketId, NeedKind Kind, string Text);

/// <summary>Each module tells what happened in its own tables. The Sessions module puts it together for "Agents feed" and "Needs you".</summary>
public interface INewsSource
{
    /// <summary>The newest items that are not after <paramref name="until"/>, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<NewsItem>> NewsAsync(string projectId, long until, int limit, CancellationToken ct);

    Task<IReadOnlyList<NeedItem>> NeedsAsync(string projectId, CancellationToken ct);
}
