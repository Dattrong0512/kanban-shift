using System.Text.RegularExpressions;

namespace KanbanShift.Tests;

/// <summary>
/// Verifies that every relative Markdown link and embedded HTML image/source in README.md and public docs resolves
/// to an existing repository path, and that the README demo GIF stays within the 3 MB budget.
/// </summary>
public sealed partial class ReadmeLinksTest
{
    private const long MaxGifBytes = 3L * 1024 * 1024;

    private static readonly string[] PublicMarkdownFiles =
    [
        "README.md",
        "CONTRIBUTING.md",
        "FEATURES.md",
        "SECURITY.md",
        "docs/automation.md",
        "docs/cli-compatibility.md",
        "docs/decisions.md",
        "docs/ui-guidelines.md",
        "docs/release/INSTALL.md",
        "docs/release/checklist.md",
        "docs/release/performance.md",
        "docs/release/smoke-test.md",
        "packaging/npm/README.md",
    ];

    [Fact]
    public void Public_markdown_relative_links_and_media_resolve()
    {
        var root = FindRepoRoot();
        var broken = new List<string>();

        foreach (var relative in PublicMarkdownFiles)
        {
            var filePath = Path.Combine(root, relative);
            Assert.True(File.Exists(filePath), $"Missing markdown file: {relative}");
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

    [Fact]
    public void Readme_media_assets_are_referenced_and_gif_is_under_budget()
    {
        var root = FindRepoRoot();
        var readme = File.ReadAllText(Path.Combine(root, "README.md"));
        var mediaDir = Path.Combine(root, "docs", "media");

        Assert.True(Directory.Exists(mediaDir), "Expected docs/media directory to exist.");
        Assert.False(Directory.Exists(Path.Combine(root, "docs", "screenshots")), "Legacy docs/screenshots directory should be removed.");

        var mediaFiles = Directory.GetFiles(mediaDir);
        Assert.NotEmpty(mediaFiles);

        foreach (var file in mediaFiles)
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            Assert.Contains(rel, readme, StringComparison.Ordinal);
        }

        var gifPath = Path.Combine(mediaDir, "workflow.gif");
        Assert.True(File.Exists(gifPath), "Expected docs/media/workflow.gif to exist.");
        var gifLength = new FileInfo(gifPath).Length;
        Assert.True(gifLength <= MaxGifBytes, $"docs/media/workflow.gif is {gifLength} bytes, exceeding the {MaxGifBytes}-byte limit.");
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

        foreach (Match match in HtmlSrcRegex().Matches(markdown))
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

    [GeneratedRegex(@"(?:src|srcset)=""([^""]+)""")]
    private static partial Regex HtmlSrcRegex();
}
