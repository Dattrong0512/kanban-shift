using System.Text;

namespace KanbanShift.Infrastructure.Text;

/// <summary>Branch name formatting (D29), separate from <see cref="VietFold"/>: TICKET-ID + "-" + slug(title).</summary>
public static class BranchSlug
{
    public const int MaxSlugLength = 50;

    /// <summary>VietFold → non [a-z0-9] to '-' → collapse '-' → trim → cut at a word boundary ≤ 50 chars.</summary>
    public static string Slugify(string? title, int maxLength = MaxSlugLength)
    {
        var folded = VietFold.Fold(title);
        var sb = new StringBuilder(folded.Length);
        var lastDash = true;
        foreach (var ch in folded)
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9')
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

    /// <summary>e.g. ("PROJ-102", "Fix login bug") → "PROJ-102-fix-login-bug" (diacritics are folded via <see cref="VietFold"/>). Validate with `git check-ref-format` before use.</summary>
    public static string ForTicket(string ticketKey, string? title)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ticketKey);
        var slug = Slugify(title);
        return slug.Length == 0 ? ticketKey : $"{ticketKey}-{slug}";
    }
}
