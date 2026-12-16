using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace KanbanShift.Infrastructure.Redaction;

/// <summary>
/// Secret redaction applied to logs, chat, tool output, artifacts and memory (plan §16).
/// Pattern-based (known key formats) + exact values registered at runtime (API keys, tokens just read
/// from Credential Manager, bootstrap tokens).
/// </summary>
public sealed partial class SecretRedactor
{
    public const string Mask = "[REDACTED]";
    private const int MinKnownSecretLength = 8;
    private readonly ConcurrentDictionary<string, byte> _known = new(StringComparer.Ordinal);

    /// <summary>Register an exact secret value; every later occurrence is masked.</summary>
    public void Register(string? secret)
    {
        if (!string.IsNullOrEmpty(secret) && secret.Length >= MinKnownSecretLength)
        {
            _known.TryAdd(secret, 0);
        }
    }

    public void Unregister(string? secret)
    {
        if (!string.IsNullOrEmpty(secret))
        {
            _known.TryRemove(secret, out _);
        }
    }

    public StreamingRedactor CreateStream() => new(this);

    internal string[] SnapshotKnown() => [.. _known.Keys.OrderByDescending(k => k.Length)];

    public string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        var s = text;
        // Longest first so a secret containing another registered secret is fully masked.
        foreach (var secret in _known.Keys.OrderByDescending(k => k.Length))
        {
            s = s.Replace(secret, Mask, StringComparison.Ordinal);
        }

        s = PrivateKeyBlock().Replace(s, Mask);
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

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z ]*PRIVATE KEY-----")]
    private static partial Regex PrivateKeyBlock();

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

        // Hold back an unclosed PEM private key block across multiple lines.
        var lastBegin = text.LastIndexOf("-----BEGIN", StringComparison.Ordinal);
        var insidePem = false;
        if (lastBegin >= 0)
        {
            var endIdx = text.IndexOf("-----END", lastBegin, StringComparison.Ordinal);
            var closed = endIdx >= 0 && text.IndexOf("-----", endIdx + 8, StringComparison.Ordinal) >= 0;
            if (!closed && text.Length - lastBegin <= MaxPemHoldback)
            {
                insidePem = true;
                safeCut = Math.Min(safeCut, lastBegin);
            }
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
