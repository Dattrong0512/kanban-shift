using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using KanbanShift.Infrastructure.Redaction;

namespace KanbanShift.Infrastructure.Security;

/// <summary>D12 bootstrap tokens: 256-bit, single-use, 60 s lifetime; only the SHA-256 is kept in memory.</summary>
public sealed class BootstrapTokens(TimeProvider time, SecretRedactor redactor)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RedactionGrace = TimeSpan.FromMinutes(2);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _pending = new(StringComparer.Ordinal);

    public string Issue()
    {
        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        var expiresAt = time.GetUtcNow() + Lifetime;
        _pending[Hash(token)] = expiresAt;
        redactor.RegisterTemporary(token, expiresAt + RedactionGrace);
        Sweep();
        return token;
    }

    /// <summary>Atomic: of N concurrent calls with the same token at most one returns true.</summary>
    public bool TryConsume(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 128)
        {
            return false;
        }

        return _pending.TryRemove(Hash(token), out var expires) && time.GetUtcNow() <= expires;
    }

    private void Sweep()
    {
        var now = time.GetUtcNow();
        foreach (var (k, exp) in _pending)
        {
            if (exp < now)
            {
                _pending.TryRemove(k, out _);
            }
        }
    }

    internal static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    internal static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

public sealed record BrowserSession(string CsrfToken, DateTimeOffset CreatedAt, string Hash = "");

/// <summary>Opaque in-memory sessions (lost on restart by design). The cookie carries only the random session id.</summary>
public sealed class SessionStore(TimeProvider time, SecretRedactor redactor)
{
    private readonly ConcurrentDictionary<string, BrowserSession> _sessions = new(StringComparer.Ordinal);

    public (string SessionId, BrowserSession Session) Create()
    {
        var id = BootstrapTokens.Base64Url(RandomNumberGenerator.GetBytes(32));
        var hash = BootstrapTokens.Hash(id);
        var session = new BrowserSession(BootstrapTokens.Base64Url(RandomNumberGenerator.GetBytes(32)), time.GetUtcNow(), hash);
        _sessions[hash] = session;
        redactor.RegisterScope("browser:" + hash, id, session.CsrfToken);
        return (id, session);
    }

    public BrowserSession? Get(string? sessionId) =>
        string.IsNullOrEmpty(sessionId) || sessionId.Length > 128 ? null
            : _sessions.TryGetValue(BootstrapTokens.Hash(sessionId), out var s) ? s : null;

    public bool ContainsHash(string? sessionHash) =>
        !string.IsNullOrEmpty(sessionHash) && _sessions.ContainsKey(sessionHash);

    public string? Remove(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return null;
        }

        var hash = BootstrapTokens.Hash(sessionId);
        var removed = _sessions.TryRemove(hash, out _);
        redactor.UnregisterScope("browser:" + hash);
        return removed ? hash : null;
    }

    public int Count => _sessions.Count;
}

/// <summary>Opens the default browser on a fresh single-use bootstrap URL. Tests replace the opener.</summary>
public sealed class BrowserLauncher(BootstrapTokens tokens, LocalEndpoint endpoint, Action<string>? opener = null)
{
    /// <summary>An address that signs one window in, once.</summary>
    public string NewSessionUrl() => $"{endpoint.Origin}/auth#t={tokens.Issue()}";

    public string OpenNewSession()
    {
        var url = NewSessionUrl();
        (opener ?? DefaultOpen)(url);
        return url;
    }

    private static void DefaultOpen(string url) =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
}

/// <summary>Opens external https pages (Atlassian sign-in) in the system browser.</summary>
public sealed class ExternalBrowser(Action<string>? opener = null)
{
    public void Open(Uri url)
    {
        if (url.Scheme != Uri.UriSchemeHttps && !url.IsLoopback)
        {
            throw new ArgumentException("Only https or loopback URLs can be opened.", nameof(url));
        }

        if (opener is not null)
        {
            opener(url.AbsoluteUri);
            return;
        }

        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })?.Dispose();
    }
}

/// <summary>The canonical origin http://127.0.0.1:&lt;actual-port&gt; (set once Kestrel has bound).</summary>
public sealed class LocalEndpoint
{
    private int _port;
    public int Port => _port;
    public string Host => $"127.0.0.1:{_port}";
    public string Origin => $"http://127.0.0.1:{_port}";
    public void SetPort(int port) => Interlocked.Exchange(ref _port, port);
}
