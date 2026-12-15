// PoC-AtlassianMCP — official C# MCP SDK → Atlassian Remote MCP (https://mcp.atlassian.com/v2/mcp)
// Usage:
//   dotnet run -- login                 # OAuth (DCR + PKCE, loopback redirect), read-only scopes, caches token (DPAPI)
//   dotnet run -- tools                 # list tools + annotations + input schemas → out/tools.json
//   dotnet run -- call <tool> '<json>'  # call one tool, prints result (redacted) + timing + rate-limit headers
//   dotnet run -- logout                # delete cached token
// Output dir: --out <dir> (default ./out)
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using PoC.ClaudeCode;

var cmd = args.Length > 0 ? args[0] : "tools";
var outDir = Path.GetFullPath(ArgValue(args, "--out") ?? "out");
Directory.CreateDirectory(outDir);
var cacheFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KanbanShift-poc", "atlassian-token.bin");

if (cmd == "logout")
{
    if (File.Exists(cacheFile)) File.Delete(cacheFile);
    Console.WriteLine("token cache deleted");
    return;
}

// Read-only scopes only: write/delete/manage scopes are never requested (D14).
string[] scopes =
[
    "read:me", "read:account", "offline_access",
    "read:jira:agent-interface", "search:jira:agent-interface",
    "read:confluence:agent-interface", "search:confluence:agent-interface",
];

var rate = new RateLimitRecorder();
using var http = new HttpClient(new RecordingHandler(rate) { InnerHandler = new HttpClientHandler() });
var port = FreePort();
var redirect = new Uri($"http://127.0.0.1:{port}/oauth/callback");
var sw = Stopwatch.StartNew();

var transport = new HttpClientTransport(new HttpClientTransportOptions
{
    Endpoint = new Uri("https://mcp.atlassian.com/v2/mcp"),
    Name = "atlassian",
    OAuth = new ClientOAuthOptions
    {
        RedirectUri = redirect,
        Scopes = scopes,
        DynamicClientRegistration = new DynamicClientRegistrationOptions { ClientName = "KanbanShift PoC" },
        AuthorizationCallbackHandler = (ctx, ct) => LoopbackAuthorize(ctx, port, ct),
        TokenCache = new DpapiTokenCache(cacheFile),
    },
}, http, loggerFactory: null);

await using var client = await McpClient.CreateAsync(transport);
var tConnect = sw.ElapsedMilliseconds;
Console.WriteLine($"connected in {tConnect} ms · server={client.ServerInfo.Name} {client.ServerInfo.Version} · protocol={client.NegotiatedProtocolVersion}");

