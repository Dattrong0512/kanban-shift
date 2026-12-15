// PoC-Packaging: one self-contained single-file win-x64 exe that serves an embedded React SPA,
// a SignalR hub, Microsoft.Data.Sqlite (WAL + FTS5) and loads the sqlite-vec extension from disk.
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.FileProviders;

const string VecSha256 = "fcf98662a7ad9dce394b96a88f91032047823831b951c76636787c312a6476e6"; // sqlite-vec-windows-x64 0.1.9
const string VecVersionDir = "sqlite-vec-0.1.9";

var port = ArgValue(args, "--port") ?? "5199";
var dataDir = ArgValue(args, "--data") ?? Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KanbanShift-poc");
Directory.CreateDirectory(dataDir);

var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Services.AddSignalR();
builder.Services.AddHostedService<Ticker>();

var app = builder.Build();

var spa = new ManifestEmbeddedFileProvider(Assembly.GetExecutingAssembly(), "wwwroot");
app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = spa });
app.UseStaticFiles(new StaticFileOptions { FileProvider = spa });
app.MapHub<PocHub>("/hubs/poc");

app.MapGet("/api/info", () =>
{
    var p = Process.GetCurrentProcess();
    p.Refresh();
    var natives = p.Modules.Cast<ProcessModule>()
        .Where(m => m.ModuleName.Contains("sqlite", StringComparison.OrdinalIgnoreCase)
                 || m.ModuleName.Contains("vec0", StringComparison.OrdinalIgnoreCase)
                 || m.ModuleName.StartsWith("icu", StringComparison.OrdinalIgnoreCase))
        .Select(m => new { m.ModuleName, m.FileName }).ToArray();
    var vi = CultureInfo.GetCultureInfo("vi-VN");
    return new
    {
        runtime = RuntimeInformation.FrameworkDescription,
        os = RuntimeInformation.OSDescription,
        arch = RuntimeInformation.ProcessArchitecture.ToString(),
        processPath = Environment.ProcessPath,
        baseDirectory = AppContext.BaseDirectory,
        singleFile = string.IsNullOrEmpty(Assembly.GetExecutingAssembly().Location),
        startupMs = (DateTime.Now - p.StartTime).TotalMilliseconds,
        workingSetMb = p.WorkingSet64 / 1048576.0,
        privateMb = p.PrivateMemorySize64 / 1048576.0,
        gcHeapMb = GC.GetTotalMemory(false) / 1048576.0,
        threads = p.Threads.Count,
        natives,
        globalization = new
        {
            icu = !AppContextSwitch("System.Globalization.UseNls"),
            // ICU-based comparison: does ignoring diacritics fold "đăng nhập" to "dang nhap"? (đ is a separate letter)
            ignoreNonSpace_dang_nhap = string.Compare("đăng nhập", "dang nhap", vi, CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreCase) == 0,
            ignoreNonSpace_ang_nhap = string.Compare("Ăng nhập", "ang nhap", vi, CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreCase) == 0,
            nfd = "Đăng nhập".Normalize(NormalizationForm.FormD).Length,
            upper = "đăng nhập".ToUpper(vi),
        },
    };
});

