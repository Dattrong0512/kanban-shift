using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace KanbanShift.Infrastructure.Security;

/// <summary>What an agent bearer token allows: one agent session, scoped to a project, optionally a ticket, Jira site identity, workflow step, and provider.</summary>
public sealed record AgentGrant(
    string SessionId,
    string ProjectId,
    string? TicketId,
    DateTimeOffset ExpiresAt,
    string? JiraCloudId = null,
    string? JiraSiteUrl = null,
    string? Step = null,
    string? Provider = null);

/// <summary>
/// Per-session bearer tokens for the Agent MCP Proxy (D14). In memory only (a restart revokes everything); only the
/// SHA-256 of a token is kept, so a memory dump of the map does not reveal usable tokens.
/// </summary>
public sealed class AgentTokens(TimeProvider time)
{
    public const string Prefix = "ksa_";
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(12);

    private readonly ConcurrentDictionary<string, AgentGrant> _grants = new(StringComparer.Ordinal);

    public string Issue(
        string sessionId,
        string projectId,
        string? ticketId,
        TimeSpan? lifetime = null,
        string? jiraCloudId = null,
        string? jiraSiteUrl = null,
        string? step = null,
        string? provider = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        Sweep();
        var token = Prefix + Base64Url(RandomNumberGenerator.GetBytes(32));
        _grants[Hash(token)] = new AgentGrant(
            sessionId,
            projectId,
            ticketId,
            time.GetUtcNow() + (lifetime ?? DefaultLifetime),
            jiraCloudId,
            jiraSiteUrl,
            step,
            provider);
        return token;
    }

    /// <summary>D41: a CLI in the terminal daemon still has the token of an earlier run of this app. It gets the same rights again,
    /// until it ends: such a CLI can be idle for days, and its token is revoked with it.</summary>
    public bool Restore(string token, AgentGrant grant)
    {
        if (!token.StartsWith(Prefix, StringComparison.Ordinal) || token.Length > 128)
        {
            return false;
        }

        _grants[Hash(token)] = grant with
        {
            ExpiresAt = DateTimeOffset.MaxValue,
        };
        return true;
    }

    public AgentGrant? Validate(string? token)
    {
        if (string.IsNullOrEmpty(token) || !token.StartsWith(Prefix, StringComparison.Ordinal) || token.Length > 128)
        {
            return null;
        }

        var key = Hash(token);
        if (!_grants.TryGetValue(key, out var grant))
        {
            return null;
        }

        if (grant.ExpiresAt <= time.GetUtcNow())
        {
            _grants.TryRemove(key, out _);
            return null;
        }

        return grant;
    }

    /// <returns>Number of tokens revoked for the session.</returns>
    public int Revoke(string sessionId)
    {
        var revoked = 0;
        foreach (var (key, grant) in _grants)
        {
            if (grant.SessionId == sessionId && _grants.TryRemove(key, out _))
            {
                revoked++;
            }
        }

        return revoked;
    }

    private void Sweep()
    {
        var now = time.GetUtcNow();
        foreach (var (key, grant) in _grants)
        {
            if (grant.ExpiresAt <= now)
            {
                _grants.TryRemove(key, out _);
            }
        }
    }

    private static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
