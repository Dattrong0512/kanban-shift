using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace KanbanShift.Infrastructure.Redaction;

/// <summary>
/// Secret redaction applied to logs, chat, tool output, artifacts and memory.
/// Pattern-based (known key formats) + exact values registered at runtime (API keys, tokens just read
/// from Credential Manager, bootstrap tokens). Maintains a cached length-sorted snapshot rebuilt only on mutation
/// or expiry sweep, and supports scoped and expiring registrations so revoked/rotated secrets do not accumulate.
/// </summary>
public sealed partial class SecretRedactor(TimeProvider? time = null)
{
    public const string Mask = "[REDACTED]";
    private const int MinKnownSecretLength = 8;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private readonly HashSet<string> _manual = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _scopes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _temporary = new(StringComparer.Ordinal);
    private volatile string[] _snapshot = [];
    private long _nextExpiryTicks = long.MaxValue;

    public int RegisteredCount => SnapshotKnown().Length;

    /// <summary>Register an exact secret value; every later occurrence is masked until unregistered.</summary>
    public void Register(string? secret)
    {
        if (string.IsNullOrEmpty(secret) || secret.Length < MinKnownSecretLength)
        {
            return;
        }

        lock (_lock)
        {
            if (_manual.Add(secret))
            {
                RebuildSnapshotLocked();
            }
        }
    }

    /// <summary>Register a short-lived secret (such as a bootstrap token) that is evicted automatically after <paramref name="expiresAt"/>.</summary>
    public void RegisterTemporary(string? secret, DateTimeOffset expiresAt)
    {
        if (string.IsNullOrEmpty(secret) || secret.Length < MinKnownSecretLength)
        {
            return;
        }

        lock (_lock)
        {
            SweepExpiredLocked(_time.GetUtcNow());
            if (_temporary.TryGetValue(secret, out var existing) && existing >= expiresAt)
            {
                return;
            }

            _temporary[secret] = expiresAt;
            RebuildSnapshotLocked();
        }
    }

    /// <summary>Replaces all secrets registered under <paramref name="scope"/> so rotated values are dropped cleanly.</summary>
    public void RegisterScope(string scope, params string?[] secrets)
    {
        ArgumentException.ThrowIfNullOrEmpty(scope);
        lock (_lock)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var secret in secrets)
            {
                if (!string.IsNullOrEmpty(secret) && secret.Length >= MinKnownSecretLength)
                {
                    set.Add(secret);
                }
            }

            if (set.Count == 0)
            {
                if (_scopes.Remove(scope))
                {
                    RebuildSnapshotLocked();
                }

                return;
            }

