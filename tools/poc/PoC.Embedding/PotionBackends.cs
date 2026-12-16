using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KanbanShift.Modules.Memory;

namespace PoC.Embedding;

internal sealed class PotionF32Backend : IEmbeddingBackend
{
    private readonly PotionModel _model;

    internal PotionF32Backend(string folder)
    {
        _model = new PotionModel(folder);
        var tokenizerSize = new FileInfo(Path.Combine(folder, "tokenizer.json")).Length;
        var weightsSize = new FileInfo(Path.Combine(folder, "model.safetensors")).Length;
        DiskSizeBytes = tokenizerSize + weightsSize;
    }

    public string Id => "potion-f32";

    public string DisplayName => "Model2Vec potion-multilingual-128M (F32, production)";

    public string ModelRepo => ModelCache.PotionRepo;

    public string ModelRevision => ModelCache.PotionRevision;

    public string ModelLicense => "MIT";

    public string RuntimeDescription => "Pure C# on-demand row lookup (no native ML runtime)";

    public int Dimensions => 256;

    public long DiskSizeBytes { get; }

    public float[] EmbedDocument(string text) => _model.Embed(text);

    public float[] EmbedQuery(string text) => _model.Embed(text);

    public void Dispose()
    {
    }
}

/// <summary>
/// Per-row symmetric INT8 quantized version of Model2Vec potion-multilingual-128M.
/// Quantizes each 256-dim F32 row to (float scale + sbyte[256]) = 260 bytes/row (~130.1 MB vs 512.4 MB F32).
/// Supports on-demand disk lookup matching production PotionModel architecture.
/// </summary>
internal sealed class PotionInt8Backend : IEmbeddingBackend
{
    private const int Width = 256;
    private const int RowCount = 500353;
    private const int HeaderSize = 16;
    private const int RowStride = sizeof(float) + Width;
    private const uint Magic = 0x4956324D; // "M2VI"

    private readonly Dictionary<string, (int Index, double Score)> _vocab = new(RowCount, StringComparer.Ordinal);
    private readonly string _quantizedWeightsPath;
    private readonly int _maxLength;

    internal PotionInt8Backend(string folder)
    {
        var tokenizerPath = Path.Combine(folder, "tokenizer.json");
        var safetensorsPath = Path.Combine(folder, "model.safetensors");
        _quantizedWeightsPath = Path.Combine(folder, "model.int8.bin");
        var hashSidecarPath = Path.Combine(folder, "model.int8.sha256");

        EnsureQuantizedFile(safetensorsPath, _quantizedWeightsPath, hashSidecarPath);

        if (!ModelCache.MatchesSha256(tokenizerPath, ModelCache.PotionTokenizer.Sha256))
        {
            throw new InvalidDataException("Invalid tokenizer checksum.");
        }

        var expectedInt8Hash = File.ReadAllText(hashSidecarPath).Trim();
        if (!ModelCache.MatchesSha256(_quantizedWeightsPath, expectedInt8Hash))
        {
            throw new InvalidDataException("Invalid quantized weights checksum.");
        }

        DiskSizeBytes = new FileInfo(tokenizerPath).Length + new FileInfo(_quantizedWeightsPath).Length;

        using var json = JsonDocument.Parse(File.ReadAllBytes(tokenizerPath));
        var index = 0;
        foreach (var row in json.RootElement.GetProperty("model").GetProperty("vocab").EnumerateArray())
        {
            var token = row[0].GetString()!;
            _vocab[token] = (index++, row[1].GetDouble());
            _maxLength = Math.Max(_maxLength, token.Length);
        }
    }

    public string Id => "potion-int8";

    public string DisplayName => "Model2Vec potion-multilingual-128M (per-row INT8)";

    public string ModelRepo => ModelCache.PotionRepo;

    public string ModelRevision => ModelCache.PotionRevision;

    public string ModelLicense => "MIT";

    public string RuntimeDescription => "Pure C# on-demand INT8 row lookup (quantized locally from F32)";

    public int Dimensions => Width;

    public long DiskSizeBytes { get; }

