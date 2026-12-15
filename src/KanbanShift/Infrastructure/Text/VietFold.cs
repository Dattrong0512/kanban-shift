using System.Globalization;
using System.Text;

namespace KanbanShift.Infrastructure.Text;

/// <summary>
/// Shared Vietnamese folding (D29, D22): đ→d / Đ→D BEFORE NFD → drop nonspacing marks → NFC → lowercase invariant.
/// Used for FTS5 folded columns and search queries, and as the first step of branch slugs.
/// PoC-Packaging showed FTS5 unicode61 and ICU vi-VN do not fold "đ".
/// </summary>
public static class VietFold
{
    public static string Fold(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var pre = text.Replace('đ', 'd').Replace('Đ', 'D');
        var decomposed = pre.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(ch);
            }
        }
        return sb.ToString().Normalize(NormalizationForm.FormC).ToLowerInvariant();
    }
}
