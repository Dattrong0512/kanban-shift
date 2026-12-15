using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace KanbanShift.Infrastructure.Redaction;

/// <summary>
/// Secret redaction applied to logs, chat, tool output, artifacts and (Phase 2) memory (plan §16).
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
