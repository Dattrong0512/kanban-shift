using System.Text;

namespace KanbanShift.Infrastructure.Text;

/// <summary>Branch name formatting (D29), separate from <see cref="VietFold"/>: TICKET-ID + "-" + slug(title).</summary>
public static class BranchSlug
{
    public const int MaxSlugLength = 120;

    /// <summary>VietFoldPreserveCase → non [A-Za-z0-9] to '-' → collapse '-' → trim → cut at a word boundary ≤ 120 chars.</summary>
    public static string Slugify(string? title, int maxLength = MaxSlugLength)
    {
        var folded = VietFold.FoldPreserveCase(title);
        var sb = new StringBuilder(folded.Length);
        var lastDash = true;
        foreach (var ch in folded)
        {
            if (ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                sb.Append(ch);
                lastDash = false;
            }
            else if (!lastDash)
            {
                sb.Append('-');
                lastDash = true;
            }
        }

        var slug = sb.ToString().Trim('-');
        if (slug.Length <= maxLength)
        {
            return slug;
        }

        var cut = slug[..maxLength];
        var boundary = cut.LastIndexOf('-');
        return (boundary > 0 ? cut[..boundary] : cut).Trim('-');
    }

    /// <summary>
    /// Formats a branch name such as ("PROJ-102", "Fix login bug") → "PROJ-102-Fix-login-bug" (diacritics are folded
    /// via <see cref="VietFold.FoldPreserveCase"/>, redundant leading ticket-key prefixes are stripped). Validate with
    /// <c>git check-ref-format</c> before use.
    /// </summary>
    public static string ForTicket(string ticketKey, string? title)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ticketKey);
        var stripped = StripLeadingTicketKey(ticketKey, title);
        var slug = Slugify(stripped);
        return slug.Length == 0 ? ticketKey : $"{ticketKey}-{slug}";
    }

    private static string? StripLeadingTicketKey(string ticketKey, string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return title;
        }

        var span = title.AsSpan().TrimStart();
        var key = ticketKey.Trim().AsSpan();
        if (span.Length > 0 && span[0] is '[' or '(')
        {
            var inner = span[1..].TrimStart();
            if (inner.StartsWith(key, StringComparison.OrdinalIgnoreCase))
            {
                var afterBracketKey = inner[key.Length..].TrimStart();
                if (afterBracketKey.Length > 0 && afterBracketKey[0] is ']' or ')')
                {
                    return afterBracketKey[1..].ToString();
                }
            }
        }

        if (span.StartsWith(key, StringComparison.OrdinalIgnoreCase))
        {
            var rest = span[key.Length..];
            if (rest.Length == 0 || !char.IsAsciiLetterOrDigit(rest[0]))
            {
                return rest.ToString();
            }
        }

        return title;
    }
}
