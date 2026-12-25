using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KanbanShift.Infrastructure.Security;

namespace KanbanShift.Modules.Workflow.TestRuns;

internal enum TestRunner
{
    /// <summary>Not a runner KanbanShift can add options to.</summary>
    Other,
    Playwright,
    DotnetTest,
}

/// <summary>What an approved command runs and how options can be added to it. <paramref name="Note"/> says why nothing is added.</summary>
internal sealed record TestCommandInfo(TestRunner Runner, string? Note = null)
{
    /// <summary>Goes between the approved text and the added options ("-- " for npm scripts).</summary>
    public string Separator { get; init; } = " ";

    /// <summary>Playwright: the config the command uses, or null when the project has none.</summary>
    public string? ConfigFile { get; init; }

    /// <summary>Playwright: the folder its relative paths belong to.</summary>
    public string ConfigDirectory { get; init; } = "";

    /// <summary>Playwright: the reporter option of the command itself, which replaces the reporters of the config.</summary>
    public string? Reporter { get; init; }
}

/// <summary>
/// Recognises the test runner in an approved command line. It only accepts forms where appended options reach the runner for sure;
/// everything else runs exactly as approved.
/// </summary>
internal static partial class TestCommandLine
{
    private const string UnclearNote = "KanbanShift cannot add test evidence to this form of the command, so it ran as it is.";
    private static readonly TestCommandInfo Unknown = new(TestRunner.Other);
    private static readonly string[] ConfigExtensions = [".ts", ".js", ".mts", ".mjs", ".cts", ".cjs"];

    /// <summary>These options change what runs or need the project's own output folder, so nothing may be added.</summary>
    private static readonly string[] PlaywrightModes =
        ["--ui", "--ui-host", "--ui-port", "--debug", "--list", "--last-failed", "--only-changed", "--help", "-h", "--version", "-V"];

    private static readonly string[] ProjectFiles = ["*.csproj", "*.fsproj", "*.vbproj", "Directory.*.props", "Directory.*.targets"];

    private static readonly string[] MtpMarkers =
        ["TestingPlatformDotnetTestSupport", "EnableMSTestRunner", "UseMicrosoftTestingPlatformRunner", "MSTest.Sdk", "\"TUnit"];

    public static TestCommandInfo Inspect(string command, string workspace, string directory)
    {
        var segments = Split(command);
        if (segments is null)
        {
            return LooksLikeTests(command) ? new TestCommandInfo(TestRunner.Other, UnclearNote) : Unknown;
        }

        var last = segments[^1];
        var info = IsDotnetTest(last) ? InspectDotnet(last, workspace, directory) : InspectNode(last, workspace, directory);
        if (info.Runner == TestRunner.Other)
        {
            return info;
        }

        // An earlier part that changes the folder, or runs tests as well, would make the report wrong or incomplete.
        return segments[..^1].Any(s => ChangesDirectory(s) || LooksLikeTests(string.Join(' ', s)))
            ? new TestCommandInfo(TestRunner.Other, UnclearNote)
            : info;
    }