            _scopes[scope] = set;
            RebuildSnapshotLocked();
        }
    }

    /// <summary>Removes all secrets registered under <paramref name="scope"/>.</summary>
    public void UnregisterScope(string? scope)
    {
        if (string.IsNullOrEmpty(scope))
        {
            return;
        }

        lock (_lock)
        {
            if (_scopes.Remove(scope))
            {
                RebuildSnapshotLocked();
            }
        }
    }

    public StreamingRedactor CreateStream() => new(this);

    internal string[] SnapshotKnown()
    {
        var nextExpiry = Volatile.Read(ref _nextExpiryTicks);
        if (nextExpiry != long.MaxValue && _time.GetUtcNow().UtcTicks >= nextExpiry)
        {
            lock (_lock)
            {
                if (SweepExpiredLocked(_time.GetUtcNow()))
                {
                    RebuildSnapshotLocked();
                }
            }
        }

        return _snapshot;
    }

    /// <summary>A redacted copy. JSON that redaction broke comes back as text.</summary>
    public JsonNode? RedactJson(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        var text = node.ToJsonString();
        var redacted = Redact(text);
        if (redacted == text)
        {
            return node.DeepClone();
        }

        try
        {
            return JsonNode.Parse(redacted);
        }
        catch (JsonException)
        {
            return JsonValue.Create(redacted);
        }
    }

    public string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        var s = text;
        // Cached longest-first snapshot so a secret containing another registered secret is fully masked without per-call sorting.
        foreach (var secret in SnapshotKnown())
        {
            s = s.Replace(secret, Mask, StringComparison.Ordinal);
        }

        s = PrivateKeyBlock().Replace(s, Mask);
        s = UnclosedPrivateKeyBlock().Replace(s, Mask);
        s = AuthorizationHeader().Replace(s, m => m.Groups[1].Value + Mask);
        s = JsonSecretField().Replace(s, m => m.Groups[1].Value + Mask);
        s = ConnectionStringSecret().Replace(s, m => m.Groups[1].Value + Mask);
        s = AnthropicKey().Replace(s, Mask);
        s = OpenAiKey().Replace(s, Mask);
        s = AtlassianToken().Replace(s, Mask);
        s = GitHubToken().Replace(s, Mask);
        s = Jwt().Replace(s, Mask);
        return s;
    }

    private bool SweepExpiredLocked(DateTimeOffset now)
    {
        if (_temporary.Count == 0)
        {
            return false;
        }

        List<string>? expired = null;
        foreach (var (secret, expiresAt) in _temporary)
        {
            if (expiresAt <= now)
            {
                expired ??= [];
                expired.Add(secret);
            }
        }

        if (expired is null)
        {
            return false;
        }

        foreach (var secret in expired)
        {
            _temporary.Remove(secret);
        }

        return true;
    }

    private void RebuildSnapshotLocked()
    {
        var all = new HashSet<string>(_manual, StringComparer.Ordinal);
        foreach (var set in _scopes.Values)
        {
            all.UnionWith(set);
        }

        var earliest = long.MaxValue;
        foreach (var (secret, expiresAt) in _temporary)
        {
            all.Add(secret);
            if (expiresAt.UtcTicks < earliest)
            {
                earliest = expiresAt.UtcTicks;
            }
        }

        _snapshot = [.. all.OrderByDescending(k => k.Length)];
        Volatile.Write(ref _nextExpiryTicks, earliest);
    }

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z ]*PRIVATE KEY-----")]
    private static partial Regex PrivateKeyBlock();

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*$")]
    private static partial Regex UnclosedPrivateKeyBlock();

    [GeneratedRegex(@"((?:Authorization|Proxy-Authorization)\s*[:=]\s*""?(?:Bearer|Basic|Token)?\s*)[^\s""',;]+", RegexOptions.IgnoreCase)]
    private static partial Regex AuthorizationHeader();

    [GeneratedRegex(@"(""(?:access_?token|refresh_?token|id_?token|api_?key|apikey|client_?secret|password|secret|token|authorization)""\s*:\s*"")[^""]+", RegexOptions.IgnoreCase)]
    private static partial Regex JsonSecretField();

    [GeneratedRegex(@"((?:password|pwd|secret|api_?key|access_?key|sharedaccesskey|accountkey)\s*=\s*)[^;\s""']+", RegexOptions.IgnoreCase)]
    private static partial Regex ConnectionStringSecret();

    [GeneratedRegex(@"sk-ant-[A-Za-z0-9_\-]{8,}")]
    private static partial Regex AnthropicKey();

    [GeneratedRegex(@"\bsk-(?:proj-|svcacct-|admin-)?[A-Za-z0-9_\-]{20,}")]
    private static partial Regex OpenAiKey();

    [GeneratedRegex(@"\bATATT[A-Za-z0-9_\-=]{20,}")]
    private static partial Regex AtlassianToken();

    [GeneratedRegex(@"\b(?:gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{30,})")]
    private static partial Regex GitHubToken();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_\-]{8,}\.eyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}")]
    private static partial Regex Jwt();
}

/// <summary>
/// Streaming-aware redactor that buffers trailing incomplete tokens, multi-token auth/JSON/connection-string
/// constructs, unclosed PEM blocks, and prefixes of registered secrets so secrets split across chunks are never
/// emitted to live clients before redaction.
/// </summary>
public sealed partial class StreamingRedactor(SecretRedactor redactor)
{
    private const int MaxNonPemHoldback = 2048;
    private const int MaxPemHoldback = 16 * 1024;
    private readonly StringBuilder _buffer = new();