app.MapGet("/api/sqlite", () =>
{
    var db = Path.Combine(dataDir, "poc.db");
    using var c = Open(db);
    var sw = Stopwatch.StartNew();
    var journal = Scalar(c, "PRAGMA journal_mode=WAL;");
    Exec(c, "PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON;");
    var options = Rows(c, "PRAGMA compile_options;").Select(r => (string)r[0]!).ToArray();

    Exec(c, "DROP TABLE IF EXISTS docs; DROP TABLE IF EXISTS docs_tri;" +
            "CREATE VIRTUAL TABLE docs USING fts5(body, tokenize = 'unicode61 remove_diacritics 2');" +
            "CREATE VIRTUAL TABLE docs_tri USING fts5(body, tokenize = 'trigram remove_diacritics 1');");
    string[] corpus = ["Sửa lỗi đăng nhập bằng SSO", "Fix login bug on SSO callback", "Thêm trang cài đặt dự án", "Đồng bộ trạng thái Jira"];
    using (var tx = c.BeginTransaction())
    {
        foreach (var s in corpus)
        {
            Exec(c, "INSERT INTO docs(body) VALUES ($b); INSERT INTO docs_tri(body) VALUES ($b);", ("$b", s));
        }
        tx.Commit();
    }
    string[] queries = ["\"đăng nhập\"", "\"dang nhap\"", "\"dăng nhập\"", "login", "\"dong bo\"", "\"Đồng bộ\""];
    var fts = queries.ToDictionary(q => q, q => Rows(c, "SELECT body FROM docs WHERE docs MATCH $q", ("$q", q)).Select(r => r[0]).ToArray());
    var tri = queries.ToDictionary(q => q, q => Rows(c, "SELECT body FROM docs_tri WHERE docs_tri MATCH $q", ("$q", q)).Select(r => r[0]).ToArray());

    // Bulk insert throughput (single writer, one transaction).
    Exec(c, "DROP TABLE IF EXISTS bulk; CREATE TABLE bulk(id INTEGER PRIMARY KEY, payload TEXT NOT NULL);");
    var bulk = Stopwatch.StartNew();
    using (var tx = c.BeginTransaction())
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO bulk(payload) VALUES ($p)";
        var p = cmd.Parameters.Add("$p", SqliteType.Text);
        for (var i = 0; i < 10_000; i++) { p.Value = $"event-{i}-{Guid.NewGuid()}"; cmd.ExecuteNonQuery(); }
        tx.Commit();
    }
    bulk.Stop();

    return new
    {
        version = Scalar(c, "SELECT sqlite_version();"),
        journal,
        fts5 = options.Contains("ENABLE_FTS5"),
        loadExtensionCompiled = !options.Contains("OMIT_LOAD_EXTENSION"),
        compileOptions = options,
        ftsUnicode61 = fts,
        ftsTrigram = tri,
        bulkInsert10kMs = bulk.Elapsed.TotalMilliseconds,
        totalMs = sw.Elapsed.TotalMilliseconds,
    };
});

app.MapGet("/api/vec", () =>
{
    var sw = Stopwatch.StartNew();
    var (dllPath, extracted, extractMs) = ExtractVec(dataDir);
    using var c = Open(Path.Combine(dataDir, "poc.db"));

    c.EnableExtensions(true);
    var load = Stopwatch.StartNew();
    c.LoadExtension(dllPath);
    load.Stop();
    c.EnableExtensions(false); // re-disable: SQL-level load_extension() must not stay available

    string sqlLoadAfterDisable;
    try { Scalar(c, "SELECT load_extension('vec0');"); sqlLoadAfterDisable = "ALLOWED (bad)"; }
    catch (SqliteException e) { sqlLoadAfterDisable = "blocked: " + e.Message; }

    const int dims = 256, n = 5_000; // Model2Vec potion-multilingual-128m output dims = 256
    var rnd = new Random(42);
    Exec(c, $"DROP TABLE IF EXISTS vf; DROP TABLE IF EXISTS vi; CREATE VIRTUAL TABLE vf USING vec0(embedding float[{dims}]); CREATE VIRTUAL TABLE vi USING vec0(embedding int8[{dims}]);");
    var ins = Stopwatch.StartNew();
    using (var tx = c.BeginTransaction())
    {
        using var f = c.CreateCommand(); f.CommandText = "INSERT INTO vf(rowid, embedding) VALUES ($id, $v)";
        using var i8 = c.CreateCommand(); i8.CommandText = "INSERT INTO vi(rowid, embedding) VALUES ($id, vec_int8($v))";
        for (var id = 1; id <= n; id++)
        {
            var v = RandomVector(rnd, dims);
            f.Parameters.Clear(); f.Parameters.AddWithValue("$id", id); f.Parameters.AddWithValue("$v", ToBlob(v)); f.ExecuteNonQuery();
            i8.Parameters.Clear(); i8.Parameters.AddWithValue("$id", id); i8.Parameters.AddWithValue("$v", v.Select(x => (byte)(sbyte)Math.Clamp(MathF.Round(x * 127f), -127, 127)).ToArray()); i8.ExecuteNonQuery();
        }
        tx.Commit();
    }
    ins.Stop();

    var q = RandomVector(rnd, dims);
    var knnF = Stopwatch.StartNew();
    var topF = Rows(c, "SELECT rowid, distance FROM vf WHERE embedding MATCH $q AND k = 10 ORDER BY distance", ("$q", ToBlob(q)));
    knnF.Stop();
    var knnI = Stopwatch.StartNew();
    var topI = Rows(c, "SELECT rowid, distance FROM vi WHERE embedding MATCH vec_int8($q) AND k = 10 ORDER BY distance",
        ("$q", q.Select(x => (byte)(sbyte)Math.Clamp(MathF.Round(x * 127f), -127, 127)).ToArray()));
    knnI.Stop();
    var overlap = topF.Select(r => (long)r[0]!).Intersect(topI.Select(r => (long)r[0]!)).Count();

    // Other connections do not have the extension: vec0 must be loaded per connection.
    using var other = Open(Path.Combine(dataDir, "poc.db"));
    string otherConn;
    try { Scalar(other, "SELECT count(*) FROM vf"); otherConn = "works without load (unexpected)"; }
    catch (SqliteException e) { otherConn = "needs per-connection load: " + e.Message; }

    return new
    {
        dllPath, extracted, extractMs, sha256 = VecSha256,
        loadMs = load.Elapsed.TotalMilliseconds,
        vecVersion = Scalar(c, "SELECT vec_version();"),
        sqlLoadAfterDisable,
        vectors = n, dims,
        insertBothMs = ins.Elapsed.TotalMilliseconds,
        knnFloatMs = knnF.Elapsed.TotalMilliseconds,
        knnInt8Ms = knnI.Elapsed.TotalMilliseconds,
        top10OverlapFloatVsInt8 = overlap,
        otherConn,
        totalMs = sw.Elapsed.TotalMilliseconds,
    };
});

