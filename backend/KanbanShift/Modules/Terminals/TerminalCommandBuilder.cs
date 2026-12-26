using System.Text.Json.Nodes;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.McpProxy.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Terminals.Contracts;

using KanbanShift.Infrastructure.MacOs;

namespace KanbanShift.Modules.Terminals;

internal sealed record TerminalCommandInput(
    string TerminalId,
    ResolvedProfile Profile,
    string? Model,
    string? Effort,
    TerminalPermissionMode PermissionMode,
    bool IsReadOnly,
    string? ResumeCliSessionId,
    AgentMcpAccess? McpAccess,
    string McpConfigDirectory);

internal sealed record TerminalCommandPlan(
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment,
    string? CliSessionId,
    string? McpConfigPath);

/// <summary>
/// Builds official provider CLI command lines and isolated environments for interactive ConPTY terminals (D4, D14, D33),
/// as well as allowlisted per-ticket Windows workspace shell launches (<c>pwsh.exe</c> or <c>powershell.exe -NoLogo</c>).
/// Arbitrary user-supplied executables or commands are never launched.
/// </summary>
internal static class TerminalCommandBuilder
{
    internal const string CodexMcpTokenEnvVar = "KANBANSHIFT_MCP_TOKEN";

    internal const string ShellUtf8InitCommand =
        "[Console]::InputEncoding = [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false); $OutputEncoding = [Console]::OutputEncoding";

