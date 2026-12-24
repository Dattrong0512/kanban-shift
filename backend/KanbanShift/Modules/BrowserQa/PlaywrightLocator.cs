using System.Text.Json;
using KanbanShift.Infrastructure.Diagnostics;

namespace KanbanShift.Modules.BrowserQa;

/// <summary>How to start the Playwright CLI: <paramref name="FileName"/> with <paramref name="Prefix"/> before every command.</summary>
internal sealed record PlaywrightCommand(string FileName, IReadOnlyList<string> Prefix, string? Version);

/// <summary>
/// Finds the user's own Playwright CLI. The npm shim is a .cmd file, and cmd.exe would interpret text typed into the page, so the shim is
/// resolved to node.exe and the script beside it.
/// </summary>
internal sealed class PlaywrightLocator(BrowserQaOptions options)
{
    public const string InstallCommand = "npm install -g @playwright/cli@0.1.27";
    private const string Script = @"node_modules\@playwright\cli\playwright-cli.js";

    public PlaywrightCommand? Find()
    {
        var found = options.CliPath ?? CommandProbe.Find("playwright-cli", options.PathVariableOverride);
        if (found is null || !File.Exists(found))
        {
            return null;
        }

        if (found.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return new PlaywrightCommand(found, [], null);
        }

        var script = found.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ? found : Path.Combine(Path.GetDirectoryName(found)!, Script);
        var node = CommandProbe.Find("node", options.PathVariableOverride);
        return node is null || !File.Exists(script) ? null : new PlaywrightCommand(node, [script], VersionBeside(script));
    }

    /// <summary>The installed browser Playwright drives by channel name, so nothing has to be downloaded.</summary>
    public string? Browser()
    {
        if (options.BrowserChannel is { } channel)
        {
            return channel;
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
