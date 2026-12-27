using System.Runtime.InteropServices;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Providers;

/// <summary>Static facts per provider: names, verified versions (D20), login commands, isolated homes.</summary>
internal static class ProviderCatalog
{
    public const string ClaudeVerifiedVersion = "2.1.346";
    public const string CodexVerifiedVersion = "0.175.0";

    public static readonly ProviderKind[] All = [ProviderKind.ClaudeCode, ProviderKind.Codex];

    public static string DisplayName(ProviderKind kind) => kind switch
    {
        ProviderKind.ClaudeCode => "Claude Code",
        ProviderKind.Codex => "Codex",
        ProviderKind.GeminiCli => "Gemini CLI",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported provider."),
    };

    public static string VerifiedVersion(ProviderKind kind) => kind == ProviderKind.ClaudeCode ? ClaudeVerifiedVersion : CodexVerifiedVersion;

    /// <summary>The official package of each CLI; also the only name sent to the npm registry when checking for a newer version.</summary>
    public static string NpmPackage(ProviderKind kind) => kind switch
    {
        ProviderKind.ClaudeCode => "@anthropic-ai/claude-code",
        ProviderKind.Codex => "@openai/codex",
        ProviderKind.GeminiCli => "@google/gemini-cli",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported provider."),
    };

    public static string InstallHint(ProviderKind kind) => "npm install -g " + NpmPackage(kind);

    public static string Db(ProviderKind kind) => kind switch
    {
        ProviderKind.ClaudeCode => "claudeCode",
        ProviderKind.Codex => "codex",
        _ => throw new ProviderException("provider_blocked", "This CLI has no configurable profile."),
    };

    public static ProviderKind FromDb(string value) => value == "codex" ? ProviderKind.Codex : ProviderKind.ClaudeCode;

    /// <summary>PoC-Codex F6: Codex always runs with KanbanShift's own CODEX_HOME so user hooks, skills and MCP servers never leak in.</summary>
    public static string CodexHome(AppPaths paths, ProviderOptions? options = null) =>
        string.IsNullOrWhiteSpace(options?.CodexHomeOverride) ? Path.Combine(paths.Providers, "codex") : options.CodexHomeOverride;

    public static string LoginCommand(ProviderKind kind, AppPaths paths) =>
        kind == ProviderKind.ClaudeCode
            ? "claude auth login"
            : OperatingSystem.IsWindows()
                ? $"$env:CODEX_HOME=\"{CodexHome(paths)}\"; codex login"
                : $"CODEX_HOME=\"{CodexHome(paths)}\" codex login";

    public static bool TryParse(string value, out ProviderKind kind) => Enum.TryParse(value, ignoreCase: true, out kind) && All.Contains(kind);
}

/// <summary>Finds the user's own installed CLI (PoC-Claude F1, PoC-Codex F1): override → PATH → well-known locations.</summary>
internal static class ProviderLocator
{
    public static string? Find(ProviderKind kind, string? overridePath = null, ProviderOptions? options = null)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            return File.Exists(overridePath) ? Path.GetFullPath(overridePath) : null;
        }

        return kind switch
        {
            ProviderKind.ClaudeCode => FindClaude(options),
            ProviderKind.Codex => FindCodex(options),
            ProviderKind.GeminiCli => FindGemini(options),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported provider."),
        };
    }

    /// <summary>Antigravity CLI first: it already has the Google sign-in of this computer. Gemini CLI needs one of its own.</summary>
    private static string? FindGemini(ProviderOptions? options)
    {
        if (CommandProbe.Find("agy", options?.PathVariableOverride) is { } onPath)
        {
            return onPath;
        }

        if (options?.PathVariableOverride is null && OperatingSystem.IsWindows())
        {
            var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe");
            if (File.Exists(local))
            {
                return local;
            }
        }

        return CommandProbe.Find("gemini", options?.PathVariableOverride);
    }

    private static string? FindClaude(ProviderOptions? options)
    {
        var onPath = CommandProbe.Find("claude", options?.PathVariableOverride);
        if (onPath is not null)
        {
            return onPath;
        }

        var userProfile = options?.UserProfileOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            var local = Path.Combine(userProfile, ".local", "bin", OperatingSystem.IsWindows() ? "claude.exe" : "claude");
            if (File.Exists(local))
            {
                return local;
            }
        }

        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var roaming = options?.RoamingApplicationDataOverride;
        if (roaming is null && options?.PathVariableOverride is null)
        {
            roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        }

        return string.IsNullOrWhiteSpace(roaming) ? null : FindClaudeDesktop(roaming);
    }

    private static string? FindClaudeDesktop(string roaming)
    {
        // Claude Desktop installs its own native CLI under a version and a build directory.
        var root = new DirectoryInfo(Path.Combine(roaming, "Claude", "claude-code"));
        if (!root.Exists)
        {
            return null;
        }

        var enumeration = new EnumerationOptions { IgnoreInaccessible = true };
        try
        {
            return root.EnumerateDirectories("*", enumeration)
                .Select(dir => (Directory: dir, Version: Version.TryParse(dir.Name, out var version) ? version : null))
                .Where(entry => entry.Version is not null)
                .OrderByDescending(entry => entry.Version)
                .SelectMany(entry => entry.Directory.EnumerateDirectories("*", enumeration))
                .Select(build => Path.Combine(build.FullName, "claude.exe"))
                .FirstOrDefault(File.Exists);
        }
        catch (IOException)
        {
            // An update may replace the directory while it is being inspected. The next probe will retry.
            return null;
        }
    }

    /// <summary>The npm shim (codex.cmd) is resolved to the native codex.exe so no Node process sits in between.</summary>
    private static string? FindCodex(ProviderOptions? options)
    {
        var onPath = CommandProbe.Find("codex", options?.PathVariableOverride);
        if (onPath is null)
        {
            return null;
        }

        if (OperatingSystem.IsMacOS())
        {
            return NativeBehindLink(onPath) ?? onPath;
        }

        if (onPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return onPath;
        }

        return NativeBesideShim(Path.GetDirectoryName(onPath)!) ?? onPath;
    }

    internal static string? NativeBesideShim(string shimDirectory)
    {
        const string Vendor = @"vendor\x86_64-pc-windows-msvc\bin\codex.exe";
        string[] candidates =
        [
            Path.Combine(shimDirectory, @"node_modules\@openai\codex\node_modules\@openai\codex-win32-x64", Vendor),
            Path.Combine(shimDirectory, @"node_modules\@openai\codex-win32-x64", Vendor),
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>npm on macOS links the command to <c>@openai/codex/bin/codex.js</c>.</summary>
    internal static string? NativeBehindLink(string command)
    {
        if (File.ResolveLinkTarget(command, returnFinalTarget: true)?.FullName is not { } script || !script.EndsWith(".js", StringComparison.Ordinal))
        {
            return null;
        }

        var (package, target) = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? ("codex-darwin-arm64", "aarch64-apple-darwin")
            : ("codex-darwin-x64", "x86_64-apple-darwin");
        var codex = Path.GetDirectoryName(Path.GetDirectoryName(script))!;
        string[] candidates =
        [
            Path.Combine(codex, "node_modules", "@openai", package, "vendor", target, "bin", "codex"),
            Path.Combine(Path.GetDirectoryName(codex)!, package, "vendor", target, "bin", "codex"),
        ];
        return candidates.FirstOrDefault(File.Exists);
    }
}
