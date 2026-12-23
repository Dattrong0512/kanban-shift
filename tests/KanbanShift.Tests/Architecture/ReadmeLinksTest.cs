using System.Text.RegularExpressions;

namespace KanbanShift.Tests;

public sealed partial class ReadmeLinksTest
{
    private static readonly string[] PublicDocs =
    [
        "README.md",
        "CHANGELOG.md",
        "CONTRIBUTING.md",
        "FEATURES.md",
        "SECURITY.md",
        "docs/automation.md",
        "docs/cli-compatibility.md",
        "docs/decisions.md",
        "backend/AGENTS.md",
        "frontend/AGENTS.md",
        "docs/plans/README.md",
        "docs/guide.html",
        "docs/demo.html",
        "docs/jira.md",
        "docs/ui-guidelines.md",
        "docs/release/INSTALL.md",
        "docs/release/checklist.md",
        "docs/release/performance.md",
        "docs/release/smoke-test.md",
        "packaging/npm/README.md",
    ];

    [Fact]
    public void Public_documentation_links_resolve()
    {
        var root = FindRepoRoot();
        var broken = new List<string>();

        foreach (var relative in PublicDocs.Concat(DecisionDetailDocs(root)))
        {
            var filePath = Path.Combine(root, relative);
            Assert.True(File.Exists(filePath), $"Missing public document: {relative}");
            var directory = Path.GetDirectoryName(filePath)!;
            var content = File.ReadAllText(filePath);

            foreach (var target in ExtractRelativeTargets(content))
            {
                var resolved = Path.GetFullPath(Path.Combine(directory, target));
                if (!File.Exists(resolved) && !Directory.Exists(resolved))
                {
                    broken.Add($"{relative} -> {target}");
                }
            }
        }

        Assert.True(broken.Count == 0, $"Broken relative links:{Environment.NewLine}{string.Join(Environment.NewLine, broken)}");
    }

    private static IEnumerable<string> ExtractRelativeTargets(string markdown)
    {
        foreach (Match match in MarkdownLinkRegex().Matches(markdown))
        {
            var candidate = CleanTarget(match.Groups[1].Value);
            if (candidate is not null)
            {
                yield return candidate;
            }
        }

        foreach (Match match in HtmlLinkRegex().Matches(markdown))
        {
            var candidate = CleanTarget(match.Groups[1].Value);
            if (candidate is not null)
            {
                yield return candidate;
            }
        }
    }

    private static string? CleanTarget(string raw)
    {
        var value = raw.Trim();
        if (value.StartsWith('<') && value.EndsWith('>'))
        {
            value = value[1..^1].Trim();
        }

        var space = value.IndexOf(' ');
        if (space >= 0)
        {
            value = value[..space];
        }

        if (string.IsNullOrEmpty(value)
            || value.StartsWith('#')
            || value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var hash = value.IndexOf('#');
        if (hash >= 0)
        {
            value = value[..hash];
        }

        var query = value.IndexOf('?');
        if (query >= 0)
        {
            value = value[..query];
        }

        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static IEnumerable<string> DecisionDetailDocs(string root)
    {
        var directory = Path.Combine(root, "docs", "decisions");
        Assert.True(Directory.Exists(directory), "Missing docs/decisions directory");
        return Directory.EnumerateFiles(directory, "*.md")
            .Select(file => Path.GetRelativePath(root, file).Replace('\\', '/'))
            .Order(StringComparer.Ordinal);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "kanban-shift.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    [GeneratedRegex(@"!?\[[^\]]*\]\(([^)]+)\)")]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"(?:href|src|srcset)=""([^""]+)""")]
    private static partial Regex HtmlLinkRegex();
}
