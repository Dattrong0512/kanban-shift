using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using KanbanShift.Infrastructure.Credentials;
using KanbanShift.Infrastructure.Redaction;
using ModelContextProtocol.Authentication;

namespace KanbanShift.Modules.IssueTracking;

/// <summary>
/// OAuth token set (access + refresh token and the DCR client id) kept in Windows Credential Manager (D5).
/// Token sets exceed one credential blob, so <see cref="CredentialStore"/> splits them into parts.
/// </summary>
internal sealed class CredentialTokenCache(CredentialStore store, SecretRedactor redactor, string connectionId) : ITokenCache
{
    public const string Kind = "jira-oauth";

    public ValueTask StoreTokensAsync(TokenContainer tokens, CancellationToken cancellationToken)
    {
        RegisterSecrets(tokens);
        store.Write(Kind, connectionId, JsonSerializer.Serialize(tokens));
        return ValueTask.CompletedTask;
    }

    public ValueTask<TokenContainer?> GetTokensAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(TryRead());

    public TokenContainer? TryRead()
    {
        var json = store.Read(Kind, connectionId);
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            var tokens = JsonSerializer.Deserialize<TokenContainer>(json);
            if (tokens is not null)
            {
                RegisterSecrets(tokens);
            }

            return tokens;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void RegisterSecrets(TokenContainer tokens) =>
        redactor.RegisterScope("jira-oauth:" + connectionId, tokens.AccessToken, tokens.RefreshToken, tokens.ClientSecret);
}

/// <summary>
/// One-shot loopback redirect listener for the OAuth authorization code (RFC 8252):
/// http://127.0.0.1:&lt;random port&gt;/oauth/callback, closed as soon as a code or an error arrives.
/// </summary>
internal sealed class LoopbackAuthorization : IDisposable
{
    private readonly HttpListener _listener;

    private LoopbackAuthorization(HttpListener listener, int port)
    {
        _listener = listener;
        RedirectUri = new Uri($"http://127.0.0.1:{port}/oauth/callback");
    }

    public Uri RedirectUri { get; }

    public static LoopbackAuthorization Start()
    {
        for (var attempt = 0; ; attempt++)
        {
            var port = FreePort();
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/oauth/callback/");
            try
            {
                listener.Start();
                return new LoopbackAuthorization(listener, port);
            }
            catch (HttpListenerException) when (attempt < 3)
            {
                listener.Close();
            }
        }
    }

