using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using KanbanShift.Infrastructure.Text;
using Microsoft.Data.Sqlite;

namespace PoC.Embedding;

internal sealed partial class RetrievalEvaluator : IDisposable
{
    private const string VecDllSha256 = "FCF98662A7AD9DCE394B96A88F91032047823831B951C76636787C312A6476E6";
    internal const double ProdCosineDistanceThreshold = 0.68;

    private readonly SqliteConnection _connection;
    private readonly List<CorpusItem> _corpus;
    private readonly Dictionary<string, float[]> _vectors = new(StringComparer.Ordinal);
    private bool _hasVectorsInSqlite;

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Words();

    internal string? SqliteVecVersion { get; }

    internal RetrievalEvaluator(List<CorpusItem> corpus, string? explicitVecDllPath)
    {
        _corpus = corpus;
        _connection = new SqliteConnection("Data Source=:memory:;Pooling=False");
        _connection.Open();

        var vecPath = FindVecDll(explicitVecDllPath);
        if (vecPath is not null)
        {
            VerifyVecHash(vecPath);
            _connection.EnableExtensions(true);
            try
            {
                _connection.LoadExtension(vecPath);
            }
            finally
            {
                _connection.EnableExtensions(false);
            }

            using var versionCmd = _connection.CreateCommand();
            versionCmd.CommandText = "SELECT vec_version()";
            SqliteVecVersion = versionCmd.ExecuteScalar() as string;
        }

        InitializeSchema();
    }

    private void InitializeSchema()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE memories (
                id TEXT PRIMARY KEY,
                body TEXT NOT NULL,
                updated_at INTEGER NOT NULL
            ) STRICT;
            CREATE VIRTUAL TABLE memory_fts USING fts5(body, body_folded, tokenize='unicode61 remove_diacritics 0');
            CREATE TABLE memory_vectors (
                memory_id TEXT PRIMARY KEY REFERENCES memories(id),
                dimensions INTEGER NOT NULL,
                embedding BLOB NOT NULL
            ) STRICT;
            """;
        cmd.ExecuteNonQuery();

        using var tx = _connection.BeginTransaction();
        using var insertMem = _connection.CreateCommand();
        insertMem.Transaction = tx;
        insertMem.CommandText = """
            INSERT INTO memories(id, body, updated_at) VALUES(@id, @body, @updated);
            INSERT INTO memory_fts(rowid, body, body_folded) SELECT rowid, body, @folded FROM memories WHERE id = @id;
            """;
        var idParam = insertMem.Parameters.Add("@id", SqliteType.Text);
        var bodyParam = insertMem.Parameters.Add("@body", SqliteType.Text);
        var updatedParam = insertMem.Parameters.Add("@updated", SqliteType.Integer);
        var foldedParam = insertMem.Parameters.Add("@folded", SqliteType.Text);

        for (var i = 0; i < _corpus.Count; i++)
        {
            var item = _corpus[i];
            idParam.Value = item.Id;
            bodyParam.Value = item.Body;
            updatedParam.Value = 1_765_700_000_000L + i;
            foldedParam.Value = VietFold.Fold(item.Body);
            insertMem.ExecuteNonQuery();
        }

        tx.Commit();
    }

    internal void IndexVectors(Dictionary<string, float[]> documentVectors)
    {
        _vectors.Clear();
        using var tx = _connection.BeginTransaction();

        using (var clear = _connection.CreateCommand())
        {
            clear.Transaction = tx;
            clear.CommandText = "DELETE FROM memory_vectors";
            clear.ExecuteNonQuery();
        }

        using var insert = _connection.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = "INSERT INTO memory_vectors(memory_id, dimensions, embedding) VALUES(@id, @dims, @blob)";
        var idParam = insert.Parameters.Add("@id", SqliteType.Text);
        var dimsParam = insert.Parameters.Add("@dims", SqliteType.Integer);
        var blobParam = insert.Parameters.Add("@blob", SqliteType.Blob);

        foreach (var (id, vec) in documentVectors)
        {
            _vectors[id] = vec;
            idParam.Value = id;
            dimsParam.Value = vec.Length;
            blobParam.Value = ToBytes(vec);
            insert.ExecuteNonQuery();
        }

        tx.Commit();
        _hasVectorsInSqlite = SqliteVecVersion is not null;
    }

    /// <summary>Matches production MemoryStore.ListAsync FTS5 lexical query exactly.</summary>
    internal List<string> SearchFts(string query)
    {
        var terms = Words()
            .Matches(VietFold.Fold(query))
            .Select(m => m.Value)
            .Distinct(StringComparer.Ordinal)
            .Take(16)
            .ToList();

        if (terms.Count == 0)
        {
            return [];
        }

        var match = string.Join(" OR ", terms.Select(t => $"\"{t}\""));
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT m.id
            FROM memories m
            JOIN memory_fts ON memory_fts.rowid = m.rowid
            WHERE memory_fts MATCH @match
            ORDER BY rank, m.updated_at DESC, m.rowid DESC
            LIMIT 100
            """;
        cmd.Parameters.AddWithValue("@match", match);

