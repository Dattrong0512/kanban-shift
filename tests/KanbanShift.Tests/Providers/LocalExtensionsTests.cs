using System.Text.Json;
using KanbanShift.Modules.Providers;

namespace KanbanShift.Tests;

public sealed class LocalExtensionsTests
{
    [Fact]
    public void Discovery_only_lists_names_and_sources_even_with_a_malformed_neighbor()
    {
        using var temp = new TempDir();
        var claude = Directory.CreateDirectory(Path.Combine(temp.Path, ".claude"));
        var codex = Directory.CreateDirectory(Path.Combine(temp.Path, ".codex"));
        var skill = claude.CreateSubdirectory("skills").CreateSubdirectory("review");
        File.WriteAllText(Path.Combine(skill.FullName, "SKILL.md"), "hidden-body");
        File.WriteAllText(Path.Combine(claude.FullName, "settings.json"), """{"hooks":{"Stop":[{"command":"hidden-body"}]},"enabledPlugins":{"sql":true}}""");
        File.WriteAllText(Path.Combine(claude.FullName, "settings.local.json"), "{");
        File.WriteAllText(Path.Combine(codex.FullName, "config.toml"), "[mcp_servers.demo]\ncommand='hidden-body'");

        var items = LocalExtensions.Scan(temp.Path, default);
        Assert.Equal(4, items.Count);
        Assert.Contains(items, item => item.Kind == "Hooks" && item.Name == "Stop");
        Assert.Contains(items, item => item.Kind == "Skills" && item.Name == "review");
        Assert.Contains(items, item => item.Kind == "Plugins" && item.Name == "sql");
        Assert.Contains(items, item => item.Kind == "MCP" && item.Name == "demo");
        Assert.DoesNotContain("hidden-body", JsonSerializer.Serialize(items), StringComparison.Ordinal);
    }
}
