using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KanbanShift.Modules.Git;

/// <summary>
/// Which files hold tests or decide which tests run (D35). Tests inside production files, such as Rust unit tests, cannot be told
/// apart by path and are not covered.
/// </summary>
internal static partial class TestFiles
{
    private static readonly HashSet<string> TestFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "test", "tests", "__tests__", "__snapshots__", "spec", "specs", "e2e", "cypress",
    };

    private static readonly HashSet<string> RunnerFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "conftest.py", "pytest.ini", "tox.ini", "xunit.runner.json", "testconfig.json", "phpunit.xml", "phpunit.xml.dist", "cypress.json", ".rspec",
    };

    private static readonly HashSet<string> NotTests = new(StringComparer.OrdinalIgnoreCase)
    {
        "package-lock.json", "packages.lock.json", "yarn.lock", "pnpm-lock.yaml", "poetry.lock", "uv.lock", ".gitignore",
    };

    private static readonly string[] PackageConfigKeys = ["jest", "vitest", "mocha", "ava", "nyc", "c8", "cypress", "playwright"];

    /// <summary>UnitTests, Shop.Tests, api-test: folders named after what they hold.</summary>
    [GeneratedRegex(@"(?:[._-][Tt]ests?|[a-z0-9]Tests?)\z")]
    private static partial Regex TestFolder();

    [GeneratedRegex(@"\.(?:test|spec|cy|e2e)\.|\.snap\z|\.feature\z|\Atest_[^/]*\.py\z|_test\.(?:py|go|rb|exs?|dart|c|cc|cpp)\z|_spec\.rb\z", RegexOptions.IgnoreCase)]
    private static partial Regex TestName();

    /// <summary>Case-sensitive, so Latest.cs and Contest.java are not tests.</summary>
    [GeneratedRegex(@"(?:(?:Test|Tests|TestCase|Spec|Specs)\.(?:cs|fs|vb|java|kt|scala|groovy|php|swift)|IT\.(?:java|kt))\z")]
    private static partial Regex TestClassName();

    [GeneratedRegex(@"\A(?:playwright|vitest|jest|karma|cypress|wdio|ava)\.(?:[\w.-]+\.)?(?:config|conf|setup|workspace)\.[cm]?[jt]sx?(?:on)?\z|\A\.mocharc(?:\.\w+)?\z|\.runsettings\z",
        RegexOptions.IgnoreCase)]
    private static partial Regex RunnerName();

    [GeneratedRegex(@"\Avite\.config\.[cm]?[jt]s\z", RegexOptions.IgnoreCase)]
    private static partial Regex ViteConfig();

    [GeneratedRegex(@"\btest\s*:")]
    private static partial Regex ViteTestSection();

    [GeneratedRegex("test|e2e|vitest|jest|playwright|cypress|mocha", RegexOptions.IgnoreCase)]
    private static partial Regex TestScript();

    public static bool IsTest(string path)
    {
        var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return false;
        }

        var name = parts[^1];
        if (NotTests.Contains(name) || name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return RunnerFiles.Contains(name)
               || RunnerName().IsMatch(name)
               || TestName().IsMatch(name)
               || TestClassName().IsMatch(name)
               || parts[..^1].Any(folder => TestFolders.Contains(folder) || TestFolder().IsMatch(folder));
    }

    /// <summary>Files that hold test settings next to unrelated ones: only a change of the test settings counts.</summary>
    public static bool MayHoldTestSettings(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        return name is "package.json" or "pyproject.toml" or "setup.cfg" || ViteConfig().IsMatch(name);
    }

    /// <summary>True when existing test settings differ. Content that cannot be read counts as different.</summary>
    public static bool TestSettingsChanged(string path, string? before, string? after)
    {
        if (before is null)
        {
            return true;
        }

        var name = path[(path.LastIndexOf('/') + 1)..];
        if (ViteConfig().IsMatch(name))
        {
            return ViteTestSection().IsMatch(before) || (after is not null && ViteTestSection().IsMatch(after));
        }

        return name == "package.json" ? PackageTestsChanged(before, after) : Sections(before) != Sections(after ?? "");
    }

    private static bool PackageTestsChanged(string before, string? after)
    {
        try
        {
            using var old = JsonDocument.Parse(before);
            if (after is null)
            {
                return Scripts(old.RootElement).Count > 0 || PackageConfigKeys.Any(key => Raw(old.RootElement, key) is not null);
            }

            using var current = JsonDocument.Parse(after);
            var scripts = Scripts(current.RootElement, all: true);
            return Scripts(old.RootElement).Any(s => scripts.GetValueOrDefault(s.Key) != s.Value)
                   || PackageConfigKeys.Any(key => Raw(old.RootElement, key) != Raw(current.RootElement, key));
        }
        catch (JsonException)
        {
            return true;
        }
    }

    private static Dictionary<string, string> Scripts(JsonElement root, bool all = false)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("scripts", out var scripts) || scripts.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        foreach (var script in scripts.EnumerateObject())
        {
            var command = script.Value.GetRawText();
            if (all || TestScript().IsMatch(script.Name) || TestScript().IsMatch(command))
            {
                result[script.Name] = command;
            }
        }

        return result;
    }

    private static string? Raw(JsonElement root, string key) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var value) ? JsonSerializer.Serialize(value) : null;

    /// <summary>The [tool.pytest…], [tool:pytest] and coverage sections of a TOML or INI file.</summary>
    private static string Sections(string text)
    {
        var result = new StringBuilder();
        var inside = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('['))
            {
                inside = line.Contains("pytest", StringComparison.OrdinalIgnoreCase) || line.Contains("coverage", StringComparison.OrdinalIgnoreCase);
            }

            if (inside && line.Length > 0)
            {
                result.Append(line).Append('\n');
            }
        }

        return result.ToString();
    }
}
