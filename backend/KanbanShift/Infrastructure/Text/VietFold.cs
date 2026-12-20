using System.Globalization;
using System.Text;

namespace KanbanShift.Infrastructure.Text;

/// <summary>
/// Shared Vietnamese diacritic folding (D29, D22): maps Latin d-stroke (U+0111/U+0110) to ASCII d/D before NFD
/// decomposition, strips nonspacing marks, and normalizes to NFC. <see cref="Fold"/> additionally converts to invariant
/// lowercase for FTS5 folded columns and search queries, while <see cref="FoldPreserveCase"/> keeps ASCII letter casing
/// for case-preserving branch slugs.
/// PoC-Packaging showed FTS5 unicode61 and ICU vi-VN do not fold d-stroke.
/// </summary>
public static class VietFold
{
    // Character folding map for Vietnamese d-stroke, which Unicode NFD decomposition does not strip.
    private const char LowerDStroke = 'đ';
    private const char UpperDStroke = 'Đ';

    public static string Fold(string? text) =>
        FoldPreserveCase(text).ToLowerInvariant();

    public static string FoldPreserveCase(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var pre = text.Replace(LowerDStroke, 'd').Replace(UpperDStroke, 'D');
        var decomposed = pre.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(ch);
            }
        }

        return sb.ToString().Normalize(NormalizationForm.FormC);
    }
}
