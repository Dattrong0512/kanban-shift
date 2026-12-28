using System.Text.Json;
using System.Text.RegularExpressions;

namespace KanbanShift.Modules.Providers;

/// <summary>Best-effort metadata only. Never start an MCP server, load a plugin or return command lines or credentials.</summary>
internal static partial class LocalExtensions
{
    internal sealed record Item(string Provider, string Kind, string Name, string Source);

    [GeneratedRegex(@"^\s*\[(mcp_servers|plugins)\.([^\]]+)\]\s*(?:#.*)?$")]
    private static partial Regex Section();

    internal static IReadOnlyList<Item> Scan(string root, CancellationToken ct)
    {
        var items = new HashSet<Item>();
        foreach (var (provider, folder) in new[] { ("Claude", ".claude"), ("Codex", ".codex"), ("Gemini", ".gemini"), ("Shared", ".agents") })
        {
            ct.ThrowIfCancellationRequested();
            var directory = Path.Combine(root, folder);
            if (provider == "Claude")
            {
                ReadConfig(provider, root, ".mcp.json", items);
                ReadConfig(provider, root, ".claude.json", items);
            }

            if (!SafeDirectory(directory))
            {
                continue;
            }

            foreach (var name in provider == "Codex" ? new[] { "config.toml", "hooks.json" } : new[] { "settings.json", "settings.local.json" })
            {
                ReadConfig(provider, root, folder + "/" + name, items);
            }

            if (provider == "Claude" && SafeDirectory(Path.Combine(directory, "plugins")))
            {
                ReadConfig(provider, root, folder + "/plugins/installed_plugins.json", items);
            }

            var skills = Path.Combine(directory, "skills");
            if (!SafeDirectory(skills))
            {
                continue;
            }

            try
            {
                foreach (var dir in Directory.EnumerateDirectories(skills).Take(256))
                {
                    ct.ThrowIfCancellationRequested();
                    if (SafeDirectory(dir) && File.Exists(Path.Combine(dir, "SKILL.md")))
                    {
                        var name = Path.GetFileName(dir);
                        items.Add(new(provider, "Skills", name, $"{folder}/skills/{name}/SKILL.md"));
                    }
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                // An unreadable skill directory does not hide other engines.
            }
        }

        return [.. items.OrderBy(x => x.Kind).ThenBy(x => x.Name)];
    }

    private static bool SafeDirectory(string path) => Directory.Exists(path) && (new DirectoryInfo(path).Attributes & FileAttributes.ReparsePoint) == 0;

    private static void ReadConfig(string provider, string root, string relative, HashSet<Item> items)
    {
        var file = new FileInfo(Path.Combine(root, relative));
        try
        {
            if (!file.Exists || file.Length > 512 * 1024 || (file.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return;
            }

            using var stream = file.OpenRead();
            var bytes = new byte[file.Length];
            stream.ReadExactly(bytes);
            if (relative.EndsWith(".toml", StringComparison.Ordinal))
            {
                foreach (var line in System.Text.Encoding.UTF8.GetString(bytes).Split('\n'))
                {
                    var match = Section().Match(line);
                    if (match.Success && items.Count < 1024)
                    {
                        items.Add(new(provider, match.Groups[1].Value == "plugins" ? "Plugins" : "MCP", match.Groups[2].Value.Trim('"'), relative));
                    }
                }

                return;
            }

            using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (json.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var (key, kind) in new[] { ("mcpServers", "MCP"), ("hooks", "Hooks"), ("enabledPlugins", "Plugins"), ("plugins", "Plugins") })
            {
                if (json.RootElement.TryGetProperty(key, out var section) && section.ValueKind == JsonValueKind.Object)
                {
                    foreach (var entry in section.EnumerateObject().Take(256))
                    {
                        if (entry.Name.Length <= 160 && items.Count < 1024)
                        {
                            items.Add(new(provider, kind, entry.Name, relative));
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Ignore partial writes and inaccessible files. Never expose parser errors containing raw configuration.
        }
    }
}
