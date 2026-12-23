using System.Text.RegularExpressions;

namespace KanbanShift.Tests;

/// <summary>
/// Guards the codebase and documentation against Vietnamese text outside the explicit, minimal allowlist:
/// - <c>backend/KanbanShift/Infrastructure/Text/VietFold.cs</c> (only the d-stroke folding map U+0110/U+0111)
/// - <c>tests/KanbanShift.Tests/Support/VietnameseSamples.cs</c> (consolidated C# Vietnamese feature test fixtures)
/// - <c>frontend/e2e/vietnameseSamples.mjs</c> (consolidated Playwright E2E Vietnamese search fixture)
/// All repository documentation is in English and checked by this suite.
/// </summary>
public sealed partial class EnglishOnlyCodeTest
{
    private const string VietFoldPath = "backend/KanbanShift/Infrastructure/Text/VietFold.cs";

    private static readonly string[] ScannedRoots =
    [
        "backend",
        "frontend/src",
        "frontend/e2e",
        "tests",
    ];

    private static readonly HashSet<string> SampleAllowlist = new(StringComparer.OrdinalIgnoreCase)
    {
        "tests/KanbanShift.Tests/Support/VietnameseSamples.cs",
        "frontend/e2e/vietnameseSamples.mjs",
    };

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        "bin",
        "obj",
        "node_modules",
        "dist",
        "wwwroot",
        "test-results",
    };

    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png",
        ".jpg",
        ".jpeg",
        ".gif",
        ".ico",
        ".webp",
        ".exe",
        ".dll",
        ".pdb",
        ".woff",
        ".woff2",
        ".ttf",
        ".otf",
        ".zip",
        ".pdf",
        ".db",
        ".sqlite",
        ".safetensors",
    };

    private static readonly string[] PublicDocs =
    [
        "AGENTS.md",
        "CLAUDE.md",
        "CHANGELOG.md",
        "CONTRIBUTING.md",
        "FEATURES.md",
        "README.md",
        "SECURITY.md",
        "THIRD_PARTY_NOTICES.md",
        ".github/pull_request_template.md",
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
    public void Code_and_tests_contain_no_vietnamese_diacritics_outside_allowlist()
    {
        var root = FindRepoRoot();
        Assert.True(File.Exists(Path.Combine(root, VietFoldPath)), $"Missing allowlisted file: {VietFoldPath}");
        foreach (var allowed in SampleAllowlist)
        {
            Assert.True(File.Exists(Path.Combine(root, allowed)), $"Missing allowlisted sample file: {allowed}");
        }

        var violations = new List<string>();
        foreach (var scanRoot in ScannedRoots)
        {
            var fullRoot = Path.Combine(root, scanRoot);
            Assert.True(Directory.Exists(fullRoot), $"Missing scanned directory: {scanRoot}");
            foreach (var file in EnumerateSourceFiles(fullRoot))
            {
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                var lines = File.ReadAllLines(file);
                violations.AddRange(FindViolations(relative, lines));
            }
        }

        if (violations.Count > 0)
        {
            var report = string.Join(Environment.NewLine, violations);
            Assert.Fail($"Vietnamese diacritics found outside the allowlist ({violations.Count} line(s)):{Environment.NewLine}{report}");
        }
    }

    [Fact]
    public void Public_documentation_contains_no_vietnamese_diacritics()
    {
        var root = FindRepoRoot();
        var violations = new List<string>();
        foreach (var relative in PublicDocs.Concat(DecisionDetailDocs(root)))
        {
            var fullPath = Path.Combine(root, relative);
            Assert.True(File.Exists(fullPath), $"Missing public doc: {relative}");
            var lines = File.ReadAllLines(fullPath);
            violations.AddRange(FindViolations(relative, lines));
        }

        if (violations.Count > 0)
        {
            var report = string.Join(Environment.NewLine, violations);
            Assert.Fail($"Vietnamese diacritics found in public documentation ({violations.Count} line(s)):{Environment.NewLine}{report}");
        }
    }

    [Fact]
    public void Scanner_reports_file_line_and_snippet_for_vietnamese_diacritics()
    {
        var lines = new[]
        {
            "var ok = \"English text\";",
            $"var bad = \"{VietnameseSamples.SignIn}\";",
        };

        var violation = Assert.Single(FindViolations("backend/KanbanShift/Example.cs", lines));
        Assert.StartsWith("backend/KanbanShift/Example.cs:2: ", violation, StringComparison.Ordinal);
        Assert.Contains(VietnameseSamples.SignIn, violation, StringComparison.Ordinal);

        Assert.Empty(FindViolations("tests/KanbanShift.Tests/Support/VietnameseSamples.cs", lines));
        Assert.Empty(FindViolations("frontend/e2e/vietnameseSamples.mjs", lines));
        Assert.Empty(FindViolations(VietFoldPath, ["private const char Lower = '\u0111';", "private const char Upper = '\u0110';"]));
        Assert.Single(FindViolations(VietFoldPath, lines));
    }

    private static List<string> FindViolations(string relativePath, string[] lines)
    {
        if (SampleAllowlist.Contains(relativePath))
        {
            return [];
        }

        var pattern = string.Equals(relativePath, VietFoldPath, StringComparison.OrdinalIgnoreCase)
            ? VietnameseDiacriticsExcludingDStrokeRegex()
            : VietnameseDiacriticsRegex();

        var violations = new List<string>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (pattern.IsMatch(lines[i]))
            {
                var snippet = lines[i].Trim();
                if (snippet.Length > 160)
                {
                    snippet = snippet[..160] + "...";
                }

                violations.Add($"{relativePath}:{i + 1}: {snippet}");
            }
        }

        return violations;
    }

    private static IEnumerable<string> EnumerateSourceFiles(string directory)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            if (Directory.Exists(entry))
            {
                var name = Path.GetFileName(entry);
                if (!SkippedDirectories.Contains(name))
                {
                    foreach (var nested in EnumerateSourceFiles(entry))
                    {
                        yield return nested;
                    }
                }

                continue;
            }

            if (!BinaryExtensions.Contains(Path.GetExtension(entry)))
            {
                yield return entry;
            }
        }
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

    // Matches Vietnamese diacritic letters (Latin Extended Additional U+1EA0-U+1EF9, d-stroke, breve, horn,
    // tilde vowels, Latin-1 accented vowels used in Vietnamese) and combining diacritical marks (U+0300-U+036F).
    [GeneratedRegex(@"[\u00C0-\u00C3\u00C8-\u00CA\u00CC-\u00CD\u00D2-\u00D5\u00D9-\u00DA\u00DD\u00E0-\u00E3\u00E8-\u00EA\u00EC-\u00ED\u00F2-\u00F5\u00F9-\u00FA\u00FD\u0102\u0103\u0110\u0111\u0128\u0129\u0168\u0169\u01A0\u01A1\u01AF\u01B0\u1EA0-\u1EF9\u0300-\u036F]")]
    private static partial Regex VietnameseDiacriticsRegex();

    // Same range minus U+0110/U+0111 (d-stroke), used strictly for VietFold.cs so only its d-stroke mapping is allowed.
    [GeneratedRegex(@"[\u00C0-\u00C3\u00C8-\u00CA\u00CC-\u00CD\u00D2-\u00D5\u00D9-\u00DA\u00DD\u00E0-\u00E3\u00E8-\u00EA\u00EC-\u00ED\u00F2-\u00F5\u00F9-\u00FA\u00FD\u0102\u0103\u0128\u0129\u0168\u0169\u01A0\u01A1\u01AF\u01B0\u1EA0-\u1EF9\u0300-\u036F]")]
    private static partial Regex VietnameseDiacriticsExcludingDStrokeRegex();
}
