using System.Collections;

namespace KanbanShift.Infrastructure.Processes;

/// <summary>
/// D4: child environment is built from an ALLOWLIST. Provider keys (ANTHROPIC_*, OPENAI_*, CLAUDE_*…), proxies and
/// host-session variables never reach a child unless explicitly injected (PoC-Claude: env API keys silently win over OAuth).
/// </summary>
public static class ChildEnvironment
{
    public static readonly IReadOnlySet<string> Allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "SYSTEMROOT", "SystemDrive", "WINDIR", "COMSPEC", "PATHEXT", "PATH",
        "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "APPDATA", "LOCALAPPDATA", "PROGRAMDATA",
        "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "CommonProgramFiles", "CommonProgramFiles(x86)", "CommonProgramW6432",
        "TEMP", "TMP", "USERNAME", "USERDOMAIN", "COMPUTERNAME",
        "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE", "PROCESSOR_IDENTIFIER", "OS",
        "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_ARM64",
        // macOS
        "HOME", "USER", "LOGNAME", "SHELL", "TMPDIR", "LANG", "LC_ALL", "LC_CTYPE", "SSH_AUTH_SOCK",
    };

    public static Dictionary<string, string> Build(IReadOnlyDictionary<string, string>? inject = null)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry e in Environment.GetEnvironmentVariables())
        {
            var key = (string)e.Key;
            if (Allowed.Contains(key))
            {
                result[key] = (string?)e.Value ?? string.Empty;
            }
        }
        if (inject is not null)
        {
            foreach (var (k, v) in inject)
            {
                result[k] = v;
            }
        }

        return result;
    }
}