app.Lifetime.ApplicationStarted.Register(() =>
{
    var ms = (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds;
    Console.WriteLine($"READY {ms:F0} http://127.0.0.1:{port}/");
});
app.Run();

// ---------------------------------------------------------------------------------------------

static (string path, bool extracted, double ms) ExtractVec(string dataDir)
{
    var sw = Stopwatch.StartNew();
    var dir = Path.Combine(dataDir, "extensions", VecVersionDir);
    var path = Path.Combine(dir, "vec0.dll");
    if (File.Exists(path) && HashFile(path) == VecSha256) return (path, false, sw.Elapsed.TotalMilliseconds);

    Directory.CreateDirectory(dir);
    var tmp = path + "." + Environment.ProcessId + ".tmp";
    using (var src = Assembly.GetExecutingAssembly().GetManifestResourceStream("native/vec0.dll")
                     ?? throw new InvalidOperationException("vec0.dll resource missing"))
    using (var dst = File.Create(tmp)) src.CopyTo(dst);
    if (HashFile(tmp) != VecSha256) { File.Delete(tmp); throw new InvalidOperationException("vec0.dll hash mismatch"); }
    File.Move(tmp, path, overwrite: true);
    return (path, true, sw.Elapsed.TotalMilliseconds);
}

static string HashFile(string p) { using var s = File.OpenRead(p); return Convert.ToHexStringLower(SHA256.HashData(s)); }

static SqliteConnection Open(string db)
{
    var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString());
    c.Open();
    return c;
}

static void Exec(SqliteConnection c, string sql, params (string, object)[] ps)
{
    using var cmd = c.CreateCommand(); cmd.CommandText = sql;
    foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v);
    cmd.ExecuteNonQuery();
}

static object? Scalar(SqliteConnection c, string sql)
{
    using var cmd = c.CreateCommand(); cmd.CommandText = sql; return cmd.ExecuteScalar();
}

static List<object?[]> Rows(SqliteConnection c, string sql, params (string, object)[] ps)
{
    using var cmd = c.CreateCommand(); cmd.CommandText = sql;
    foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v);
    using var r = cmd.ExecuteReader();
    var list = new List<object?[]>();
    while (r.Read()) { var row = new object?[r.FieldCount]; r.GetValues(row!); list.Add(row); }
    return list;
}

static float[] RandomVector(Random rnd, int dims)
{
    var v = new float[dims]; double norm = 0;
    for (var i = 0; i < dims; i++) { v[i] = (float)(rnd.NextDouble() * 2 - 1); norm += v[i] * v[i]; }
    var inv = (float)(1 / Math.Sqrt(norm));
    for (var i = 0; i < dims; i++) v[i] *= inv;
    return v;
}

static byte[] ToBlob(float[] v) => MemoryMarshal.AsBytes(v.AsSpan()).ToArray();

static string? ArgValue(string[] a, string name) { var i = Array.IndexOf(a, name); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }

static bool AppContextSwitch(string name) => AppContext.TryGetSwitch(name, out var on) && on;

sealed class PocHub : Hub
{
    public string Echo(string text) => $"echo: {text} ({text.Length} chars)";
}

sealed class Ticker(IHubContext<PocHub> hub) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        long seq = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(ct))
            await hub.Clients.All.SendAsync("tick", new { seq = ++seq, at = DateTime.UtcNow.ToString("O") }, ct);
    }
}