    /// <summary>Splits on <c>&amp;&amp;</c> into words. Null when the line uses other shell features (pipes, redirects, escapes).</summary>
    internal static List<string[]>? Split(string line)
    {
        var segments = new List<string[]>();
        var words = new List<string>();
        var word = new StringBuilder();
        var inWord = false;
        var quoted = false;

        void EndWord()
        {
            if (inWord)
            {
                words.Add(word.ToString());
                word.Clear();
                inWord = false;
            }
        }

        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '"')
            {
                quoted = !quoted;
                inWord = true;
            }
            else if (quoted)
            {
                word.Append(ch);
            }
            else if (char.IsWhiteSpace(ch))
            {
                EndWord();
            }
            else if (ch == '&' && i + 1 < line.Length && line[i + 1] == '&')
            {
                EndWord();
                i++;
                if (words.Count == 0)
                {
                    return null;
                }

                segments.Add([.. words]);
                words.Clear();
            }
            else if ("&|<>^()".Contains(ch, StringComparison.Ordinal))
            {
                return null;
            }
            else
            {
                word.Append(ch);
                inWord = true;
            }
        }

        EndWord();
        if (quoted || words.Count == 0)
        {
            return null;
        }

        segments.Add([.. words]);
        return segments;
    }

    private static bool LooksLikeTests(string text) => TestWords().IsMatch(text);

    private static bool ChangesDirectory(string[] words) =>
        Name(words[0]) is "cd" or "chdir" or "pushd" or "popd" or "call" || (words.Length == 1 && words[0].EndsWith(':'));

    private static string Name(string word)
    {
        var name = word[(word.LastIndexOfAny(['\\', '/']) + 1)..].ToLowerInvariant();
        return name.EndsWith(".cmd", StringComparison.Ordinal) || name.EndsWith(".exe", StringComparison.Ordinal) ? name[..^4] : name;
    }

    private static TestCommandInfo InspectNode(string[] words, string workspace, string directory)
    {
        if (PlaywrightArguments(words) is { } direct)
        {
            return InspectPlaywright(direct, workspace, directory, " ");
        }

        // A package script: npm test, npm run e2e, pnpm e2e, yarn e2e. Options after its name go to the script's last command.
        var manager = Name(words[0]);
        if (manager is not ("npm" or "pnpm" or "yarn"))
        {
            return LooksLikeTests(string.Join(' ', words)) && words.Any(w => Name(w) == "playwright") ? new TestCommandInfo(TestRunner.Other, UnclearNote) : Unknown;
        }

        var rest = words.Skip(1).SkipWhile(w => w is "-s" or "--silent").ToList();
        if (rest.Count > 0 && rest[0] is "run" or "run-script")
        {
            rest = [.. rest.Skip(1).SkipWhile(w => w is "-s" or "--silent")];
        }
        else if (manager == "npm" && rest.Count > 0)
        {
            if (rest[0] is not ("test" or "t"))
            {
                return Unknown;
            }

            rest[0] = "test";
        }

        if (rest.Count == 0 || rest[0].StartsWith('-') || Script(directory, rest[0]) is not { } script)
        {
            return Unknown;
        }

        var segments = Split(script);
        if (segments is null || PlaywrightArguments(segments[^1]) is not { } own)
        {
            return PlaywrightTest().IsMatch(script) ? new TestCommandInfo(TestRunner.Other, UnclearNote) : Unknown;
        }

        if (segments[..^1].Any(s => ChangesDirectory(s) || LooksLikeTests(string.Join(' ', s))))
        {
            return new TestCommandInfo(TestRunner.Other, UnclearNote);
        }

        var added = rest.Skip(1).ToList();
        var dashes = added.IndexOf("--");
        if (manager == "npm")
        {
            // Without "--" npm keeps the options for itself.
            if (added.Count > 0 && dashes != 0)
            {
                return new TestCommandInfo(TestRunner.Other, UnclearNote);
            }

            return InspectPlaywright([.. own, .. added.Skip(1)], workspace, directory, dashes == 0 ? " " : " -- ");
        }

        return dashes >= 0
            ? new TestCommandInfo(TestRunner.Other, UnclearNote)
            : InspectPlaywright([.. own, .. added], workspace, directory, " ");
    }

    /// <summary>The words after "playwright test", or null when this is not a direct Playwright Test call.</summary>
    private static List<string>? PlaywrightArguments(string[] words)
    {
        var i = 0;
        if (Name(words[0]) is "cross-env" or "cross-env-shell")
        {
            for (i = 1; i < words.Length && Assignment().IsMatch(words[i]); i++)
            {
            }
        }

        if (i < words.Length && Name(words[i]) == "npx")
        {
            for (i++; i < words.Length && words[i] is "--no-install" or "--no" or "--yes" or "-y" or "--"; i++)
            {
            }
        }
        else if (i < words.Length && Name(words[i]) is "pnpm" or "yarn")
        {
            i++;
            if (i < words.Length && words[i] is "exec" or "run")
            {
                i++;
            }
        }

        return i + 1 < words.Length && Name(words[i]) == "playwright" && words[i + 1] == "test" ? [.. words.Skip(i + 2)] : null;
    }

    private static string? Script(string directory, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "package.json")));
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("scripts", out var scripts) && scripts.ValueKind == JsonValueKind.Object
                && scripts.TryGetProperty(name, out var script) && script.ValueKind == JsonValueKind.String
                ? script.GetString()
                : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static TestCommandInfo InspectPlaywright(List<string> arguments, string workspace, string directory, string separator)
    {
        var unclear = new TestCommandInfo(TestRunner.Other, UnclearNote);
        string? config = null;
        string? reporter = null;
        for (var i = 0; i < arguments.Count; i++)
        {
            var (name, value) = arguments[i].Split('=', 2) is [var n, var v] ? (n, v) : (arguments[i], (string?)null);
            if (name == "--")
            {
                return unclear;
            }

            if (PlaywrightModes.Contains(name))
            {
                return new TestCommandInfo(TestRunner.Other, $"The option {name} does not work together with test evidence, so the command ran as it is.");
            }

            if (name is "-c" or "--config" or "--reporter")
            {
                value ??= i + 1 < arguments.Count ? arguments[++i] : null;
                if (string.IsNullOrEmpty(value) || value.Contains('%', StringComparison.Ordinal))
                {
                    return unclear;
                }

                if (name == "--reporter")
                {
                    reporter = value;
                }
                else
                {
                    config = value;
                }
            }
        }

        if (reporter is not null && !SimpleReporter().IsMatch(reporter))
        {
            return unclear;
        }

        if (!PathContainment.TryResolveInsideRoot(workspace, Path.Combine(directory, config ?? "."), out var target))
        {
            return unclear;
        }

        if (Directory.Exists(target))
        {
            var folder = target;
            target = ConfigExtensions.Select(e => Path.Combine(folder, "playwright.config" + e)).FirstOrDefault(File.Exists);
            if (target is null)
            {
                return new TestCommandInfo(TestRunner.Playwright)
                {
                    Separator = separator,
                    ConfigDirectory = folder,
                    Reporter = reporter,
                };
            }
        }

        if (!PathContainment.TryResolveInsideRoot(workspace, target, out target, allowRoot: false) || !File.Exists(target))
        {
            return unclear;
        }

        try
        {
            // Component tests look for their own files next to the config, so a config in another folder does not work.
            if (File.ReadAllText(target).Contains("experimental-ct", StringComparison.Ordinal))
            {
                return new TestCommandInfo(TestRunner.Other, "Playwright component tests run without evidence: their config cannot be extended from outside.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return unclear;
        }

        return new TestCommandInfo(TestRunner.Playwright)
        {
            Separator = separator,
            ConfigFile = target,
            ConfigDirectory = Path.GetDirectoryName(target)!,
            Reporter = reporter,
        };
    }

    private static bool IsDotnetTest(string[] words) => words.Length > 1 && Name(words[0]) == "dotnet" && words[1] == "test";

    private static TestCommandInfo InspectDotnet(string[] words, string workspace, string directory)
    {
        if (words.Any(w => w is "--" or "-l" or "-t" or "--list-tests" or "--help" or "-h" or "-?"
                || w.StartsWith("-l:", StringComparison.Ordinal)
                || w.StartsWith("--logger", StringComparison.Ordinal)
                || w.StartsWith("--results-directory", StringComparison.Ordinal)))
        {
            return new TestCommandInfo(TestRunner.Other, "The command has its own logger or run options. Set a report file on it to see single tests.");
        }

        return UsesTestingPlatform(words, workspace, directory)
            ? new TestCommandInfo(TestRunner.Other,
                "These tests use Microsoft.Testing.Platform, which has no built-in TRX logger. Add a report option to the command and set its report file to see single tests.")
            : new TestCommandInfo(TestRunner.DotnetTest);
    }

    /// <summary>With that runner, dotnet test refuses the TRX logger options. When in doubt the answer is yes.</summary>
    private static bool UsesTestingPlatform(string[] words, string workspace, string directory)
    {
        if (words.Any(w => w.StartsWith("--solution", StringComparison.Ordinal) || w.StartsWith("--project", StringComparison.Ordinal)
                || w.StartsWith("--test-modules", StringComparison.Ordinal)))
        {
            return true;
        }

        try
        {
            for (var folder = directory; folder is not null; folder = Path.GetDirectoryName(folder))
            {
                var file = Path.Combine(folder, "global.json");
                if (File.Exists(file))
                {
                    if (File.ReadAllText(file).Contains("Microsoft.Testing.Platform", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    break;
                }
            }

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                MaxRecursionDepth = 8,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System,
            };
            var seen = 0;
            foreach (var file in ProjectFiles
                         .SelectMany(pattern => Directory.EnumerateFiles(workspace, pattern, options))
                         .Where(f => !f.Split(Path.DirectorySeparatorChar).Contains("node_modules", StringComparer.OrdinalIgnoreCase)))
            {
                if (++seen > 1_000 || MtpMarkers.Any(File.ReadAllText(file).Contains))
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    [GeneratedRegex(@"\bplaywright(\.cmd)?""?\s+test\b|\bdotnet(\.exe)?""?\s+test\b", RegexOptions.IgnoreCase)]
    private static partial Regex TestWords();

    [GeneratedRegex(@"\bplaywright(\.cmd)?""?\s+test\b", RegexOptions.IgnoreCase)]
    private static partial Regex PlaywrightTest();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*=")]
    private static partial Regex Assignment();

    [GeneratedRegex(@"^[\w./\\@:,-]+$")]
    private static partial Regex SimpleReporter();
}
