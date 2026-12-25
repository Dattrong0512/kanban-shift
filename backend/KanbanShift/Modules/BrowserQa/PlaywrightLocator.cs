using System.Text.Json;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Infrastructure.MacOs;

namespace KanbanShift.Modules.BrowserQa;

/// <summary>How to start the Playwright CLI: <paramref name="FileName"/> with <paramref name="Prefix"/> before every command.</summary>
internal sealed record PlaywrightCommand(string FileName, IReadOnlyList<string> Prefix, string? Version);

/// <summary>
/// Finds the Playwright CLI: the one KanbanShift installed (<see cref="PlaywrightInstaller"/>), or else the user's own. The npm shim is a .cmd file, and cmd.exe would interpret text typed into the page, so the shim is
/// resolved to node.exe and the script beside it.
/// </summary>
internal sealed class PlaywrightLocator(BrowserQaOptions options, AppPaths paths)
{
    public const string Version = "0.1.27";
    public const string Package = "@playwright/cli@" + Version;
    private static readonly string Script = Path.Combine("node_modules", "@playwright", "cli", "playwright-cli.js");

    /// <summary>One folder per version, so an update of KanbanShift installs its own version again.</summary>
    public string InstallFolder => Path.Combine(paths.Tools, "playwright-cli", Version);

    public string? Npm() => Node() is null ? null : CommandProbe.Find("npm", options.PathVariableOverride);

    private string? Node() => CommandProbe.Find("node", options.PathVariableOverride);

    public PlaywrightCommand? Find()
    {
        var installed = Path.Combine(InstallFolder, Script);
        var found = options.CliPath ?? (File.Exists(installed) ? installed : CommandProbe.Find("playwright-cli", options.PathVariableOverride));
        if (found is null || !File.Exists(found))
        {
            return null;
        }

        if (found.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return new PlaywrightCommand(found, [], null);
        }

        // npm on macOS links the command to the script itself.
        found = File.ResolveLinkTarget(found, returnFinalTarget: true)?.FullName ?? found;
        if (!OperatingSystem.IsWindows() && !found.EndsWith(".js", StringComparison.OrdinalIgnoreCase))
        {
            // A program or script of another installer. Without cmd.exe nothing reads its arguments a second time.
            return new PlaywrightCommand(found, [], null);
        }

        var script = found.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ? found : Path.Combine(Path.GetDirectoryName(found)!, Script);
        var node = Node();
        return node is null || !File.Exists(script) ? null : new PlaywrightCommand(node, [script], VersionBeside(script));
    }

    /// <summary>The installed browser Playwright drives by channel name, so nothing has to be downloaded.</summary>
    public string? Browser()
    {
        if (options.BrowserChannel is { } channel)
        {
            return channel;
        }

        if (OperatingSystem.IsMacOS())
        {
            return MacApp.Find("Google Chrome") is not null ? "chrome" : MacApp.Find("Microsoft Edge") is not null ? "msedge" : null;
        }

        if (Installed(@"Microsoft\Edge\Application\msedge.exe"))
        {
            return "msedge";
        }

        return Installed(@"Google\Chrome\Application\chrome.exe") ? "chrome" : null;
    }

    private static bool Installed(string relativePath) =>
        new[]
        {
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.LocalApplicationData,
        }.Any(folder => File.Exists(Path.Combine(Environment.GetFolderPath(folder), relativePath)));

    private static string? VersionBeside(string script)
    {
        try
        {
            using var package = JsonDocument.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(script)!, "package.json")));
            return package.RootElement.TryGetProperty("version", out var version) ? version.GetString() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