        var ids = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }

    /// <summary>Matches production MemoryVectors.FindAsync vector query (LIMIT 20, optional &lt; 0.68 cosine distance filter).</summary>
    internal List<(string Id, double Distance)> SearchVector(float[] queryVector, double? maxDistance, int limit = 20)
    {
        if (_hasVectorsInSqlite)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = maxDistance.HasValue
                ? """
                  SELECT v.memory_id, vec_distance_cosine(v.embedding, @data) AS dist
                  FROM memory_vectors v
                  WHERE v.dimensions = @dims AND vec_distance_cosine(v.embedding, @data) < @threshold
                  ORDER BY dist
                  LIMIT @limit
                  """
                : """
                  SELECT v.memory_id, vec_distance_cosine(v.embedding, @data) AS dist
                  FROM memory_vectors v
                  WHERE v.dimensions = @dims
                  ORDER BY dist
                  LIMIT @limit
                  """;
            cmd.Parameters.AddWithValue("@dims", queryVector.Length);
            cmd.Parameters.AddWithValue("@data", ToBytes(queryVector));
            cmd.Parameters.AddWithValue("@limit", limit);
            if (maxDistance.HasValue)
            {
                cmd.Parameters.AddWithValue("@threshold", maxDistance.Value);
            }

            var results = new List<(string Id, double Distance)>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                results.Add((reader.GetString(0), reader.GetDouble(1)));
            }

            return results;
        }

        var fallback = new List<(string Id, double Distance)>(_vectors.Count);
        foreach (var (id, vec) in _vectors)
        {
            var dist = CosineDistance(queryVector, vec);
            if (!maxDistance.HasValue || dist < maxDistance.Value)
            {
                fallback.Add((id, dist));
            }
        }

        fallback.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        return fallback.Count > limit ? fallback[..limit] : fallback;
    }

    /// <summary>Matches production MemoryStore.Fuse RRF formula exactly: 1.0 / (61 + zeroBasedIndex).</summary>
    internal static List<string> FuseRrf(List<string> lexical, List<string> semantic)
    {
        var scores = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var list in new[] { lexical, semantic })
        {
            for (var i = 0; i < list.Count; i++)
            {
                var id = list[i];
                scores[id] = scores.GetValueOrDefault(id) + 1.0 / (61 + i);
            }
        }

        return [.. lexical.Concat(semantic).Distinct(StringComparer.Ordinal).OrderByDescending(id => scores[id]).Take(100)];
    }

    internal static RetrievalRunResult EvaluateRankings(string label, List<QueryCase> queries, Func<QueryCase, List<string>> ranker)
    {
        var allRecall3 = new List<double>(queries.Count);
        var allRecall5 = new List<double>(queries.Count);
        var allMrr = new List<double>(queries.Count);

        var categoryBuckets = new Dictionary<string, (List<double> R3, List<double> R5, List<double> Mrr)>(StringComparer.Ordinal);

        foreach (var q in queries)
        {
            var ranked = ranker(q);
            var relevant = new HashSet<string>(q.RelevantIds, StringComparer.Ordinal);
            var hits3 = ranked.Take(3).Count(relevant.Contains);
            var hits5 = ranked.Take(5).Count(relevant.Contains);
            var r3 = (double)hits3 / relevant.Count;
            var r5 = (double)hits5 / relevant.Count;

            var rr = 0.0;
            for (var i = 0; i < ranked.Count; i++)
            {
                if (relevant.Contains(ranked[i]))
                {
                    rr = 1.0 / (i + 1);
                    break;
                }
            }

            allRecall3.Add(r3);
            allRecall5.Add(r5);
            allMrr.Add(rr);

            if (!categoryBuckets.TryGetValue(q.Category, out var bucket))
            {
                bucket = ([], [], []);
                categoryBuckets[q.Category] = bucket;
            }

            bucket.R3.Add(r3);
            bucket.R5.Add(r5);
            bucket.Mrr.Add(rr);
        }

        var byCategory = new Dictionary<string, MetricSet>(StringComparer.Ordinal);
        foreach (var (category, bucket) in categoryBuckets.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            byCategory[category] = new MetricSet(
                bucket.R3.Average(),
                bucket.R5.Average(),
                bucket.Mrr.Average(),
                bucket.R3.Count);
        }

        var overall = new MetricSet(
            allRecall3.Average(),
            allRecall5.Average(),
            allMrr.Average(),
            queries.Count);

        return new RetrievalRunResult(label, overall, byCategory);
    }

    internal DistanceDistribution MeasureDistanceDistribution(List<QueryCase> queries, Dictionary<string, float[]> queryVectors)
    {
        var relevantDistances = new List<double>();
        var topIrrelevantDistances = new List<double>();

        foreach (var q in queries)
        {
            var qVec = queryVectors[q.Id];
            var relevant = new HashSet<string>(q.RelevantIds, StringComparer.Ordinal);
            var all = SearchVector(qVec, maxDistance: null, limit: _corpus.Count);

            var foundIrrelevant = false;
            foreach (var (id, dist) in all)
            {
                if (relevant.Contains(id))
                {
                    relevantDistances.Add(dist);
                }
                else if (!foundIrrelevant)
                {
                    topIrrelevantDistances.Add(dist);
                    foundIrrelevant = true;
                }
            }
        }

        relevantDistances.Sort();
        topIrrelevantDistances.Sort();

        var passing = relevantDistances.Count(d => d < ProdCosineDistanceThreshold);
        return new DistanceDistribution(
            Percentile(relevantDistances, 0.50),
            Percentile(relevantDistances, 0.90),
            relevantDistances.Count > 0 ? relevantDistances[^1] : 1.0,
            Percentile(topIrrelevantDistances, 0.50),
            relevantDistances.Count > 0 ? (double)passing / relevantDistances.Count : 0.0);
    }

    internal static double Percentile(List<double> sorted, double p)
    {
        if (sorted.Count == 0)
        {
            return 0.0;
        }

        var index = (int)Math.Ceiling(p * sorted.Count) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Count - 1)];
    }

    private static byte[] ToBytes(float[] values) =>
        MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    private static double CosineDistance(float[] a, float[] b)
    {
        double dot = 0;
        double na = 0;
        double nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }

        var denom = Math.Sqrt(na) * Math.Sqrt(nb);
        return denom > 0 ? 1.0 - dot / denom : 1.0;
    }

    private static string? FindVecDll(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
        {
            return explicitPath;
        }

        foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, "web", "node_modules", "sqlite-vec-windows-x64", "vec0.dll");
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                dir = dir.Parent;
            }
        }

        var local = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KanbanShift",
            "extensions",
            "sqlite-vec-0.1.9",
            "vec0.dll");
        return File.Exists(local) ? local : null;
    }

    private static void VerifyVecHash(string path)
    {
        using var stream = File.OpenRead(path);
        var actual = Convert.ToHexString(SHA256.HashData(stream));
        if (!string.Equals(actual, VecDllSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Unexpected SHA-256 for vec0.dll: {actual}");
        }
    }

    public void Dispose()
    {
        _connection.Dispose();
    }
}
