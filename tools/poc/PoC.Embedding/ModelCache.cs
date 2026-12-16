using System.Security.Cryptography;

namespace PoC.Embedding;

internal sealed record PinnedArtifact(string Repo, string Revision, string RemotePath, string LocalRelativePath, string Sha256);

internal static class ModelCache
{
    internal const string PotionRepo = "minishlab/potion-multilingual-128M";
    internal const string PotionRevision = "73908c3438cf03b6a01bcb9611d62b23d0726f08";

    internal const string E5Repo = "intfloat/multilingual-e5-small";
    internal const string E5Revision = "614241f622f53c4eeff9890bdc4f31cfecc418b3";

    internal static readonly PinnedArtifact PotionTokenizer = new(
        PotionRepo,
        PotionRevision,
        "tokenizer.json",
        Path.Combine("potion-multilingual-128M", PotionRevision, "tokenizer.json"),
        "19F1909063DA3CFE3BD83A782381F040DCCEA475F4816DE11116444A73E1B6A1");

    internal static readonly PinnedArtifact PotionWeights = new(
        PotionRepo,
        PotionRevision,
        "model.safetensors",
        Path.Combine("potion-multilingual-128M", PotionRevision, "model.safetensors"),
        "14B5EB39CB4CE5666DA8AD1F3DC6BE4346E9B2D601C073302FA0A31BF7943397");

    internal static readonly PinnedArtifact E5SentencePiece = new(
        E5Repo,
        E5Revision,
        "onnx/sentencepiece.bpe.model",
        Path.Combine("multilingual-e5-small", E5Revision, "onnx", "sentencepiece.bpe.model"),
        "CFC8146ABE2A0488E9E2A0C56DE7952F7C11AB059ECA145A0A727AFCE0DB2865");

    internal static readonly PinnedArtifact E5TokenizerJson = new(
        E5Repo,
        E5Revision,
        "onnx/tokenizer.json",
        Path.Combine("multilingual-e5-small", E5Revision, "onnx", "tokenizer.json"),
        "0B44A9D7B51C3C62626640CDA0E2C2F70FDACDC25BBBD68038369D14EBDF4C39");

    internal static readonly PinnedArtifact E5OnnxInt8 = new(
        E5Repo,
        E5Revision,
        "onnx/model_qint8_avx512_vnni.onnx",
        Path.Combine("multilingual-e5-small", E5Revision, "onnx", "model_qint8_avx512_vnni.onnx"),
        "DD476DD0C2514E9B9BE83AEB3853FAC0763E0BDF4A71645407587D77C48A2D88");

    internal static readonly PinnedArtifact E5OnnxF32 = new(
        E5Repo,
        E5Revision,
        "onnx/model.onnx",
        Path.Combine("multilingual-e5-small", E5Revision, "onnx", "model.onnx"),
        "CA456C06B3A9505DDFD9131408916DD79290368331E7D76BB621F1CBA6BC8665");

    internal static string DefaultCacheDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "KanbanShift", "poc-cache");
    }

    internal static string GetLocalPath(string cacheDir, PinnedArtifact artifact) =>
        Path.Combine(cacheDir, artifact.LocalRelativePath);

    internal static async Task<string> EnsureAsync(string cacheDir, PinnedArtifact artifact, CancellationToken ct)
    {
        var destination = GetLocalPath(cacheDir, artifact);
        var parent = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(parent);

        if (File.Exists(destination) && MatchesSha256(destination, artifact.Sha256))
        {
            return destination;
        }

        Console.Error.WriteLine($"Downloading {artifact.Repo}/{artifact.RemotePath} ({artifact.Revision[..8]})...");
        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        var url = new Uri($"https://huggingface.co/{artifact.Repo}/resolve/{artifact.Revision}/{artifact.RemotePath}");
        var tmp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            await using var input = await client.GetStreamAsync(url, ct).ConfigureAwait(false);
            await using (var output = File.Create(tmp))
            {
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
            }

            if (!MatchesSha256(tmp, artifact.Sha256))
            {
                throw new InvalidDataException($"SHA-256 mismatch for {artifact.RemotePath}.");
            }

            File.Move(tmp, destination, true);
            return destination;
        }
        finally
        {
            if (File.Exists(tmp))
            {
                File.Delete(tmp);
            }
        }
    }

    internal static bool MatchesSha256(string path, string expectedUpperHex)
    {
        using var stream = File.OpenRead(path);
        var actual = Convert.ToHexString(SHA256.HashData(stream));
        return string.Equals(actual, expectedUpperHex, StringComparison.OrdinalIgnoreCase);
    }
}