    public async Task<AuthorizationResult?> WaitAsync(AuthorizationCallbackContext context, Action<Uri> openAuthorizePage, TimeSpan timeout,
        CancellationToken ct, Uri? returnOrigin = null)
    {
        var safeReturnOrigin = NormalizeReturnOrigin(returnOrigin);
        openAuthorizePage(context.AuthorizationUri);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        await using var stop = cts.Token.Register(() => _listener.Stop());
        while (true)
        {
            HttpListenerContext http;
            try
            {
                http = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
            {
                ct.ThrowIfCancellationRequested();
                throw new Contracts.JiraException("authorization_timeout", "No answer from the Atlassian sign-in page in time. Try again.");
            }

            var query = System.Web.HttpUtility.ParseQueryString(http.Request.Url?.Query ?? "");
            var code = query["code"];
            var error = query["error"];
            if (code is null && error is null)
            {
                http.Response.StatusCode = 404;
                http.Response.Close();
                continue;
            }

            await RespondAsync(http, error is null, safeReturnOrigin).ConfigureAwait(false);
            if (error is not null)
            {
                var detail = query["error_description"];
                throw new Contracts.JiraException("authorization_denied",
                    error == "access_denied" ? "Access was not granted in Atlassian." : $"Atlassian sign-in failed: {error} {detail}".Trim());
            }

            return new AuthorizationResult
            {
                Code = code,
                State = query["state"],
                Iss = query["iss"],
            };
        }
    }

    public void Dispose() => _listener.Close();

    /// <summary>
    /// Validates and strips a return origin strictly to <c>http://127.0.0.1[:port]/</c> so the OAuth callback
    /// can never redirect off-machine or leak query/path tokens (D12).
    /// </summary>
    internal static Uri? TryGetReturnOrigin(string? scheme, string? host)
    {
        if (!string.Equals(scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(host)
            || host.IndexOfAny(['@', '/', '\\', '?', '#']) >= 0)
        {
            return null;
        }

        return Uri.TryCreate($"{scheme}://{host}/", UriKind.Absolute, out var uri)
            ? NormalizeReturnOrigin(uri)
            : null;
    }

    internal static Uri? NormalizeReturnOrigin(Uri? origin)
    {
        if (origin is null
            || !origin.IsAbsoluteUri
            || !string.Equals(origin.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || origin.HostNameType != UriHostNameType.IPv4
            || !string.Equals(origin.Host, "127.0.0.1", StringComparison.Ordinal)
            || !string.IsNullOrEmpty(origin.UserInfo)
            || origin.Port is < 1 or > 65535)
        {
            return null;
        }

        return origin.IsDefaultPort
            ? new Uri("http://127.0.0.1/")
            : new Uri($"http://127.0.0.1:{origin.Port}/");
    }

    internal static string RenderCallbackHtml(bool ok, Uri? returnOrigin)
    {
        var safeOrigin = NormalizeReturnOrigin(returnOrigin);
        var returnUrl = safeOrigin?.AbsoluteUri;
        var encodedUrl = returnUrl is null ? null : WebUtility.HtmlEncode(returnUrl);
        var title = ok ? "Connected to Jira — KanbanShift" : "Could not connect to Jira — KanbanShift";
        var heading = ok ? "Connected to Jira" : "Could not connect to Jira";
        var message = ok
            ? returnUrl is not null
                ? "Connected to Jira — Returning to KanbanShift…"
                : "KanbanShift is connected to Jira. You can close this tab."
            : "KanbanShift could not connect to Jira. Return to KanbanShift for details.";
        var badgeClass = ok ? "icon ok" : "icon err";
        var iconSvg = ok
            ? "<svg viewBox=\"0 0 24 24\" width=\"24\" height=\"24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\" stroke-linecap=\"round\" stroke-linejoin=\"round\" aria-hidden=\"true\"><circle cx=\"12\" cy=\"12\" r=\"10\"/><path d=\"m9 12 2 2 4-4\"/></svg>"
            : "<svg viewBox=\"0 0 24 24\" width=\"24\" height=\"24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\" stroke-linecap=\"round\" stroke-linejoin=\"round\" aria-hidden=\"true\"><circle cx=\"12\" cy=\"12\" r=\"10\"/><path d=\"m15 9-6 6\"/><path d=\"m9 9 6 6\"/></svg>";

        var metaRefresh = encodedUrl is null
            ? ""
            : $"\n<meta http-equiv=\"refresh\" content=\"1;url={encodedUrl}\">";
        var actionHtml = encodedUrl is null
            ? ""
            : $"\n<a class=\"btn\" href=\"{encodedUrl}\">Return to KanbanShift</a>";
        var scriptHtml = returnUrl is null
            ? ""
            : $$"""

<script>
(function () {
  var returnUrl = {{JsonSerializer.Serialize(returnUrl).Replace("</", "<\\/", StringComparison.Ordinal)}};
  try {
    if (window.opener && !window.opener.closed) {
      window.opener.location.reload();
      window.opener.focus();
    }
  } catch (e) {}
  window.setTimeout(function () {
    window.location.replace(returnUrl);
  }, 800);
})();
</script>
""";

        return $$"""
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">{{metaRefresh}}
<title>{{WebUtility.HtmlEncode(title)}}</title>
<style>
:root{color-scheme:light dark;--bg:#F7F5EF;--card:#FFFFFF;--border:#E4E0D5;--fg:#1C1B18;--muted:#5F5C54;--primary:#4B4FC0;--primary-fg:#FFFFFF;--ok:#2A7044;--err:#B4382F}
@media (prefers-color-scheme:dark){
  :root{--bg:#1B1A17;--card:#292823;--border:#3A3832;--fg:#F2EFE6;--muted:#B3AEA2;--primary:#8E92F0;--primary-fg:#16152A;--ok:#7BC496;--err:#F08A80}
}
*{box-sizing:border-box}
body{margin:0;min-height:100vh;display:grid;place-items:center;padding:24px;background:var(--bg);color:var(--fg);font:14px/1.55 "IBM Plex Sans",system-ui,-apple-system,"Segoe UI",sans-serif}
.card{width:100%;max-width:420px;padding:28px;background:var(--card);border:1px solid var(--border);border-radius:12px;box-shadow:0 1px 2px rgba(28,27,24,.04)}
.brand{font-size:12px;font-weight:600;color:var(--muted);margin:0 0 16px}
.head{display:flex;align-items:center;gap:10px;margin:0 0 10px}
.icon{display:inline-flex;flex-shrink:0}
.icon.ok{color:var(--ok)}
.icon.err{color:var(--err)}
h1{margin:0;font:500 20px/1.3 "Source Serif 4",Georgia,serif;color:var(--fg)}
p{margin:0 0 20px;color:var(--muted)}
.btn{display:inline-flex;align-items:center;justify-content:center;height:36px;padding:0 16px;border-radius:9999px;background:var(--primary);color:var(--primary-fg);font-weight:500;text-decoration:none}
.btn:focus-visible{outline:2px solid var(--primary);outline-offset:2px}
</style>
</head>
<body>
<main class="card" role="status">
<p class="brand">KanbanShift</p>
<div class="head"><span class="{{badgeClass}}">{{iconSvg}}</span><h1>{{WebUtility.HtmlEncode(heading)}}</h1></div>
<p>{{WebUtility.HtmlEncode(message)}}</p>{{actionHtml}}
</main>{{scriptHtml}}
</body>
</html>
""";
    }

    private static async Task RespondAsync(HttpListenerContext http, bool ok, Uri? returnOrigin)
    {
        var html = RenderCallbackHtml(ok, returnOrigin);
        var bytes = Encoding.UTF8.GetBytes(html);
        http.Response.ContentType = "text/html; charset=utf-8";
        http.Response.Headers["Cache-Control"] = "no-store";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        http.Response.Headers["X-Frame-Options"] = "DENY";
        http.Response.ContentLength64 = bytes.Length;
        await http.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        http.Response.Close();
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}
