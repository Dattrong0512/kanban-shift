using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Providers.Gemini;

/// <summary>
/// Antigravity CLI (<c>agy</c>), Google's other official way to run Gemini. It speaks the same Agent Client Protocol as Gemini CLI and
/// uses the sign-in of this computer, which it keeps in the system's credential store. Checked with 1.6.4:
/// in its default mode it asks before every command and edit, <c>permissions.deny</c> rules win over every mode, and after a
/// refusal by such a rule the model goes on, while a refusal by the host ends its turn.
/// </summary>
internal static class Antigravity
{
    public const string VerifiedVersion = "1.6.4";
    public const string Name = "Gemini (Antigravity CLI)";
    public const string LoginCommand = "agy login";

    /// <summary>The CLI asks for every action in this mode. The host answers by the approval level of the session (D15).</summary>
    public const string AskMode = "default";

    private const string SettingsFolder = "antigravity-cli";
    private static readonly string[] CustomizationFolders = [".agents", ".agent", "_agents", "_agent"];
    private static readonly string[] CodeFiles = ["hooks.json", "plugins.json", "mcp_config.json", "sidecars.json"];
    private static readonly string[] EffortNames = ["none", "low", "medium", "high", "xhigh", "max"];

    public static bool Is(string? executable) =>
        string.Equals(Path.GetFileNameWithoutExtension(executable), "agy", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The CLI runs hooks and plugins of the repository without asking, and has no switch against it. So it does not start where
    /// a repository brings any. Null when the workspace has none.
    /// </summary>
    public static string? RepositoryCode(string workspace)
    {
        for (var folder = new DirectoryInfo(workspace); folder is not null; folder = folder.Parent)
        {
            foreach (var name in CustomizationFolders)
            {
                var root = Path.Combine(folder.FullName, name);
                if (!Directory.Exists(root))
                {
                    continue;
                }

                if (CodeFiles.Select(f => Path.Combine(root, f)).FirstOrDefault(File.Exists) is { } file)
                {
                    return file;
                }

                var plugins = Path.Combine(root, "plugins");
                if (Directory.Exists(plugins))
                {
                    return plugins;
                }
            }

            if (Path.Exists(Path.Combine(folder.FullName, ".git")))
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>
    /// Read-only sessions cannot run commands, write or open addresses. In other sessions every command and edit is a question to the host,
    /// which refuses what D15 denies. The file has no list of denied commands: a rule for <c>git push</c> does not match
    /// <c>git push origin main</c>.
    /// </summary>
    public static JsonObject BuildSettings(AgentMode mode)
    {
        var deny = new JsonArray();
        var ask = new JsonArray();
        if (mode != AgentMode.Write)
        {
            foreach (var rule in (string[])["command(*)", "write_file(*)", "read_url(*)", "execute_url(*)"])
            {
                deny.Add(rule);
            }
        }
        else
        {
            // Without these the CLI writes in the temp folder of the computer without asking.
            ask.Add("command(*)");
            ask.Add("write_file(*)");
        }

        return new JsonObject
        {
            ["permissions"] = new JsonObject
            {
                ["deny"] = deny,
                ["ask"] = ask,
                ["allow"] = new JsonArray("mcp(kanbanshift/*)"),
            },
        };
    }

    /// <summary>
    /// The CLI reads its rules from its data folder, and sessions with different rules run at the same time. So each set of rules has
    /// a folder of its own. The user's own <c>~/.gemini</c> is never read or changed.
    /// </summary>
    public static string PrepareHome(string root, JsonObject settings)
    {
        var json = settings.ToJsonString();
        var home = Path.Combine(root, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..12]);
        var folder = Directory.CreateDirectory(Path.Combine(home, SettingsFolder)).FullName;
        var path = Path.Combine(folder, "settings.json");
        if (!File.Exists(path) || File.ReadAllText(path) != json)
        {
            File.WriteAllText(path, json);
        }

        return home;
    }

    public static List<string> BuildArguments(string home) =>
        ["acp", "--gemini-dir", home, "--disable-telemetry", "--include-default-customizations=false"];

    public static JsonObject? SessionMeta(string? systemPrompt) =>
        string.IsNullOrWhiteSpace(systemPrompt)
            ? null
            : new JsonObject
            {
                ["antigravity"] = new JsonObject
                {
                    ["systemPrompt"] = new JsonObject
                    {
                        ["append"] = systemPrompt,
                    },
                },
            };

    /// <summary>
    /// <c>agy models</c> prints one model per line: id, tab, name. The effort is the end of the id. Its Claude models are left out:
    /// they are a generation behind, and Claude Code offers the newest ones.
    /// </summary>
    public static (IReadOnlyList<ModelDto> Models, string? UnavailableReason) ParseModels(CommandOutput output)
    {
        if (output.TimedOut || output.ExitCode != 0)
        {
            return ([], "The model list needs a sign-in. Run `agy login`.");
        }

        var families = new List<(string Id, string Name, List<string> Efforts)>();
        foreach (var line in output.Stdout.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('\t', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || parts[0].Length == 0 || parts[0].StartsWith("claude-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var (id, effort) = SplitEffort(parts[0]);
            var name = effort is not null && parts[1].LastIndexOf(" (", StringComparison.Ordinal) is > 0 and var cut ? parts[1][..cut] : parts[1];
            var index = families.FindIndex(f => f.Id == id);
            if (index < 0)
            {
                families.Add((id, name, []));
                index = families.Count - 1;
            }

            if (effort is not null)
            {
                families[index].Efforts.Add(effort);
            }
        }

        if (families.Count == 0)
        {
            return ([], "The CLI returned no models.");
        }

        return (ProviderModelCatalog.Finish([.. families.Select((f, i) =>
        {
            string[] efforts = [.. EffortNames.Where(f.Efforts.Contains)];
            return new ModelDto(f.Id, f.Name, i == 0, efforts, efforts.Contains("high") ? "high" : efforts.LastOrDefault());
        })]), null);
    }

    private static (string Id, string? Effort) SplitEffort(string id)
    {
        var dash = id.LastIndexOf('-');
        return dash > 0 && EffortNames.Contains(id[(dash + 1)..], StringComparer.Ordinal) ? (id[..dash], id[(dash + 1)..]) : (id, null);
    }

    /// <summary>The path in a tool call can be written like <c>/C:/folder/file</c>.</summary>
    public static string NormalizePath(string path) =>
        path.Length > 3 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == ':' ? path[1..].Replace('/', '\\') : path;
}
