using System.Text.RegularExpressions;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow.TestRuns;

/// <summary>Causes that the text of a failure proves without an agent (D35). Everything else is left to the agent or the user.</summary>
internal static partial class TestFailureRules
{
    private const string RunAgain = " Then run the tests again.";

    [GeneratedRegex(@"\x1B\[[0-9;?]*[A-Za-z]")]
    private static partial Regex Ansi();

    [GeneratedRegex(@"Executable doesn't exist at|npx playwright install|playwright\.ps1 install|just installed or updated\.", RegexOptions.IgnoreCase)]
    private static partial Regex PlaywrightBrowser();

    [GeneratedRegex(@"Could not find (?:Chrome|Chromium|Firefox|browser)\b|cannot find Chrome binary|Cypress binary is missing|No usable browser", RegexOptions.IgnoreCase)]
    private static partial Regex OtherBrowser();

    /// <summary>The whole line, because the port may stand before or after the message.</summary>
    [GeneratedRegex(@"^.*(?:EADDRINUSE|address already in use|Only one usage of each socket address|port \d+ is (?:already )?in use|https?://\S+ is already used).*$",
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex PortInUse();

    [GeneratedRegex(@"(?::|port )(?<port>\d{2,5})\b", RegexOptions.IgnoreCase)]
    private static partial Regex Port();

    [GeneratedRegex(@"'(?<name>[^'\r\n]{1,80})' is not recognized as an internal or external command|(?<name>[\w.-]{1,80}): (?:command )?not found\s*$", RegexOptions.Multiline)]
    private static partial Regex MissingCommand();

    [GeneratedRegex(@"npm (?:ERR!|error) Missing script: ""?(?<name>[^""\r\n]{1,80})", RegexOptions.IgnoreCase)]
    private static partial Regex MissingScript();

    [GeneratedRegex(@"No \.NET SDKs were found|compatible \.NET SDK was not found|You must install (?:or update )?\.NET", RegexOptions.IgnoreCase)]
    private static partial Regex MissingSdk();

    [GeneratedRegex(@"NETSDK1004|Run a NuGet package restore|\bNU1301\b|Unable to load the service index|No module named '?pytest'?|Local package\.json exists, but node_modules missing", RegexOptions.IgnoreCase)]
    private static partial Regex MissingPackages();

    [GeneratedRegex(@"Cannot find (?:module|package) '(?<name>[^'\r\n]{1,200})'")]
    private static partial Regex NodeModule();

    [GeneratedRegex(@"\bMSB302[17]\b|being used by another process", RegexOptions.IgnoreCase)]
    private static partial Regex LockedFile();

    [GeneratedRegex(@"\bENOSPC\b|not enough space on the disk|no space left on device", RegexOptions.IgnoreCase)]
    private static partial Regex DiskFull();

    [GeneratedRegex(@"Cannot connect to the Docker daemon|docker daemon is not running|error during connect:[^\r\n]*docker", RegexOptions.IgnoreCase)]
    private static partial Regex Docker();

    [GeneratedRegex(@"\berror (?:CS|FS|BC|TS)\d{3,5}\b|\berror\[E\d{4}\]|^Build FAILED\.|\bCOMPILATION ERROR\b|\[build failed\]|error: cannot find symbol|Transform failed with \d+ error", RegexOptions.Multiline)]
    private static partial Regex BuildError();

    /// <param name="isMissingPackage">Tells whether a Node package is declared but not installed.</param>
    public static CaseCause? Environment(string text, int? exitCode = null, Func<string, bool>? isMissingPackage = null)
    {
        text = Ansi().Replace(text, "");
        var problem = Problem(text, isMissingPackage);
        if (problem is null && exitCode == 9009)
        {
            problem = "The command was not found. Install it, or correct the verification command in Settings.";
        }

        return problem is null ? null : new CaseCause(TestCauses.Environment, problem + RunAgain, "rule");
    }

    public static bool MissesPlaywrightBrowser(string text) => PlaywrightBrowser().IsMatch(Ansi().Replace(text, ""));

    /// <summary>The code does not compile, so no test ran.</summary>
    public static CaseCause? Build(string text) =>
        BuildError().IsMatch(Ansi().Replace(text, "")) ? new CaseCause(TestCauses.CodeBug, "The code does not build.", "rule") : null;

    private static string? Problem(string text, Func<string, bool>? isMissingPackage)
    {
        if (PlaywrightBrowser().IsMatch(text))
        {
            return "The browser for Playwright is missing and could not be downloaded. Check the connection, or run `npx playwright install` in the project.";
        }

        if (OtherBrowser().IsMatch(text))
        {
            return "The browser that the tests need is not installed. Install it.";
        }

        if (PortInUse().Match(text) is { Success: true } line)
        {
            var port = Port().Match(line.Value) is { Success: true } match ? "Port " + match.Groups["port"].Value : "A port that the tests need";
            return $"{port} is already in use. Close the program that uses it, for example another dev server.";
        }

        if (MissingScript().Match(text) is { Success: true } script)
        {
            return $"package.json has no script named \"{script.Groups["name"].Value.Trim()}\". Correct the verification command in Settings.";
        }

        if (MissingCommand().Match(text) is { Success: true } command)
        {
            return $"`{command.Groups["name"].Value}` is not installed or not on PATH. Install it or the project's packages, or correct the verification command in Settings.";
        }

        if (MissingSdk().IsMatch(text))
        {
            return "The .NET SDK that this project needs is not installed. Install it.";
        }

        if (MissingPackages().IsMatch(text)
            || (isMissingPackage is not null && NodeModule().Matches(text).Any(m => isMissingPackage(m.Groups["name"].Value))))
        {
            return "The project's packages are not installed in this workspace. Install them, for example with `npm ci` or `dotnet restore`.";
        }

        if (LockedFile().IsMatch(text))
        {
            return "Another program is using a file that the tests need. Close it, for example a running copy of the app.";
        }

        if (DiskFull().IsMatch(text))
        {
            return "The disk is full. Free some space.";
        }

        return Docker().IsMatch(text) ? "Docker is not running. Start it." : null;
    }
}
