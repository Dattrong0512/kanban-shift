using System.Text.RegularExpressions;

namespace PoC.ClaudeCode;

/// <summary>Redacts machine/user specific and secret-looking values before transcripts hit disk.</summary>
internal static partial class Redactor
{
    private static readonly string Profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly string ProfileJson = Profile.Replace("\\", "\\\\");
    private static readonly string UserName = Environment.UserName;

    public static string Apply(string line)
    {
        var s = line.Replace(ProfileJson, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase)
                    .Replace(Profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        s = Email().Replace(s, "<email>");
        s = AnthropicKey().Replace(s, "<anthropic-key>");
        s = BearerLike().Replace(s, "$1<redacted>");
        // Session ids / UUIDs are kept: they are not secrets and are needed to read transcripts.
        if (UserName.Length >= 3) s = s.Replace(UserName, "<user>", StringComparison.OrdinalIgnoreCase);
        return s;
    }

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")]
    private static partial Regex Email();

    [GeneratedRegex(@"sk-ant-[A-Za-z0-9_\-]{8,}")]
    private static partial Regex AnthropicKey();

    [GeneratedRegex(@"(""(?:access_?token|refresh_?token|api_?key|authorization)""\s*:\s*"")[^""]+", RegexOptions.IgnoreCase)]
    private static partial Regex BearerLike();
}
