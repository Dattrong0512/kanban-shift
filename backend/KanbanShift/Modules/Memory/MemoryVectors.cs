using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Credentials;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Memory;

internal sealed record VectorProfile(string Provider, string? Endpoint, string Model);
internal sealed record VectorRequest(string Provider, string? Endpoint, string? Model, string? Key);

internal sealed class MemoryVectors(SqliteDatabase db, AppPaths paths, CredentialStore credentials, SecretRedactor redactor,
    ILogger<MemoryVectors> log) : IDisposable
{
    /// <summary>The same pins as in KanbanShift.csproj.</summary>
    private static readonly (string File, string Hash) Library = OperatingSystem.IsWindows()
        ? ("vec0.dll", "FCF98662A7AD9DCE394B96A88F91032047823831B951C76636787C312A6476E6")
        : RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? ("vec0.dylib", "193E480C50B59A55977D166F4AAF0E1BC8832D6963516E5950F39E4D2CE0B793")
            : ("vec0.dylib", "D39D33D16D302D57440D9A9CDBE3CC095E8324AA96B979B5171F545A6346996D");
    private const string SecretKind = "memory-embedding";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };
    private readonly string _folder = Path.Combine(paths.Models, PotionModel.Revision);
    private PotionModel? _model;
    private Timer? _idle;

    public void Dispose()
    {
        _idle?.Dispose();
        _gate.Dispose();
        _http.Dispose();
    }

    internal async Task<VectorProfile> ProfileAsync(string project, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.QuerySingleOrDefaultAsync<VectorProfile>(new CommandDefinition(
            "SELECT provider,endpoint,model FROM embedding_profiles WHERE project_id=@project", new { project }, cancellationToken: ct)).ConfigureAwait(false)
            ?? new VectorProfile("none", null, "");
    }

    internal async Task ConfigureAsync(string project, VectorRequest request, CancellationToken ct)
    {
        if (request.Provider is not ("none" or "local" or "openai"))
        {
            throw new ArgumentException("Unknown provider.");
        }

        var remote = request.Provider == "openai";
        if (remote && (!Uri.TryCreate(request.Endpoint, UriKind.Absolute, out var endpoint) || endpoint.UserInfo.Length != 0 ||
            endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 || !(endpoint.Scheme == "https" || endpoint.IsLoopback && endpoint.Scheme == "http")
            || string.IsNullOrWhiteSpace(request.Model)))
        {
            throw new ArgumentException("Use an HTTPS embeddings endpoint or local loopback endpoint and enter a model.");
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (request.Provider == "local")
            {
                await PotionModel.InstallAsync(_folder, ct).ConfigureAwait(false);
            }

            var url = remote ? request.Endpoint : null;
            var model = remote ? request.Model! : request.Provider == "local" ? PotionModel.Revision : "";
            var key = request.Key;
            if (remote && !string.IsNullOrWhiteSpace(key))
            {
                credentials.Write(SecretKind, KeyId(project, url!), key);
            }
            else if (remote)
            {
                credentials.Delete(SecretKind, KeyId(project, url!));
            }

            var previous = await ProfileAsync(project, ct).ConfigureAwait(false);
            await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition("""
                INSERT INTO embedding_profiles VALUES(@project,@Provider,@url,@model)
                ON CONFLICT(project_id) DO UPDATE SET provider=@Provider,endpoint=@url,model=@model
                """, new { project, request.Provider, url, model }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
            if (previous.Endpoint is { } old && old != url)
            {
                credentials.Delete(SecretKind, KeyId(project, old));
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string KeyId(string project, string url) =>
        project + "-" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(url)))[..16];

    private async Task<float[]> EncodeAsync(VectorProfile profile, string project, string input, CancellationToken ct)
    {
        if (profile.Provider == "local")
        {
            var model = _model ??= new PotionModel(_folder);
            _idle ??= new Timer(_ => _model = null);
            _idle.Change(TimeSpan.FromSeconds(60), Timeout.InfiniteTimeSpan);
            return model.Embed(input);
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(profile.Endpoint!));
        req.Content = JsonContent.Create(new { model = profile.Model, input = redactor.Redact(input) });
        if (credentials.Read(SecretKind, KeyId(project, profile.Endpoint!)) is { } key)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }

        using var response = await _http.SendAsync(req, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);
        var vector = result.GetProperty("data")[0].GetProperty("embedding").Deserialize<float[]>();
        return vector is { Length: > 0 and <= 8192 } && vector.All(float.IsFinite) ? vector : throw new InvalidDataException();
    }

    internal static void LoadExtension(SqliteConnection c, string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, Library.File);
        if (!File.Exists(path))
        {
            using var src = typeof(MemoryVectors).Assembly.GetManifestResourceStream("native/" + Library.File) ?? throw new InvalidDataException();
            using var output = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            src.CopyTo(output);
        }

        using var file = File.OpenRead(path);
        if (Convert.ToHexString(SHA256.HashData(file)) != Library.Hash)
        {
            throw new InvalidDataException("sqlite-vec digest mismatch.");
        }

        c.EnableExtensions(true);
        try
        {
            c.LoadExtension(path);
        }
        finally
        {
            c.EnableExtensions(false);
        }
    }

    internal async Task<List<MemoryItem>> FindAsync(string project, string query, CancellationToken ct)
    {
        var profile = await ProfileAsync(project, ct).ConfigureAwait(false);
        if (profile.Provider == "none")
        {
            return [];
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        try
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                profile = await ProfileAsync(project, token).ConfigureAwait(false);
                if (profile.Provider == "none")
                {
                    return [];
                }

                var model = profile.Provider + "|" + profile.Endpoint + "|" + profile.Model;
                await using var c = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = db.DatabasePath,
                    Pooling = false,
                    Mode = SqliteOpenMode.ReadOnly,
                }.ToString());
                await c.OpenAsync(token).ConfigureAwait(false);
                LoadExtension(c, Path.Combine(paths.Extensions, "sqlite-vec-0.1.9"));
                var needle = await EncodeAsync(profile, project, query[..Math.Min(2000, query.Length)], token).ConfigureAwait(false);
                var missing = await c.QueryAsync<(string Id, string Body, string Hash)>(new CommandDefinition("""
                    SELECT m.id,m.body,m.body_hash FROM memories m LEFT JOIN memory_vectors v ON v.memory_id=m.id
                    WHERE m.project_id=@project AND m.state='verified' AND
                      (v.memory_id IS NULL OR v.body_hash<>m.body_hash OR v.model<>@model) LIMIT 16
                    """, new { project, model }, cancellationToken: token)).ConfigureAwait(false);
                foreach (var item in missing)
                {
                    token.ThrowIfCancellationRequested();
                    var vector = await EncodeAsync(profile, project, item.Body, token).ConfigureAwait(false);
                    await db.WriteAsync((w, tx) => w.ExecuteAsync(new CommandDefinition("""
                        INSERT OR REPLACE INTO memory_vectors VALUES(@Id,@Hash,@model,@size,@data)
                        """, new { item.Id, item.Hash, model, size = vector.Length, data = Bytes(vector) }, tx, cancellationToken: token)), token).ConfigureAwait(false);
                }

                var rows = await c.QueryAsync<MemoryItem>(new CommandDefinition("""
                    SELECT m.id,m.body,m.kind,m.state,m.revision,m.updated_at AS UpdatedAt,
                        (SELECT json_group_array(json_object('ticketId',ticket_id,'version',ticket_version,'runId',run_id,
                          'revision',workflow_revision,'step',workflow_step,'evidence',evidence,'files',json(files))) FROM memory_sources WHERE memory_id=m.id) AS Sources
                    FROM memories m JOIN memory_vectors v ON v.memory_id=m.id AND m.body_hash=v.body_hash
                    WHERE m.project_id=@project AND m.state='verified' AND v.model=@model AND v.dimensions=@size
                    AND vec_distance_cosine(v.embedding,@data) < 0.68 ORDER BY vec_distance_cosine(v.embedding,@data) LIMIT 20
                    """, new { project, model, size = needle.Length, data = Bytes(needle) }, cancellationToken: token)).ConfigureAwait(false);
                return rows.ToList();
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
        {
            log.LogWarning("Vector lookup unavailable ({Type}). Using text search.", ex.GetType().Name);
            return [];
        }
    }

    private static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