switch (cmd)
{
    case "login":
        Console.WriteLine("login ok, token cached (DPAPI, current Windows user)");
        break;

    case "tools":
    {
        sw.Restart();
        var tools = await client.ListToolsAsync();
        var arr = new JsonArray();
        foreach (var t in tools)
        {
            var p = t.ProtocolTool;
            arr.Add(new JsonObject
            {
                ["name"] = p.Name,
                ["title"] = p.Title,
                ["description"] = Trim(p.Description, 400),
                ["readOnlyHint"] = p.Annotations?.ReadOnlyHint,
                ["destructiveHint"] = p.Annotations?.DestructiveHint,
                ["inputSchema"] = JsonNode.Parse(p.InputSchema.GetRawText()),
            });
        }
        var doc = new JsonObject
        {
            ["server"] = $"{client.ServerInfo.Name} {client.ServerInfo.Version}",
            ["protocol"] = client.NegotiatedProtocolVersion,
            ["scopes_requested"] = new JsonArray(scopes.Select(s => (JsonNode)s).ToArray()),
            ["connect_ms"] = tConnect,
            ["list_ms"] = sw.ElapsedMilliseconds,
            ["count"] = arr.Count,
            ["tools"] = arr,
            ["rate_limit_headers_seen"] = rate.Snapshot(),
        };
        File.WriteAllText(Path.Combine(outDir, "tools.json"), Redactor.Apply(doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
        foreach (var t in arr)
            Console.WriteLine($"- {t!["name"]}  ro={t["readOnlyHint"]?.ToString() ?? "?"}  destr={t["destructiveHint"]?.ToString() ?? "?"}");
        Console.WriteLine($"{arr.Count} tools · list {doc["list_ms"]} ms · saved tools.json");
        break;
    }

    case "call":
    {
        var name = args[1];
        var argJson = args.Length > 2 && !args[2].StartsWith("--") ? args[2] : "{}";
        var dict = JsonSerializer.Deserialize<Dictionary<string, object?>>(argJson) ?? new();
        sw.Restart();
        var res = await client.CallToolAsync(name, dict);
        var ms = sw.ElapsedMilliseconds;
        var text = string.Join("\n", res.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Select(c => c.Text));
        var structured = res.StructuredContent?.ToString();
        var rec = new JsonObject
        {
            ["tool"] = name, ["args"] = JsonNode.Parse(argJson), ["ms"] = ms, ["isError"] = res.IsError,
            ["text_length"] = text.Length,
            ["structured_length"] = structured?.Length,
            ["rate_limit_headers_seen"] = rate.Snapshot(),
        };
        var safeName = string.Concat(name.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_'));
        var stamp = DateTime.UtcNow.ToString("HHmmss");
        File.WriteAllText(Path.Combine(outDir, $"call-{safeName}-{stamp}.json"),
            Redactor.Apply(new JsonObject { ["meta"] = rec, ["text"] = text, ["structured"] = structured }.ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
        Console.WriteLine(Redactor.Apply(rec.ToJsonString()));
        Console.WriteLine(Redactor.Apply(Trim(structured ?? text, 6000) ?? ""));
        break;
    }
}

static async Task<AuthorizationResult> LoopbackAuthorize(AuthorizationCallbackContext ctx, int port, CancellationToken ct)
{
    using var listener = new HttpListener();
    listener.Prefixes.Add($"http://127.0.0.1:{port}/oauth/callback/");
    listener.Start();
    Console.WriteLine("Opening browser for Atlassian sign-in & consent…");
    Process.Start(new ProcessStartInfo(ctx.AuthorizationUri.ToString()) { UseShellExecute = true });
    var getCtx = listener.GetContextAsync();
    var done = await Task.WhenAny(getCtx, Task.Delay(TimeSpan.FromMinutes(5), ct));
    if (done != getCtx) throw new TimeoutException("No OAuth callback within 5 minutes");
    var http = await getCtx;
    var q = System.Web.HttpUtility.ParseQueryString(http.Request.Url!.Query);
    var html = q["error"] is { } err
        ? $"<h3>KanbanShift PoC: authorization failed ({WebUtility.HtmlEncode(err)})</h3>"
        : "<h3>KanbanShift PoC: authorization received. You can close this tab.</h3>";
    var bytes = Encoding.UTF8.GetBytes(html);
    http.Response.ContentType = "text/html; charset=utf-8";
    await http.Response.OutputStream.WriteAsync(bytes, ct);
    http.Response.Close();
    if (q["error"] is { } e) throw new InvalidOperationException($"OAuth error: {e} {q["error_description"]}");
    return new AuthorizationResult { Code = q["code"], State = q["state"], Iss = q["iss"] };
}

static int FreePort()
{
    var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
    l.Start();
    var p = ((IPEndPoint)l.LocalEndpoint).Port;
    l.Stop();
    return p;
}

static string? ArgValue(string[] a, string key)
{
    var i = Array.IndexOf(a, key);
    return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
}

static string? Trim(string? s, int n) => s is null ? null : s.Length <= n ? s : s[..n] + "…";

/// <summary>Token cache encrypted with DPAPI (CurrentUser) — stand-in for Windows Credential Manager in production.</summary>
internal sealed class DpapiTokenCache(string path) : ITokenCache
{
    public ValueTask StoreTokensAsync(TokenContainer tokens, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var json = JsonSerializer.SerializeToUtf8Bytes(tokens);
        File.WriteAllBytes(path, ProtectedData.Protect(json, null, DataProtectionScope.CurrentUser));
        return ValueTask.CompletedTask;
    }

    public ValueTask<TokenContainer?> GetTokensAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) return ValueTask.FromResult<TokenContainer?>(null);
        try
        {
            var json = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            return ValueTask.FromResult(JsonSerializer.Deserialize<TokenContainer>(json));
        }
        catch (CryptographicException) { return ValueTask.FromResult<TokenContainer?>(null); }
    }
}

/// <summary>Records status codes and rate-limit headers of every HTTP exchange with Atlassian.</summary>
internal sealed class RateLimitRecorder
{
    private readonly List<JsonObject> _seen = [];
    public void Add(HttpResponseMessage r)
    {
        var o = new JsonObject { ["status"] = (int)r.StatusCode, ["host"] = r.RequestMessage?.RequestUri?.Host };
        foreach (var h in r.Headers)
            if (h.Key.StartsWith("X-RateLimit", StringComparison.OrdinalIgnoreCase) || h.Key.Equals("Retry-After", StringComparison.OrdinalIgnoreCase)
                || h.Key.StartsWith("Mcp-", StringComparison.OrdinalIgnoreCase) && !h.Key.Equals("Mcp-Session-Id", StringComparison.OrdinalIgnoreCase))
                o[h.Key] = string.Join(",", h.Value);
        lock (_seen) _seen.Add(o);
    }
    public JsonArray Snapshot() { lock (_seen) return new JsonArray(_seen.Select(x => (JsonNode)x.DeepClone()).ToArray()); }
}

internal sealed class RecordingHandler(RateLimitRecorder rec) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var r = await base.SendAsync(request, ct);
        rec.Add(r);
        return r;
    }
}
