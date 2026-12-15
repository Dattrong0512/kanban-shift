using System.Collections;

namespace PoC.ClaudeCode;

/// <summary>
/// Builds the child-process environment from an ALLOWLIST instead of removing known-bad
/// variables. Anything not listed (ANTHROPIC_*, OPENAI_*, CLAUDE_CODE_*, CLAUDECODE, proxies,
/// host-session tokens…) never reaches the agent unless injected explicitly.
/// </summary>
internal static class CleanEnvironment
{
    private static readonly string[] Allowed =
    [
        "SYSTEMROOT", "SystemDrive", "WINDIR", "COMSPEC", "PATHEXT", "PATH",
        "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "APPDATA", "LOCALAPPDATA", "PROGRAMDATA",
        "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "CommonProgramFiles",
        "TEMP", "TMP", "USERNAME", "USERDOMAIN", "COMPUTERNAME",
        "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE", "OS",
    ];

    public static Dictionary<string, string> Build(IReadOnlyDictionary<string, string>? inject = null)
    {
        var source = Environment.GetEnvironmentVariables();
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry e in source)
        {
            var key = (string)e.Key;
            if (Allowed.Contains(key, StringComparer.OrdinalIgnoreCase))
                result[key] = (string?)e.Value ?? "";
        }
        if (inject is not null)
            foreach (var (k, v) in inject) result[k] = v;
        return result;
    }

    /// <summary>Names of variables present in the parent that were dropped (for the report).</summary>
    public static IEnumerable<string> DroppedSensitiveNames()
    {
        foreach (DictionaryEntry e in Environment.GetEnvironmentVariables())
        {
            var key = (string)e.Key;
            if (key.StartsWith("ANTHROPIC", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("OPENAI", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("CODEX", StringComparison.OrdinalIgnoreCase))
                yield return key;
        }
    }
}
