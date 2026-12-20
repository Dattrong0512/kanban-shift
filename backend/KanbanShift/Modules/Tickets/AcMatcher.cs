using System.Security.Cryptography;
using System.Text;
using KanbanShift.Infrastructure.Text;

namespace KanbanShift.Modules.Tickets;

internal sealed record PreviousAc(string AcId, string Key, int Seq, int Position, string Text, string Hash);

internal sealed record MatchedAc(string? AcId, string? Key, int Position, string Text, string Hash, string State);

internal sealed record AcMatch(IReadOnlyList<MatchedAc> Current, IReadOnlyList<PreviousAc> Removed);

/// <summary>
/// Keeps AC identities stable across ticket versions (D30): exact normalized-text matches first, then the most similar
/// remaining criterion (word overlap ≥ 0.5) counts as "modified", everything else is new. Unmatched old AC are removed.
/// </summary>
internal static class AcMatcher
{
    public const double SimilarityThreshold = 0.5;

    public static string Hash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(text))));

    public static string Normalize(string text)
    {
        var folded = VietFold.Fold(text);
        var sb = new StringBuilder(folded.Length);
        var space = false;
        foreach (var ch in folded)
        {
            if (char.IsWhiteSpace(ch))
            {
                space = sb.Length > 0;
                continue;
            }

            if (space)
            {
                sb.Append(' ');
                space = false;
            }

            sb.Append(ch);
        }

        return sb.ToString().TrimEnd('.', ';', ',', ':', '!');
    }

    public static AcMatch Match(IReadOnlyList<PreviousAc> previous, IReadOnlyList<string> current)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        var result = new MatchedAc?[current.Count];
        var hashes = current.Select(Hash).ToArray();

        for (var i = 0; i < current.Count; i++)
        {
            var same = previous.FirstOrDefault(p => !used.Contains(p.AcId) && p.Hash == hashes[i]);
            if (same is not null)
            {
                used.Add(same.AcId);
                result[i] = new MatchedAc(same.AcId, same.Key, i, current[i], hashes[i], "active");
            }
        }

        for (var i = 0; i < current.Count; i++)
        {
            if (result[i] is not null)
            {
                continue;
            }

            PreviousAc? best = null;
            var bestScore = 0.0;
            foreach (var p in previous)
            {
                if (used.Contains(p.AcId))
                {
                    continue;
                }

                var score = Similarity(p.Text, current[i]) + (p.Position == i ? 0.01 : 0);
                if (score > bestScore)
                {
                    best = p;
                    bestScore = score;
                }
            }

            if (best is not null && bestScore >= SimilarityThreshold)
            {
                used.Add(best.AcId);
                result[i] = new MatchedAc(best.AcId, best.Key, i, current[i], hashes[i], "modified");
            }
            else
            {
                result[i] = new MatchedAc(null, null, i, current[i], hashes[i], "added");
            }
        }

        var removed = previous.Where(p => !used.Contains(p.AcId)).ToList();
        return new AcMatch([.. result.Select(r => r!)], removed);
    }

    /// <summary>Jaccard overlap of the folded word sets.</summary>
    public static double Similarity(string a, string b)
    {
        var wa = Words(a);
        var wb = Words(b);
        if (wa.Count == 0 && wb.Count == 0)
        {
            return 1;
        }

        var common = wa.Count(wb.Contains);
        var union = wa.Count + wb.Count - common;
        return union == 0 ? 0 : (double)common / union;
    }

    private static HashSet<string> Words(string text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var sb = new StringBuilder();
        foreach (var ch in Normalize(text))
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
                continue;
            }

            if (sb.Length > 0)
            {
                set.Add(sb.ToString());
                sb.Clear();
            }
        }

        if (sb.Length > 0)
        {
            set.Add(sb.ToString());
        }

        return set;
    }
}