    public string Feed(string? chunk)
    {
        if (string.IsNullOrEmpty(chunk))
        {
            return string.Empty;
        }

        _buffer.Append(chunk);
        var current = _buffer.ToString();
        var safeCut = ComputeSafeCut(current);
        if (safeCut <= 0)
        {
            return string.Empty;
        }

        var prefix = current[..safeCut];
        _buffer.Remove(0, safeCut);
        return redactor.Redact(prefix);
    }

    public string Flush()
    {
        if (_buffer.Length == 0)
        {
            return string.Empty;
        }

        var remaining = _buffer.ToString();
        _buffer.Clear();
        return redactor.Redact(remaining);
    }

    public void Reset() => _buffer.Clear();

    private int ComputeSafeCut(string text)
    {
        var known = redactor.SnapshotKnown();
        var maxKnown = known.Length > 0 ? known[0].Length : 0;

        // Default: keep the trailing non-whitespace token buffered until a delimiter completes it.
        var safeCut = 0;
        for (var i = text.Length - 1; i >= 0; i--)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                safeCut = i + 1;
                break;
            }
        }

        // Never cut through an unclosed or complete PEM block (e.g. inside spaces of "-----END PRIVATE KEY-----").
        var search = 0;
        var insidePem = false;
        while (search < text.Length)
        {
            var beginIdx = text.IndexOf("-----BEGIN", search, StringComparison.Ordinal);
            if (beginIdx < 0)
            {
                break;
            }

            var endIdx = text.IndexOf("-----END", beginIdx, StringComparison.Ordinal);
            var closeIdx = endIdx >= 0 ? text.IndexOf("-----", endIdx + 8, StringComparison.Ordinal) : -1;
            if (closeIdx < 0)
            {
                if (text.Length - beginIdx <= MaxPemHoldback)
                {
                    insidePem = true;
                    safeCut = Math.Min(safeCut, beginIdx);
                }

                break;
            }

            var blockEnd = closeIdx + 5;
            if (safeCut > beginIdx && safeCut < blockEnd)
            {
                safeCut = blockEnd;
            }

            search = blockEnd;
        }

        // Hold back incomplete multi-token secret patterns on the trailing line before safeCut
        // (Authorization header, JSON secret field, connection-string secret).
        if (safeCut > 0)
        {
            var lineStart = text.LastIndexOf('\n', safeCut - 1) + 1;
            var prefixLine = text[lineStart..safeCut];
            var match = TrailingMultiTokenConstruct().Match(prefixLine);
            if (match.Success)
            {
                safeCut = Math.Min(safeCut, lineStart + match.Index);
            }
        }

        // Hold back any suffix that could be the prefix of a registered known secret crossing safeCut.
        if (safeCut > 0 && known.Length > 0)
        {
            foreach (var secret in known)
            {
                var start = Math.Max(0, safeCut - (secret.Length - 1));
                for (var pos = start; pos < safeCut; pos++)
                {
                    var remaining = text.Length - pos;
                    if (remaining < secret.Length)
                    {
                        if (secret.AsSpan().StartsWith(text.AsSpan(pos), StringComparison.Ordinal))
                        {
                            safeCut = Math.Min(safeCut, pos);
                            break;
                        }
                    }
                    else if (pos + secret.Length > safeCut
                             && text.AsSpan(pos, secret.Length).SequenceEqual(secret))
                    {
                        safeCut = Math.Min(safeCut, pos);
                        break;
                    }
                }
            }
        }

        // Cap memory for pathological unspaced blobs that are not inside an active PEM block.
        if (safeCut == 0 && !insidePem)
        {
            var retain = Math.Max(128, maxKnown);
            if (text.Length > Math.Max(MaxNonPemHoldback, retain + 128))
            {
                safeCut = text.Length - retain;
            }
        }

        return safeCut;
    }

    [GeneratedRegex(
        @"(?:(?:Authorization|Proxy-Authorization)\s*[:=]\s*""?(?:(?:Bearer|Basic|Token)\s*)?$|""(?:access_?token|refresh_?token|id_?token|api_?key|apikey|client_?secret|password|secret|token|authorization)""\s*:\s*""?[^""]*$|(?:password|pwd|secret|api_?key|access_?key|sharedaccesskey|accountkey)\s*=\s*$)",
        RegexOptions.IgnoreCase)]
    private static partial Regex TrailingMultiTokenConstruct();
}
