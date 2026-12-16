using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace PoC.Embedding;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private static readonly string[] DefaultModels =
    [
        "potion-f32",
        "potion-int8",
        "e5-small-int8",
        "e5-small-f32",
    ];

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var parsed = ParseArgs(args);

        var dataDir = parsed.DataDir ?? Path.Combine(AppContext.BaseDirectory, "data");
        var cacheDir = parsed.CacheDir ?? ModelCache.DefaultCacheDirectory();

        var corpus = LoadJson<List<CorpusItem>>(Path.Combine(dataDir, "corpus.json"));
        var queries = LoadJson<List<QueryCase>>(Path.Combine(dataDir, "queries.json"));

        if (parsed.WorkerModel is not null)
        {
            return RunIsolatedWorker(parsed.WorkerModel, cacheDir, corpus, queries, parsed.VecDll);
        }

        return await RunOrchestratorAsync(parsed, dataDir, cacheDir, corpus, queries).ConfigureAwait(false);
    }

    private static async Task<int> RunOrchestratorAsync(
        CliArgs parsed,
        string dataDir,
        string cacheDir,
        List<CorpusItem> corpus,
        List<QueryCase> queries)
    {
        var modelIds = parsed.Models ?? DefaultModels;
        await EnsureRequiredArtifactsAsync(cacheDir, modelIds, CancellationToken.None).ConfigureAwait(false);

        using var ftsEvaluator = new RetrievalEvaluator(corpus, parsed.VecDll);
        var ftsOnly = RetrievalEvaluator.EvaluateRankings(
            "FTS5 + VietFold",
            queries,
            q => ftsEvaluator.SearchFts(q.Query));

        var results = new List<ModelBenchmarkResult>(modelIds.Length);
        var exePath = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot resolve current executable path.");

        foreach (var modelId in modelIds)
        {
            Console.Error.WriteLine($"Running isolated benchmark worker for {modelId}...");
            var workerResult = await InvokeWorkerProcessAsync(exePath, modelId, dataDir, cacheDir, parsed.VecDll).ConfigureAwait(false);
            results.Add(workerResult);
        }

        var report = new BenchmarkReport(
            DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            RuntimeInformation.OSDescription,
            RuntimeInformation.FrameworkDescription,
            Environment.ProcessorCount,
            corpus.Count,
            queries.Count,
            corpus.GroupBy(c => c.Language).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count()),
            queries.GroupBy(q => q.Category).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count()),
            ftsEvaluator.SqliteVecVersion,
            ftsOnly,
            results);

        if (!string.IsNullOrWhiteSpace(parsed.OutPath))
        {
            var outDir = Path.GetDirectoryName(Path.GetFullPath(parsed.OutPath));
            if (!string.IsNullOrWhiteSpace(outDir))
            {
                Directory.CreateDirectory(outDir);
            }

            await File.WriteAllTextAsync(parsed.OutPath, JsonSerializer.Serialize(report, JsonOptions), new UTF8Encoding(false)).ConfigureAwait(false);
            Console.Error.WriteLine($"Wrote JSON report to {parsed.OutPath}");
        }

        PrintMarkdownSummary(report);
        return 0;
    }

    private static async Task EnsureRequiredArtifactsAsync(string cacheDir, string[] modelIds, CancellationToken ct)
    {
        var needsPotion = modelIds.Any(m => m is "potion-f32" or "potion-int8");
        var needsE5Int8 = modelIds.Contains("e5-small-int8", StringComparer.Ordinal);
        var needsE5F32 = modelIds.Contains("e5-small-f32", StringComparer.Ordinal);

        if (needsPotion)
        {
            await ModelCache.EnsureAsync(cacheDir, ModelCache.PotionTokenizer, ct).ConfigureAwait(false);
            await ModelCache.EnsureAsync(cacheDir, ModelCache.PotionWeights, ct).ConfigureAwait(false);

            if (modelIds.Contains("potion-int8", StringComparer.Ordinal))
            {
                var potionFolder = Path.GetDirectoryName(ModelCache.GetLocalPath(cacheDir, ModelCache.PotionWeights))!;
                PotionInt8Backend.EnsureQuantizedFile(
                    Path.Combine(potionFolder, "model.safetensors"),
                    Path.Combine(potionFolder, "model.int8.bin"),
                    Path.Combine(potionFolder, "model.int8.sha256"));
            }
        }

        if (needsE5Int8 || needsE5F32)
        {
            await ModelCache.EnsureAsync(cacheDir, ModelCache.E5SentencePiece, ct).ConfigureAwait(false);
            await ModelCache.EnsureAsync(cacheDir, ModelCache.E5TokenizerJson, ct).ConfigureAwait(false);
        }

        if (needsE5Int8)
        {
            await ModelCache.EnsureAsync(cacheDir, ModelCache.E5OnnxInt8, ct).ConfigureAwait(false);
        }

        if (needsE5F32)
        {
            await ModelCache.EnsureAsync(cacheDir, ModelCache.E5OnnxF32, ct).ConfigureAwait(false);
        }
    }

    private static async Task<ModelBenchmarkResult> InvokeWorkerProcessAsync(
        string exePath,
        string modelId,
        string dataDir,
        string cacheDir,
        string? vecDll)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        if (Path.GetFileNameWithoutExtension(exePath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            psi.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "poc-embedding.dll"));
        }

        psi.ArgumentList.Add("--worker");
        psi.ArgumentList.Add(modelId);
        psi.ArgumentList.Add("--data-dir");
        psi.ArgumentList.Add(dataDir);
        psi.ArgumentList.Add("--cache-dir");
        psi.ArgumentList.Add(cacheDir);

        if (!string.IsNullOrWhiteSpace(vecDll))
        {
            psi.ArgumentList.Add("--vec-dll");
            psi.ArgumentList.Add(vecDll);
        }

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start worker for {modelId}.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync().ConfigureAwait(false);

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(stderr))
        {
            Console.Error.Write(stderr);
        }

        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"Worker '{modelId}' exited with code {proc.ExitCode}.");
        }

        return JsonSerializer.Deserialize<ModelBenchmarkResult>(stdout, JsonOptions)
            ?? throw new InvalidOperationException($"Worker '{modelId}' returned empty JSON.");
    }

    private static int RunIsolatedWorker(
        string modelId,
        string cacheDir,
        List<CorpusItem> corpus,
        List<QueryCase> queries,
        string? vecDll)
    {
        using var evaluator = new RetrievalEvaluator(corpus, vecDll);

        GC.Collect(2, GCCollectionMode.Forced, true, true);
        GC.WaitForPendingFinalizers();
        var (basePrivate, baseWs) = MemoryTracker.CaptureCurrent();

        using var tracker = new MemoryTracker();
        var run = RunBackendPhase(modelId, cacheDir, corpus, queries, evaluator);
        var (peakPrivate, peakWs) = tracker.SnapshotPeaks();
        var processPeakWs = MemoryTracker.CaptureProcessPeakWorkingSet();

        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        GC.WaitForPendingFinalizers();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        var (afterUnloadPrivate, afterUnloadWs) = MemoryTracker.CaptureCurrent();

        var ftsCache = queries.ToDictionary(q => q.Id, q => evaluator.SearchFts(q.Query), StringComparer.Ordinal);
        var vecProdCache = queries.ToDictionary(
            q => q.Id,
            q => evaluator.SearchVector(run.QueryVectors[q.Id], RetrievalEvaluator.ProdCosineDistanceThreshold, 20).Select(x => x.Id).ToList(),
            StringComparer.Ordinal);
        var vecFullCache = queries.ToDictionary(
            q => q.Id,
            q => evaluator.SearchVector(run.QueryVectors[q.Id], maxDistance: null, 20).Select(x => x.Id).ToList(),
            StringComparer.Ordinal);

        var vecProd = RetrievalEvaluator.EvaluateRankings($"{run.Id} (vector <0.68)", queries, q => vecProdCache[q.Id]);
        var vecFull = RetrievalEvaluator.EvaluateRankings($"{run.Id} (vector top-20)", queries, q => vecFullCache[q.Id]);
        var hybridProd = RetrievalEvaluator.EvaluateRankings($"{run.Id} (hybrid RRF <0.68)", queries, q => RetrievalEvaluator.FuseRrf(ftsCache[q.Id], vecProdCache[q.Id]));
        var hybridFull = RetrievalEvaluator.EvaluateRankings($"{run.Id} (hybrid RRF top-20)", queries, q => RetrievalEvaluator.FuseRrf(ftsCache[q.Id], vecFullCache[q.Id]));
        var distStats = evaluator.MeasureDistanceDistribution(queries, run.QueryVectors);

        var result = new ModelBenchmarkResult(
            run.Id,
            run.DisplayName,
            run.Repo,
            run.Revision,
            run.License,
            run.Runtime,
            run.Dimensions,
            run.DiskSize,
            run.LoadMs,
            run.DocLatency,
            run.QueryLatency,
            new MemorySnapshot(
                basePrivate,
                baseWs,
                run.AfterLoadPrivate,
                run.AfterLoadWs,
                peakPrivate,
                peakWs,
                processPeakWs,
                afterUnloadPrivate,
                afterUnloadWs),
            distStats,
            vecProd,
            vecFull,
            hybridProd,
            hybridFull,
            evaluator.SqliteVecVersion,
            run.TokenizerNote);

        Console.WriteLine(JsonSerializer.Serialize(result, JsonOptions));
        return 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static BackendPhaseResult RunBackendPhase(
        string modelId,
        string cacheDir,
        List<CorpusItem> corpus,
        List<QueryCase> queries,
        RetrievalEvaluator evaluator)
    {
        var loadSw = Stopwatch.StartNew();
        using var backend = CreateBackend(modelId, cacheDir);
        loadSw.Stop();

        var (afterLoadPrivate, afterLoadWs) = MemoryTracker.CaptureCurrent();

        string? tokenizerNote = null;
        if (backend is E5OnnxBackend e5)
        {
            var jsonPath = ModelCache.GetLocalPath(cacheDir, ModelCache.E5TokenizerJson);
            if (File.Exists(jsonPath))
            {
                tokenizerNote = e5.VerifyAgainstTokenizerJson(jsonPath);
            }
        }

        // Warm up one call outside latency stats so JIT/ORT graph caches settle before per-item timing,
        // while keeping RAM tracking active across the full run.
        _ = backend.EmbedDocument(corpus[0].Body);

        var docVectors = new Dictionary<string, float[]>(corpus.Count, StringComparer.Ordinal);
        var docTimings = new List<double>(corpus.Count);
        var totalDocSw = Stopwatch.StartNew();
        foreach (var item in corpus)
        {
            var sw = Stopwatch.StartNew();
            var vec = backend.EmbedDocument(item.Body);
            sw.Stop();
            docVectors[item.Id] = vec;
            docTimings.Add(sw.Elapsed.TotalMilliseconds);
        }

        totalDocSw.Stop();
        evaluator.IndexVectors(docVectors);

        var queryVectors = new Dictionary<string, float[]>(queries.Count, StringComparer.Ordinal);
        var queryTimings = new List<double>(queries.Count);
        var totalQuerySw = Stopwatch.StartNew();
        foreach (var q in queries)
        {
            var sw = Stopwatch.StartNew();
            var vec = backend.EmbedQuery(q.Query);
            sw.Stop();
            queryVectors[q.Id] = vec;
            queryTimings.Add(sw.Elapsed.TotalMilliseconds);
        }

        totalQuerySw.Stop();

        return new BackendPhaseResult(
            backend.Id,
            backend.DisplayName,
            backend.ModelRepo,
            backend.ModelRevision,
            backend.ModelLicense,
            backend.RuntimeDescription,
            backend.Dimensions,
            backend.DiskSizeBytes,
            loadSw.Elapsed.TotalMilliseconds,
            afterLoadPrivate,
            afterLoadWs,
            ComputeLatencyStats(docTimings, totalDocSw.Elapsed.TotalMilliseconds),
            ComputeLatencyStats(queryTimings, totalQuerySw.Elapsed.TotalMilliseconds),
            queryVectors,
            tokenizerNote);
    }

    private static IEmbeddingBackend CreateBackend(string modelId, string cacheDir)
    {
        var potionFolder = Path.GetDirectoryName(ModelCache.GetLocalPath(cacheDir, ModelCache.PotionWeights))!;
        var e5OnnxFolder = Path.GetDirectoryName(ModelCache.GetLocalPath(cacheDir, ModelCache.E5SentencePiece))!;

        return modelId switch
        {
            "potion-f32" => new PotionF32Backend(potionFolder),
            "potion-int8" => new PotionInt8Backend(potionFolder),
            "e5-small-int8" => new E5OnnxBackend(
                e5OnnxFolder,
                "model_qint8_avx512_vnni.onnx",
                "e5-small-int8",
                "Multilingual-E5-small (ONNX INT8)"),
            "e5-small-f32" => new E5OnnxBackend(
                e5OnnxFolder,
                "model.onnx",
                "e5-small-f32",
                "Multilingual-E5-small (ONNX F32)"),
            _ => throw new ArgumentException($"Unknown model id '{modelId}'. Expected one of: {string.Join(", ", DefaultModels)}"),
        };
    }

    private static LatencyStats ComputeLatencyStats(List<double> timings, double totalMs)
    {
        var sorted = new List<double>(timings);
        sorted.Sort();
        return new LatencyStats(
            totalMs,
            sorted.Average(),
            RetrievalEvaluator.Percentile(sorted, 0.50),
            RetrievalEvaluator.Percentile(sorted, 0.95),
            sorted[^1]);
    }

    private static T LoadJson<T>(string path)
    {
        var raw = File.ReadAllText(path, Encoding.UTF8);
        return JsonSerializer.Deserialize<T>(raw, JsonOptions)
            ?? throw new InvalidDataException($"Could not deserialize {path}");
    }

    private static CliArgs ParseArgs(string[] args)
    {
        string? workerModel = null;
        string? dataDir = null;
        string? cacheDir = null;
        string? outPath = null;
        string? vecDll = null;
        string[]? models = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--worker" when i + 1 < args.Length:
                    workerModel = args[++i];
                    break;
                case "--data-dir" when i + 1 < args.Length:
                    dataDir = args[++i];
                    break;
                case "--cache-dir" when i + 1 < args.Length:
                    cacheDir = args[++i];
                    break;
                case "--out" when i + 1 < args.Length:
                    outPath = args[++i];
                    break;
                case "--vec-dll" when i + 1 < args.Length:
                    vecDll = args[++i];
                    break;
                case "--models" when i + 1 < args.Length:
                    models = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    break;
            }
        }

        return new CliArgs(workerModel, dataDir, cacheDir, outPath, vecDll, models);
    }

    private static void PrintMarkdownSummary(BenchmarkReport report)
    {
        Console.WriteLine($"# PoC.Embedding Benchmark Summary ({report.CorpusCount} memories, {report.QueryCount} queries)");
        Console.WriteLine($"OS: {report.MachineOs} | Runtime: {report.DotNetVersion} | CPUs: {report.ProcessorCount} | sqlite-vec: {report.SqliteVecVersion ?? "fallback"}");
        Console.WriteLine();

        Console.WriteLine("## Retrieval Quality (Overall)");
        Console.WriteLine("| Mode | Recall@3 | Recall@5 | MRR |");
        Console.WriteLine("|---|---:|---:|---:|");
        PrintMetricRow("FTS5 + VietFold", report.FtsOnly.Overall);
        foreach (var m in report.Models)
        {
            PrintMetricRow($"{m.Id} — Vector (<0.68 prod)", m.VectorProdThreshold.Overall);
            PrintMetricRow($"{m.Id} — Vector (top-20 no cutoff)", m.VectorUnthresholded.Overall);
            PrintMetricRow($"{m.Id} — Hybrid RRF (<0.68 prod)", m.HybridProdThreshold.Overall);
            PrintMetricRow($"{m.Id} — Hybrid RRF (top-20 no cutoff)", m.HybridUnthresholded.Overall);
        }

        Console.WriteLine();
        Console.WriteLine("## Latency, Disk Size & Peak RAM (Isolated Process per Model)");
        Console.WriteLine("| Model | Dims | Disk (MB) | Load (ms) | Item mean / p95 (ms) | Query mean / p95 (ms) | Peak Private (MB) | Peak WS (MB) | Post-unload Private / WS (MB) |");
        Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var m in report.Models)
        {
            Console.WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "| {0} | {1} | {2:F1} | {3:F0} | {4:F2} / {5:F2} | {6:F2} / {7:F2} | {8:F1} | {9:F1} | {10:F1} / {11:F1} |",
                m.Id,
                m.Dimensions,
                m.DiskSizeBytes / 1_000_000.0,
                m.ModelLoadMs,
                m.DocumentEmbedLatency.MeanMs,
                m.DocumentEmbedLatency.P95Ms,
                m.QueryEmbedLatency.MeanMs,
                m.QueryEmbedLatency.P95Ms,
                m.Memory.PeakPrivateBytes / (1024.0 * 1024.0),
                m.Memory.ProcessPeakWorkingSetBytes / (1024.0 * 1024.0),
                m.Memory.AfterUnloadPrivateBytes / (1024.0 * 1024.0),
                m.Memory.AfterUnloadWorkingSetBytes / (1024.0 * 1024.0)));
        }

        Console.WriteLine();
        Console.WriteLine("## Cosine Distance Distribution (vs Production 0.68 Cutoff)");
        Console.WriteLine("| Model | Relevant median | Relevant p90 | Relevant max | Top-irrelevant median | Relevant < 0.68 |");
        Console.WriteLine("|---|---:|---:|---:|---:|---:|");
        foreach (var m in report.Models)
        {
            Console.WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "| {0} | {1:F4} | {2:F4} | {3:F4} | {4:F4} | {5:P1} |",
                m.Id,
                m.Distances.RelevantMedian,
                m.Distances.RelevantP90,
                m.Distances.RelevantMax,
                m.Distances.TopIrrelevantMedian,
                m.Distances.RelevantPassingProdThresholdRate));
        }

        Console.WriteLine();
        Console.WriteLine("## Per-Category Recall@5 / MRR (FTS5 vs Hybrid RRF <0.68)");
        var categories = report.QueriesByCategory.Keys.ToList();
        Console.Write("| Mode |");
        foreach (var cat in categories)
        {
            Console.Write($" {cat} |");
        }

        Console.WriteLine();
        Console.Write("|---|");
        foreach (var _ in categories)
        {
            Console.Write("---:|");
        }

        Console.WriteLine();
        PrintCategoryRow("FTS5 + VietFold", report.FtsOnly, categories);
        foreach (var m in report.Models)
        {
            PrintCategoryRow($"{m.Id} Vector", m.VectorProdThreshold, categories);
            PrintCategoryRow($"{m.Id} Hybrid RRF", m.HybridProdThreshold, categories);
        }
    }

    private static void PrintMetricRow(string name, MetricSet m)
    {
        Console.WriteLine(string.Format(
            CultureInfo.InvariantCulture,
            "| {0} | {1:P1} | {2:P1} | {3:F3} |",
            name,
            m.RecallAt3,
            m.RecallAt5,
            m.Mrr));
    }

    private static void PrintCategoryRow(string name, RetrievalRunResult run, List<string> categories)
    {
        Console.Write($"| {name} |");
        foreach (var cat in categories)
        {
            var m = run.ByCategory[cat];
            Console.Write(string.Format(CultureInfo.InvariantCulture, " {0:P0} / {1:F2} |", m.RecallAt5, m.Mrr));
        }

        Console.WriteLine();
    }

    private sealed record CliArgs(
        string? WorkerModel,
        string? DataDir,
        string? CacheDir,
        string? OutPath,
        string? VecDll,
        string[]? Models);

    private sealed record BackendPhaseResult(
        string Id,
        string DisplayName,
        string Repo,
        string Revision,
        string License,
        string Runtime,
        int Dimensions,
        long DiskSize,
        double LoadMs,
        long AfterLoadPrivate,
        long AfterLoadWs,
        LatencyStats DocLatency,
        LatencyStats QueryLatency,
        Dictionary<string, float[]> QueryVectors,
        string? TokenizerNote);
}
