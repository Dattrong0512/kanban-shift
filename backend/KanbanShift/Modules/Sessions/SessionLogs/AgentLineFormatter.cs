using System.Text;
using System.Text.RegularExpressions;
using KanbanShift.Infrastructure.Redaction;

namespace KanbanShift.Modules.Sessions.SessionLogs;

/// <summary>
/// Sanitizes agent activity lines for board cards: strips ANSI escape sequences and control characters,
/// collapses to one clean line, runs <see cref="SecretRedactor"/> BEFORE truncation so trailing secrets are
/// never clipped in half, and enforces the 160-character cap.
/// </summary>
internal static partial class AgentLineFormatter
{
    internal const int MaxLength = 160;

    internal static string? Format(string? raw, SecretRedactor redactor)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var stripped = StripAnsi(raw);
        var singleLine = CollapseWhitespaceAndControl(stripped);
        if (singleLine.Length == 0)
        {
            return null;
        }

        // Redact before truncating so a secret crossing character 160 is fully masked instead of leaking a prefix.
        var redacted = redactor.Redact(singleLine);
        var normalized = CollapseWhitespaceAndControl(redacted);
        if (normalized.Length == 0)
        {
            return null;
        }

        if (normalized.Length <= MaxLength)
        {
            return normalized;
        }

        var truncated = normalized[..(MaxLength - 1)].TrimEnd();
        return truncated.Length == 0 ? normalized[..MaxLength] : truncated + "\u2026";
    }

    internal static string? ExtractLastMeaningfulLine(string? text, SecretRedactor redactor)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var stripped = StripAnsi(text);
        if (TryExtractStructuredSummary(stripped) is { } structuredSummary)
        {
            return Format(structuredSummary, redactor);
        }

        var lines = stripped.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var candidate = lines[i].Trim();
            if (candidate.Length == 0 || IsDecorativeFence(candidate) || IsBareJsonNoise(candidate))
            {
                continue;
            }

            var formatted = Format(candidate, redactor);
            if (formatted is not null)
            {
                return formatted;
            }
        }

        return IsBareJsonNoise(stripped.Trim()) ? null : Format(stripped, redactor);
    }

    private static string? TryExtractStructuredSummary(string text)
    {
        var trimmed = text.Trim();
        if (!trimmed.StartsWith('{'))
        {
            return null;
        }

        var match = StructuredSummaryRegex().Match(trimmed);
        if (!match.Success)
        {
            return null;
        }

        try
        {
            var raw = System.Text.Json.JsonSerializer.Deserialize<string>($"\"{match.Groups[1].Value}\"");
            return string.IsNullOrWhiteSpace(raw) ? null : raw;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static bool IsBareJsonNoise(string line) =>
        line.Length <= 2 && line.All(ch => ch is '{' or '}' or '[' or ']' or ',' or ':' or '"');

    [GeneratedRegex("\"summary\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"", RegexOptions.CultureInvariant)]
    private static partial Regex StructuredSummaryRegex();

    internal static string ShortPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "file";
        }

        var trimmed = path.Trim().Replace('\\', '/');
        var parts = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 2)
        {
            return trimmed;
        }

        return string.Join('/', parts[^2], parts[^1]);
    }

    private static bool IsDecorativeFence(string line)
    {
        if (line.StartsWith("```", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var ch in line)
        {
            if (ch is not ('-' or '=' or '*' or '_' or '`' or '~'))
            {
                return false;
            }
        }

        return true;
    }

    private static string StripAnsi(string value)
    {
        if (!value.Contains('\x1B', StringComparison.Ordinal))
        {
            return value;
        }

        var result = OscSequence().Replace(value, string.Empty);
        result = CsiSequence().Replace(result, string.Empty);
        result = SingleEscapeSequence().Replace(result, string.Empty);
        return result;
    }

    private static string CollapseWhitespaceAndControl(string value)
    {
        var sb = new StringBuilder(Math.Min(value.Length, MaxLength * 2));
        var previousSpace = true;
        foreach (var ch in value)
        {
            if (ch is '\r' or '\n' or '\t' or ' ' || char.IsWhiteSpace(ch))
            {
                if (!previousSpace)
                {
                    sb.Append(' ');
                    previousSpace = true;
                }

                continue;
            }

            if (char.IsControl(ch))
            {
                continue;
            }

            sb.Append(ch);
            previousSpace = false;
        }

        if (sb.Length > 0 && sb[^1] == ' ')
        {
            sb.Length -= 1;
        }

        return sb.ToString();
    }

    // OSC sequences: ESC ] ... (BEL or ST)
    [GeneratedRegex(@"\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)")]
    private static partial Regex OscSequence();

    // CSI sequences: ESC [ params intermediates final
    [GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]")]
    private static partial Regex CsiSequence();

    // Remaining 2-byte ESC sequences (e.g. ESC ( B, ESC =, ESC >)
    [GeneratedRegex(@"\x1B(?:[()#][A-Za-z0-9]|[@-Z\\-_])")]
    private static partial Regex SingleEscapeSequence();
}
