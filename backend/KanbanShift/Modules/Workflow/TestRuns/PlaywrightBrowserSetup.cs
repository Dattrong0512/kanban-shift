using System.Text.RegularExpressions;
using KanbanShift.Infrastructure.Diagnostics;

namespace KanbanShift.Modules.Workflow.TestRuns;

/// <summary>
/// D34: the browsers of a project's own Playwright tests belong to the Playwright version of that project, so the installer cannot bring them.
/// When a run fails because they are missing, KanbanShift downloads them with that Playwright and runs the command once more.
/// </summary>
internal static partial class PlaywrightBrowserSetup
{
    private const int SearchDepth = 4;
    private static readonly string[] NodePackages = ["@playwright/test", "playwright", "playwright-core"];

    /// <summary>The folder name in "Executable doesn't exist at .../ms-playwright/chromium_headless_shell-1200/...".</summary>
    [GeneratedRegex(@"[\\/](?<name>chromium|firefox|webkit|ffmpeg)[\w-]*-\d+[\\/]", RegexOptions.IgnoreCase)]
    private static partial Regex BrowserFolder();

    /// <summary>The command line that downloads the missing browsers, or null when the project has no Playwright that can do it.</summary>
    /// <param name="bundledNode">The Node.js of the installer, for a computer without one.</param>
    public static string? InstallCommand(string output, string workspace, string directory, string? bundledNode)
    {
        if (Find(workspace, directory) is not { } found || (found.Node ?? CommandProbe.Find("node", null) ?? bundledNode) is not { } node)
        {
            return null;
        }

        // The shell would read these characters in a path as a variable or a command.
        if ((node + found.Cli).IndexOfAny(OperatingSystem.IsWindows() ? ['%', '"'] : ['$', '`', '"', '\\']) >= 0)
        {
            return null;
        }

        var browsers = BrowserFolder().Matches(output).Select(m => m.Groups["name"].Value.ToLowerInvariant()).Distinct().Order(StringComparer.Ordinal);
        return $"\"{node}\" \"{found.Cli}\" install {string.Join(' ', browsers)}".TrimEnd();
    }

    private static (string? Node, string Cli)? Find(string workspace, string directory)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        for (var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)); current is not null; current = Path.GetDirectoryName(current))
        {
            if (NodeCli(current) is { } cli)
            {
                return (null, cli);
            }

            if (string.Equals(current, root, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
        }

        // A command such as "npm --prefix web test" runs the tests of a folder below; .NET keeps its Playwright in the build output.
        return Below(directory, SearchDepth);
    }

    private static (string? Node, string Cli)? Below(string directory, int depth)
    {
        if (NodeCli(directory) is { } cli)
        {
            return (null, cli);
        }

        if (DotnetCli(directory) is { } dotnet)
        {
            return dotnet;
        }

        if (depth == 0)
        {
            return null;
        }

        try
        {
            return Directory.EnumerateDirectories(directory)
                .Where(d => Path.GetFileName(d) is not ("node_modules" or ".git" or "obj") && !File.GetAttributes(d).HasFlag(FileAttributes.ReparsePoint))
                .Order(StringComparer.Ordinal)
                .Select(d => Below(d, depth - 1))
                .FirstOrDefault(x => x is not null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? NodeCli(string directory) =>
        NodePackages.Select(p => Path.Combine(directory, "node_modules", p.Replace('/', Path.DirectorySeparatorChar), "cli.js")).FirstOrDefault(File.Exists);

    private static (string? Node, string Cli)? DotnetCli(string directory)
    {
        var driver = Path.Combine(directory, ".playwright");
        var cli = Path.Combine(driver, "package", "cli.js");
        if (!File.Exists(cli))
        {
            return null;
        }

        var nodes = Path.Combine(driver, "node");
        var platform = OperatingSystem.IsWindows() ? "win32_x64"
            : System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "darwin-arm64" : "darwin-x64";
        var node = Path.Combine(nodes, platform, OperatingSystem.IsWindows() ? "node.exe" : "node");
        return (File.Exists(node) ? node : null, cli);
    }
}
