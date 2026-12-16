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

    private void RegisterSecrets(TokenContainer tokens)
    {
        redactor.Register(tokens.AccessToken);
        redactor.Register(tokens.RefreshToken);
        redactor.Register(tokens.ClientSecret);
    }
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
        CancellationToken ct)
    {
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

            await RespondAsync(http, error is null).ConfigureAwait(false);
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

    private static async Task RespondAsync(HttpListenerContext http, bool ok)
    {
        var message = ok
            ? "KanbanShift is connected to Jira. You can close this tab."
            : "KanbanShift could not connect to Jira. Return to the app for details.";
        var html = $"<!doctype html><meta charset=\"utf-8\"><title>KanbanShift</title><p style=\"font:16px system-ui;margin:3rem\">{message}</p>";
        var bytes = Encoding.UTF8.GetBytes(html);
        http.Response.ContentType = "text/html; charset=utf-8";
        http.Response.Headers["Cache-Control"] = "no-store";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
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
