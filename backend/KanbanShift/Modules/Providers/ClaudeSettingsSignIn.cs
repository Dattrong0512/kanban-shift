using System.Text.Json;
using KanbanShift.Infrastructure.Redaction;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Providers;

/// <summary>A sign-in that the user configured in their own Claude Code settings: a token, and the endpoint that it belongs to.</summary>
internal sealed record ClaudeSettingsSignIn(string Endpoint, IReadOnlyDictionary<string, string> Environment);

/// <summary>
/// D5: sessions do not load the user's Claude Code settings, because these also hold hooks, plugins and permission rules. The
/// CLI itself signs in with a token from these settings when there is one, so the same few variables are passed on here.
/// They are read when a CLI starts and are never stored or logged. Subscription tokens and API keys are not on the list.
/// </summary>
internal sealed class ClaudeSettingsReader(ProviderOptions options, SecretRedactor redactor, ILogger<ClaudeSettingsReader> log)
{
    private const string Token = "ANTHROPIC_AUTH_TOKEN";
    private const string BaseUrl = "ANTHROPIC_BASE_URL";
    private const long MaxFileBytes = 1024 * 1024;

    private static readonly string[] Passed =
    [
        Token,
        BaseUrl,
        "ANTHROPIC_MODEL",
        "ANTHROPIC_SMALL_FAST_MODEL",
        "ANTHROPIC_DEFAULT_OPUS_MODEL",
        "ANTHROPIC_DEFAULT_SONNET_MODEL",
        "ANTHROPIC_DEFAULT_HAIKU_MODEL",
        "API_TIMEOUT_MS",
    ];

    /// <summary>The configured sign-in, or null when the settings hold no token.</summary>
    public ClaudeSettingsSignIn? Read()
    {
        if (SignInPaths.ClaudeSettings(options) is not { } path)
        {
            return null;
        }

        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length > MaxFileBytes)
            {
                return null;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var json = JsonDocument.Parse(stream, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            return Parse(json.RootElement);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            log.LogWarning("Could not read the Claude Code settings: {Type}", ex.GetType().Name);
            return null;
        }
    }

    private ClaudeSettingsSignIn? Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("env", out var env) || env.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in Passed)
        {
            if (env.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
            {
                values[name] = value.GetString()!;
            }
        }

        if (!values.TryGetValue(Token, out var token))
        {
            return null;
        }

        redactor.RegisterScope("claude-settings", token);
        var endpoint = values.TryGetValue(BaseUrl, out var url) && Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "api.anthropic.com";
        return new ClaudeSettingsSignIn(endpoint, values);
    }
}
