using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace PoC.Embedding;

/// <summary>
/// Local ONNX Runtime inference for intfloat/multilingual-e5-small (MIT).
/// Uses SentencePieceTokenizer on onnx/sentencepiece.bpe.model with XLM-RoBERTa fairseq ID mapping:
///   BOS = 0, PAD = 1, EOS = 2, UNK = 3, SP piece id >= 3 -> id + 1.
/// Applies official E5 prefixes ("passage: " / "query: "), masked mean pooling, and L2 normalization.
/// </summary>
internal sealed class E5OnnxBackend : IEmbeddingBackend
{
    private const int MaxTokens = 512;
    private const int XlmrBosId = 0;
    private const int XlmrEosId = 2;
    private const int XlmrUnkId = 3;

    private readonly SentencePieceTokenizer _tokenizer;
    private readonly InferenceSession _session;
    private readonly bool _needsTokenTypeIds;
    private readonly string _outputName;

    internal E5OnnxBackend(string onnxFolder, string onnxFileName, string id, string displayName)
    {
        Id = id;
        DisplayName = displayName;

        var spPath = Path.Combine(onnxFolder, "sentencepiece.bpe.model");
        var modelPath = Path.Combine(onnxFolder, onnxFileName);
        DiskSizeBytes = new FileInfo(spPath).Length + new FileInfo(modelPath).Length;

        using (var spStream = File.OpenRead(spPath))
        {
            _tokenizer = SentencePieceTokenizer.Create(spStream, addBeginningOfSentence: false, addEndOfSentence: false);
        }

        using var options = new SessionOptions();
        options.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
        options.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;

        _session = new InferenceSession(modelPath, options);
        _needsTokenTypeIds = _session.InputMetadata.ContainsKey("token_type_ids");
        _outputName = _session.OutputMetadata.ContainsKey("last_hidden_state")
            ? "last_hidden_state"
            : _session.OutputMetadata.Keys.First();

        var dims = _session.OutputMetadata[_outputName].Dimensions;
        Dimensions = dims.Length >= 3 && dims[2] > 0 ? dims[2] : 384;
    }

    public string Id { get; }

    public string DisplayName { get; }

    public string ModelRepo => ModelCache.E5Repo;

    public string ModelRevision => ModelCache.E5Revision;

    public string ModelLicense => "MIT";

    public string RuntimeDescription => "Microsoft.ML.OnnxRuntime 1.32.0 (CPU) + Microsoft.ML.Tokenizers 3.0.0";

    public int Dimensions { get; }

    public long DiskSizeBytes { get; }

    internal long[] Tokenize(string text)
    {
        var spIds = _tokenizer.EncodeToIds(text);
        var contentLength = Math.Min(spIds.Count, MaxTokens - 2);
        var xlmrIds = new long[contentLength + 2];
        xlmrIds[0] = XlmrBosId;

        for (var i = 0; i < contentLength; i++)
        {
            var raw = spIds[i];
            xlmrIds[i + 1] = raw switch
            {
                0 => XlmrUnkId,
                1 => XlmrBosId,
                2 => XlmrEosId,
                _ => raw + 1,
            };
        }

        xlmrIds[contentLength + 1] = XlmrEosId;
        return xlmrIds;
    }

    internal string VerifyAgainstTokenizerJson(string tokenizerJsonPath)
    {
        using var stream = File.OpenRead(tokenizerJsonPath);
        var jsonTokenizer = SentencePieceTokenizer.CreateFromTokenizerJson(stream, addBeginningOfSentence: false, addEndOfSentence: false);
        var samples = new[]
        {
            "query: đăng nhập bằng email",
            "passage: SQLite writer connections serialize transactions.",
            "query: hủy đơn hàng ví điện tử",
            "query: dang nhap sso loi",
        };

        var exact = 0;
        foreach (var sample in samples)
        {
            var spMapped = Tokenize(sample);
            var jsonRaw = jsonTokenizer.EncodeToIds(sample);
            var jsonWithSpecials = new long[jsonRaw.Count + 2];
            jsonWithSpecials[0] = XlmrBosId;
            for (var i = 0; i < jsonRaw.Count; i++)
            {
                jsonWithSpecials[i + 1] = jsonRaw[i];
            }

            jsonWithSpecials[jsonRaw.Count + 1] = XlmrEosId;
            if (spMapped.SequenceEqual(jsonWithSpecials))
            {
                exact++;
            }
        }

        return $"SentencePiece (.model + XLM-R +1 offset) matched tokenizer.json on {exact}/{samples.Length} multilingual probes";
    }

    public float[] EmbedDocument(string text) => Embed("passage: " + text);

    public float[] EmbedQuery(string text) => Embed("query: " + text);

    private float[] Embed(string prefixedText)
    {
        var inputIds = Tokenize(prefixedText);
        var seqLen = inputIds.Length;
        var attentionMask = new long[seqLen];
        Array.Fill(attentionMask, 1L);

        var inputs = new List<NamedOnnxValue>(3)
        {
            NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(inputIds, [1, seqLen])),
            NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(attentionMask, [1, seqLen])),
        };

        if (_needsTokenTypeIds)
        {
            var tokenTypeIds = new long[seqLen];
            inputs.Add(NamedOnnxValue.CreateFromTensor("token_type_ids", new DenseTensor<long>(tokenTypeIds, [1, seqLen])));
        }

        using var results = _session.Run(inputs);
        var output = results.First(r => r.Name == _outputName).AsTensor<float>();

        var hidden = Dimensions;
        var pooled = new float[hidden];
        for (var t = 0; t < seqLen; t++)
        {
            for (var d = 0; d < hidden; d++)
            {
                pooled[d] += output[0, t, d];
            }
        }

        var invCount = 1f / seqLen;
        var sumSq = 0f;
        for (var d = 0; d < hidden; d++)
        {
            pooled[d] *= invCount;
            sumSq += pooled[d] * pooled[d];
        }

        var norm = MathF.Sqrt(sumSq);
        if (norm > 0f)
        {
            var invNorm = 1f / norm;
            for (var d = 0; d < hidden; d++)
            {
                pooled[d] *= invNorm;
            }
        }

        return pooled;
    }

    public void Dispose()
    {
        _session.Dispose();
    }
}