    internal static void EnsureQuantizedFile(string safetensorsPath, string destinationPath, string hashSidecarPath)
    {
        var expectedSize = HeaderSize + (long)RowCount * RowStride;
        if (File.Exists(destinationPath) && File.Exists(hashSidecarPath) && new FileInfo(destinationPath).Length == expectedSize)
        {
            return;
        }

        Console.Error.WriteLine("Quantizing Model2Vec F32 safetensors to per-row symmetric INT8 cache file...");
        var tmp = destinationPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var input = File.OpenRead(safetensorsPath);
            Span<byte> headerLengthBytes = stackalloc byte[8];
            input.ReadExactly(headerLengthBytes);
            var headerLen = BinaryPrimitives.ReadInt64LittleEndian(headerLengthBytes);
            input.Position = 8 + headerLen;

            using (var output = File.Create(tmp))
            {
                Span<byte> fileHeader = stackalloc byte[HeaderSize];
                BinaryPrimitives.WriteUInt32LittleEndian(fileHeader[0..4], Magic);
                BinaryPrimitives.WriteInt32LittleEndian(fileHeader[4..8], 1);
                BinaryPrimitives.WriteInt32LittleEndian(fileHeader[8..12], RowCount);
                BinaryPrimitives.WriteInt32LittleEndian(fileHeader[12..16], Width);
                output.Write(fileHeader);

                var readBuffer = new byte[Width * sizeof(float)];
                var writeBuffer = new byte[RowStride];

                for (var r = 0; r < RowCount; r++)
                {
                    input.ReadExactly(readBuffer);
                    var floats = MemoryMarshal.Cast<byte, float>(readBuffer);
                    var maxAbs = 0f;
                    for (var i = 0; i < Width; i++)
                    {
                        var abs = MathF.Abs(floats[i]);
                        if (abs > maxAbs)
                        {
                            maxAbs = abs;
                        }
                    }

                    var scale = maxAbs > 0f ? maxAbs / 127f : 0f;
                    BinaryPrimitives.WriteSingleLittleEndian(writeBuffer.AsSpan(0, 4), scale);

                    if (scale > 0f)
                    {
                        var invScale = 1f / scale;
                        for (var i = 0; i < Width; i++)
                        {
                            var q = (int)MathF.Round(floats[i] * invScale);
                            writeBuffer[4 + i] = unchecked((byte)(sbyte)Math.Clamp(q, -127, 127));
                        }
                    }
                    else
                    {
                        writeBuffer.AsSpan(4, Width).Clear();
                    }

                    output.Write(writeBuffer);
                }
            }

            string digest;
            using (var hashStream = File.OpenRead(tmp))
            {
                digest = Convert.ToHexString(SHA256.HashData(hashStream));
            }

            File.Move(tmp, destinationPath, true);
            File.WriteAllText(hashSidecarPath, digest, new UTF8Encoding(false));
        }
        finally
        {
            if (File.Exists(tmp))
            {
                File.Delete(tmp);
            }
        }
    }

    public float[] EmbedDocument(string text) => Embed(text);

    public float[] EmbedQuery(string text) => Embed(text);

    private List<int> Tokenize(string text)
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

    private float[] Embed(string text)
    {
        using var stream = File.OpenRead(_quantizedWeightsPath);
        var result = new float[Width];
        Span<byte> row = stackalloc byte[RowStride];

        foreach (var id in Tokenize(text).Take(512))
        {
            stream.Position = HeaderSize + (long)id * RowStride;
            stream.ReadExactly(row);
            var scale = BinaryPrimitives.ReadSingleLittleEndian(row[0..4]);
            if (scale == 0f)
            {
                continue;
            }

            for (var i = 0; i < Width; i++)
            {
                var q = unchecked((sbyte)row[4 + i]);
                result[i] += q * scale;
            }
        }

        var norm = MathF.Sqrt(result.Sum(v => v * v));
        if (norm > 0f)
        {
            for (var i = 0; i < Width; i++)
            {
                result[i] /= norm;
            }
        }

        return result;
    }

    public void Dispose()
    {
    }
}
