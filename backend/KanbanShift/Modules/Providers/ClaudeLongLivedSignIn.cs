using System.Globalization;
using KanbanShift.Infrastructure.Credentials;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Providers;

internal sealed record LongLivedSignInRequest(string? Token);

/// <summary>
/// D5: the token that the user made with <c>claude setup-token</c> and pasted into the app. It lasts a year, while the account
/// sign-in can end earlier. It is kept in the credential store of the computer, with the time it was saved, and is never shown again.
/// </summary>
internal sealed class ClaudeLongLivedSignIn(CredentialStore credentials, SecretRedactor redactor, TimeProvider time)
{
    private const string Kind = "provider-token";
    private const string Id = "claude";
    private const string Prefix = "sk-ant-oat";
    private const int MaxLength = 1000;

    private readonly Lock _sync = new();
    private Saved? _saved;
    private bool _loaded;

    private sealed record Saved(DateTimeOffset At, string Token);

    public DateTimeOffset? SavedAt => Read()?.At;

    public IReadOnlyDictionary<string, string>? Environment => Read() is { } saved
        ? new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ProviderEnvironment.ClaudeLongLivedToken] = saved.Token,
        }
        : null;

    public void Save(string? input)
    {
        // A console breaks the long token over several lines, and the breaks are copied with it.
        var token = string.Concat((input ?? "").Where(c => !char.IsWhiteSpace(c)));
        if (!token.StartsWith(Prefix, StringComparison.Ordinal) || token.Length is < 40 or > MaxLength || !token.All(IsTokenCharacter))
        {
            throw new ProviderException("invalid_token", token.StartsWith("sk-ant-api", StringComparison.Ordinal)
                ? "This is an API key. Add it as a profile instead."
                : $"Paste the whole token that `claude setup-token` printed. It starts with `{Prefix}`.");
        }

        lock (_sync)
        {
            var saved = new Saved(DateTimeOffset.FromUnixTimeMilliseconds(time.GetUtcNow().ToUnixTimeMilliseconds()), token);
            redactor.RegisterScope(Kind, token);
            credentials.Write(Kind, Id, $"{saved.At.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)} {token}");
            _saved = saved;
            _loaded = true;
        }
    }

    public void Remove()
    {
        lock (_sync)
        {
            credentials.Delete(Kind, Id);
            _saved = null;
            _loaded = true;
        }
    }

    private Saved? Read()
    {
        lock (_sync)
        {
            if (!_loaded)
            {
                _saved = Parse(credentials.Read(Kind, Id));
                _loaded = true;
                if (_saved is not null)
                {
                    redactor.RegisterScope(Kind, _saved.Token);
                }
            }

            return _saved;
        }
    }

    private static Saved? Parse(string? stored) =>
        stored?.Split(' ') is [var at, var token] && long.TryParse(at, NumberStyles.None, CultureInfo.InvariantCulture, out var ms)
            ? new Saved(DateTimeOffset.FromUnixTimeMilliseconds(ms), token)
            : null;

    private static bool IsTokenCharacter(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_';
}