    public static void ValidateOptions(
        ProviderKind provider,
        string? model,
        string? effort,
        TerminalPermissionMode permissionMode,
        bool isReadOnly,
        string? resumeCliSessionId)
    {
        if (provider is not (ProviderKind.ClaudeCode or ProviderKind.Codex))
        {
            throw new TerminalException("unsupported_provider", "Interactive terminals only support Claude Code and Codex.");
        }

        if (!string.IsNullOrWhiteSpace(model))
        {
            var trimmedModel = model.Trim();
            if (trimmedModel.Length > 128 || trimmedModel.StartsWith('-') || trimmedModel.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            {
                throw new TerminalException("invalid_model", "The requested model identifier is not valid.");
            }
        }

        if (!string.IsNullOrWhiteSpace(effort) && !EffortLevels.IsValid(effort.Trim()))
        {
            throw new TerminalException("invalid_effort", "Choose a reasoning effort the agent offers (for example low, medium or high).");
        }

        if (!string.IsNullOrWhiteSpace(resumeCliSessionId))
        {
            var trimmedId = resumeCliSessionId.Trim();
            if (trimmedId.Length > 128
                || trimmedId.StartsWith('-')
                || !trimmedId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            {
                throw new TerminalException("invalid_session_id", "The CLI session ID to resume is not valid.");
            }
        }

        if (provider == ProviderKind.Codex && !isReadOnly && permissionMode == TerminalPermissionMode.AcceptEdits)
        {
            throw new TerminalException("unsupported_permission_mode", "Codex terminals support Default, Full access, or Read only.");
        }
    }

    public static TerminalCommandPlan Build(TerminalCommandInput input)
    {
        var model = string.IsNullOrWhiteSpace(input.Model) ? null : input.Model.Trim();
        var effort = string.IsNullOrWhiteSpace(input.Effort) ? null : input.Effort.Trim();
        var resumeId = string.IsNullOrWhiteSpace(input.ResumeCliSessionId) ? null : input.ResumeCliSessionId.Trim();
        ValidateOptions(input.Profile.Kind, model, effort, input.PermissionMode, input.IsReadOnly, resumeId);

        return input.Profile.Kind == ProviderKind.ClaudeCode
            ? BuildClaude(input, model, effort, resumeId)
            : BuildCodex(input, model, effort, resumeId);
    }

    /// <summary>
    /// Builds a clean workspace shell launch plan (<c>pwsh.exe</c> on PATH preferred, falling back to Windows PowerShell
    /// with <c>-NoLogo</c> and UTF-8 console initialization so Vietnamese/Unicode output renders cleanly under ConPTY).
    /// Passes no MCP proxy tokens or KanbanShift secrets into the environment.
    /// </summary>
    public static TerminalCommandPlan BuildShell(string? pathVariable = null, string? systemRoot = null)
    {
        if (OperatingSystem.IsMacOS())
        {
            // A login shell, like in Terminal: it reads the user's PATH.
            return new TerminalCommandPlan(MacShell.UserShell(), ["-l"], new Dictionary<string, string> { ["PYTHONUTF8"] = "1" }, CliSessionId: null, McpConfigPath: null);
        }

        var executable = ResolveShellExecutable(pathVariable, systemRoot);
        var args = new List<string>
        {
            "-NoLogo",
            "-NoExit",
            "-Command",
            ShellUtf8InitCommand,
        };
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PYTHONUTF8"] = "1",
        };
        return new TerminalCommandPlan(executable, args, env, CliSessionId: null, McpConfigPath: null);
    }

    /// <summary>
    /// Resolves the allowlisted Windows workspace shell executable: <c>pwsh.exe</c> on <c>PATH</c> if present,
    /// otherwise <c>%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe</c>.
    /// </summary>
    internal static string ResolveShellExecutable(string? pathVariable = null, string? systemRoot = null)
    {
        var path = pathVariable ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var trimmedDir = dir.Trim().Trim('"').Trim();
            if (string.IsNullOrEmpty(trimmedDir) || !Path.IsPathFullyQualified(trimmedDir))
            {
                continue;
            }

            string fullDir;
            try
            {
                fullDir = Path.GetFullPath(trimmedDir);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            var candidate = Path.Combine(fullDir, "pwsh.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        var root = !string.IsNullOrWhiteSpace(systemRoot)
            ? systemRoot.Trim()
            : Environment.GetEnvironmentVariable("SystemRoot");
        if (string.IsNullOrWhiteSpace(root))
        {
            root = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        }

        var windowsPowerShell = Path.Combine(root, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        if (File.Exists(windowsPowerShell))
        {
            return windowsPowerShell;
        }

        throw new TerminalException("shell_unavailable", "Could not locate pwsh.exe or Windows PowerShell.");
    }

    private static TerminalCommandPlan BuildClaude(TerminalCommandInput input, string? model, string? effort, string? resumeId)
    {
        var cliSessionId = resumeId ?? Guid.NewGuid().ToString();
        var args = new List<string>();
        if (resumeId is not null)
        {
            args.AddRange(["--resume", cliSessionId]);
        }
        else
        {
            args.AddRange(["--session-id", cliSessionId]);
        }

        if (model is not null)
        {
            args.AddRange(["--model", model]);
        }

        if (effort is not null)
        {
            args.AddRange(["--effort", effort]);
        }

        var permissionMode = input.IsReadOnly || input.PermissionMode == TerminalPermissionMode.ReadOnly
            ? "plan"
            : input.PermissionMode switch
            {
                TerminalPermissionMode.AcceptEdits => "acceptEdits",
                TerminalPermissionMode.BypassPermissions or TerminalPermissionMode.FullAccess => "bypassPermissions",
                _ => "default",
            };
        args.AddRange(["--permission-mode", permissionMode]);

        string? mcpConfigPath = null;
        if (input.McpAccess is { } mcp)
        {
            // D14: bearer token lives in a user-only ACL file, never on the command line.
            var config = new JsonObject
            {
                ["mcpServers"] = new JsonObject
                {
                    ["kanbanshift"] = new JsonObject
                    {
                        ["type"] = "http",
                        ["url"] = mcp.Endpoint.ToString(),
                        ["headers"] = new JsonObject
                        {
                            ["Authorization"] = "Bearer " + mcp.BearerToken,
                        },
                    },
                },
            };
            mcpConfigPath = PrivateFile.Write(input.McpConfigDirectory, "claude-term-" + input.TerminalId, config.ToJsonString());
            args.AddRange([
                "--strict-mcp-config",
                "--mcp-config",
                mcpConfigPath,
                "--allowedTools",
                "mcp__kanbanshift__*",
            ]);
        }

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (input.Profile.AuthMode == ProfileAuthMode.ApiKey && !string.IsNullOrEmpty(input.Profile.ApiKey))
        {
            env["ANTHROPIC_API_KEY"] = input.Profile.ApiKey;
        }
        else if (input.Profile.SignInEnvironment?.TryGetValue(ProviderEnvironment.ClaudeLongLivedToken, out var token) == true)
        {
            // The CLI in a terminal reads the user's own settings itself, but it does not know this sign-in.
            env[ProviderEnvironment.ClaudeLongLivedToken] = token;
        }

        return new TerminalCommandPlan(input.Profile.ExecutablePath, args, env, cliSessionId, mcpConfigPath);
    }

    private static TerminalCommandPlan BuildCodex(TerminalCommandInput input, string? model, string? effort, string? resumeId)
    {
        var args = new List<string>();
        if (resumeId is not null)
        {
            args.AddRange(["resume", resumeId]);
        }

        if (model is not null)
        {
            args.AddRange(["--model", model]);
        }

        if (effort is not null)
        {
            args.AddRange(["-c", "model_reasoning_effort=" + effort]);
        }

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(input.Profile.CodexHome))
        {
            env["CODEX_HOME"] = input.Profile.CodexHome;
        }

        if (input.McpAccess is { } mcp)
        {
            // Verified against codex 0.175.0: bearer_token_env_var reads the secret exclusively from the PTY process environment.
            args.AddRange([
                "-c",
                "mcp_servers.kanbanshift.url=" + mcp.Endpoint,
                "-c",
                "mcp_servers.kanbanshift.bearer_token_env_var=" + CodexMcpTokenEnvVar,
            ]);
            env[CodexMcpTokenEnvVar] = mcp.BearerToken;
        }

        if (input.IsReadOnly || input.PermissionMode == TerminalPermissionMode.ReadOnly)
        {
            args.AddRange(["--sandbox", "read-only"]);
        }
        else if (input.PermissionMode is TerminalPermissionMode.FullAccess or TerminalPermissionMode.BypassPermissions)
        {
            args.Add("--dangerously-bypass-approvals-and-sandbox");
        }

        return new TerminalCommandPlan(input.Profile.ExecutablePath, args, env, resumeId, null);
    }
}
