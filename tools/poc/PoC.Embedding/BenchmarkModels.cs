namespace PoC.Embedding;

internal sealed record CorpusItem(string Id, string Domain, string Language, string Kind, string Body);

internal sealed record QueryCase(string Id, string Category, string Query, string[] RelevantIds);

internal interface IEmbeddingBackend : IDisposable
{
    string Id { get; }

    string DisplayName { get; }

    string ModelRepo { get; }

    string ModelRevision { get; }

    string ModelLicense { get; }

    string RuntimeDescription { get; }

    int Dimensions { get; }

    long DiskSizeBytes { get; }

    float[] EmbedDocument(string text);

    float[] EmbedQuery(string text);
}

internal sealed record MetricSet(
    double RecallAt3,
    double RecallAt5,
    double Mrr,
    int QueryCount);

internal sealed record RetrievalRunResult(
    string Label,
    MetricSet Overall,
    Dictionary<string, MetricSet> ByCategory);

internal sealed record DistanceDistribution(
    double RelevantMedian,
    double RelevantP90,
    double RelevantMax,
    double TopIrrelevantMedian,
    double RelevantPassingProdThresholdRate);

internal sealed record LatencyStats(
    double TotalMs,
    double MeanMs,
    double P50Ms,
    double P95Ms,
    double MaxMs);

internal sealed record MemorySnapshot(
    long BaselinePrivateBytes,
    long BaselineWorkingSetBytes,
    long AfterLoadPrivateBytes,
    long AfterLoadWorkingSetBytes,
    long PeakPrivateBytes,
    long PeakWorkingSetBytes,
    long ProcessPeakWorkingSetBytes,
    long AfterUnloadPrivateBytes,
    long AfterUnloadWorkingSetBytes);

internal sealed record ModelBenchmarkResult(
    string Id,
    string DisplayName,
    string ModelRepo,
    string ModelRevision,
    string ModelLicense,
    string RuntimeDescription,
    int Dimensions,
    long DiskSizeBytes,
    double ModelLoadMs,
    LatencyStats DocumentEmbedLatency,
    LatencyStats QueryEmbedLatency,
    MemorySnapshot Memory,
    DistanceDistribution Distances,
    RetrievalRunResult VectorProdThreshold,
    RetrievalRunResult VectorUnthresholded,
    RetrievalRunResult HybridProdThreshold,
    RetrievalRunResult HybridUnthresholded,
    string? SqliteVecVersion,
    string? TokenizerVerificationNote);

internal sealed record BenchmarkReport(
    string TimestampUtc,
    string MachineOs,
    string DotNetVersion,
    int ProcessorCount,
    int CorpusCount,
    int QueryCount,
    Dictionary<string, int> CorpusByLanguage,
    Dictionary<string, int> QueriesByCategory,
    string? SqliteVecVersion,
    RetrievalRunResult FtsOnly,
    List<ModelBenchmarkResult> Models);
