using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace KanbanShift.Modules.Memory;

/// <summary>Static Model2Vec lookup. The pinned export contains 500353 little-endian F32 rows, each 256 values wide.</summary>
internal sealed class PotionModel
{
    internal const string Revision = "73908c3438cf03b6a01bcb9611d62b23d0726f08";
    internal const string Model = "minishlab/potion-multilingual-128M";
    private const string Tokenizer = "tokenizer.json";
    private const string Weights = "model.safetensors";
    private const int Width = 256;
    private static readonly Dictionary<string, string> Hashes = new()
    {
        [Weights] = "14B5EB39CB4CE5666DA8AD1F3DC6BE4346E9B2D601C073302FA0A31BF7943397",
        [Tokenizer] = "19F1909063DA3CFE3BD83A782381F040DCCEA475F4816DE11116444A73E1B6A1",
    };

    private readonly Dictionary<string, (int Index, double Score)> _vocab = new(500353, StringComparer.Ordinal);
    private readonly string _weights;
    private readonly int _maxLength;
    private readonly long _offset;

    internal static async Task InstallAsync(string folder, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        foreach (var (file, hash) in Hashes)
        {
            var path = Path.Combine(folder, file);
            if (File.Exists(path) && Matches(path, hash))
            {
                continue;
            }

            var tmp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                await using var input = await client.GetStreamAsync(new Uri($"https://huggingface.co/{Model}/resolve/{Revision}/{file}"), ct).ConfigureAwait(false);
                await using (var output = File.Create(tmp))
                {
                    await input.CopyToAsync(output, ct).ConfigureAwait(false);
                }

                if (!Matches(tmp, hash))
                {
                    throw new InvalidDataException("The downloaded model checksum did not match.");
                }

                File.Move(tmp, path, true);
            }
            finally
            {
                File.Delete(tmp);
            }
        }
    }

    private static bool Matches(string path, string hash)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)) == hash;
    }

    internal PotionModel(string folder)
    {
        if (Hashes.Any(kv => !Matches(Path.Combine(folder, kv.Key), kv.Value)))
        {
            throw new InvalidDataException("Invalid local embedding files.");
        }

        _weights = Path.Combine(folder, Weights);
        using var stream = File.OpenRead(_weights);
        Span<byte> header = stackalloc byte[8];
        stream.ReadExactly(header);
        _offset = 8 + BinaryPrimitives.ReadInt64LittleEndian(header);
        using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, Tokenizer)));
        var index = 0;
        foreach (var row in json.RootElement.GetProperty("model").GetProperty("vocab").EnumerateArray())
        {
            var token = row[0].GetString()!;
            _vocab[token] = (index++, row[1].GetDouble());
            _maxLength = Math.Max(_maxLength, token.Length);
        }
    }

    // Unigram Viterbi segmentation with the export's ASCII punctuation isolation and Metaspace prefix.
    internal List<int> Tokenize(string text)
    {
        var b = new StringBuilder();
        var space = true;
        foreach (var ch in text.Normalize(NormalizationForm.FormKC))
        {
            if (char.IsWhiteSpace(ch))
            {
                space = true;
                continue;
            }

            var punctuation = char.IsAscii(ch) && !char.IsAsciiLetterOrDigit(ch);
            if (space || punctuation)
            {
                b.Append('▁');
            }

            b.Append(ch);
            space = punctuation;
        }

        var input = b.ToString();
        var best = new (double Score, int Token, int From)[input.Length + 1];
        var lookup = _vocab.GetAlternateLookup<ReadOnlySpan<char>>();
        for (var i = 0; i < input.Length; i++)
        {
            for (var length = 1; length <= Math.Min(_maxLength, input.Length - i); length++)
            {
                if (!lookup.TryGetValue(input.AsSpan(i, length), out var token))
                {
                    if (length != 1)
                    {
                        continue;
                    }

                    token = (1, -100);
                }

                var score = best[i].Score + token.Score;
                ref var target = ref best[i + length];
                if (target.Score == 0 || target.Score < score)
                {
                    target = (score, token.Index, i);
                }
            }
        }

        var ids = new List<int>();
        for (var i = input.Length; i > 0; i = best[i].From)
        {
            ids.Add(best[i].Token);
        }

        ids.Reverse();
        return ids;
    }

    internal float[] Embed(string text)
    {
        using var stream = File.OpenRead(_weights);
        var result = new float[Width];
        Span<byte> row = stackalloc byte[Width * sizeof(float)];
        foreach (var id in Tokenize(text).Take(512))
        {
            stream.Position = _offset + id * row.Length;
            stream.ReadExactly(row);
            var values = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(row);
            for (var i = 0; i < Width; i++)
            {
                result[i] += values[i];
            }
        }

        var norm = MathF.Sqrt(result.Sum(v => v * v));
        if (norm > 0)
        {
            for (var i = 0; i < Width; i++)
            {
                result[i] /= norm;
            }
        }

        return result;
    }
}
