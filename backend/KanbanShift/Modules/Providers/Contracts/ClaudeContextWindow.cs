using System.Globalization;
using System.Text.RegularExpressions;

namespace KanbanShift.Modules.Providers.Contracts;

/// <summary>The context window of a Claude model, used until the CLI reports it itself.</summary>
public static partial class ClaudeContextWindow
{
    private const long Extended = 1_000_000;
    private const long Standard = 200_000;

    /// <summary>
    /// Fable, Opus 4.7, Sonnet 5, Haiku 5.5 and later run with 1M by default, and so do the aliases without a version
    /// (https://code.claude.com/docs/en/model-config#extended-context). Null for a name that is not a Claude model.
    /// </summary>
    public static long? Default(string? model)
    {
        var normalized = (model ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.Contains("[1m]", StringComparison.Ordinal) || normalized.EndsWith("-1m", StringComparison.Ordinal))
        {
            return Extended;
        }

        var match = ModelPattern().Match(normalized);
        if (!match.Success)
        {
            return null;
        }

        if (!match.Groups["major"].Success)
        {
            return Extended;
        }

        var major = int.Parse(match.Groups["major"].Value, CultureInfo.InvariantCulture);
        var minor = match.Groups["minor"].Success ? int.Parse(match.Groups["minor"].Value, CultureInfo.InvariantCulture) : 0;
        var native = match.Groups["family"].Value switch
        {
            "opus" => (4, 7),
            "sonnet" => (5, 0),
            "haiku" => (5, 5),
            _ => (0, 0),
        };
        return (major, minor).CompareTo(native) >= 0 ? Extended : Standard;
    }

    [GeneratedRegex(@"^(?:claude-)?(?<family>opus|sonnet|haiku|fable|mythos)(?:-(?<major>\d{1,2})(?:-(?<minor>\d{1,2})(?!\d))?(?:-\d{8})?)?$")]
    private static partial Regex ModelPattern();
}
