using System.Text;
using System.Text.Json;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow.TestRuns;

/// <summary>
/// Writes the config that adds evidence to a Playwright run (D34). It sits next to the evidence, outside the repository, and extends the
/// project's own config: screenshot and video have no command line option in Playwright.
/// </summary>
internal static class PlaywrightConfigWriter
{
    public const string ReportFile = "report.json";
    public const string InfoFile = "info.json";
    private const string OutputFolder = "output";
    private static readonly Lazy<string> Extend = new(ReadExtend);

    /// <summary>Returns the path of the written config.</summary>
    public static string Write(string evidenceDirectory, TestCommandInfo command, string evidenceMode)
    {
        Directory.CreateDirectory(evidenceDirectory);
        var isModule = command.ConfigFile is not null && IsModule(command.ConfigFile);
        var settings = JsonSerializer.Serialize(new
        {
            configFile = command.ConfigFile,
            configDir = command.ConfigDirectory,
            outputDir = Path.Combine(evidenceDirectory, OutputFolder),
            reportFile = Path.Combine(evidenceDirectory, ReportFile),
            infoFile = Path.Combine(evidenceDirectory, InfoFile),
            evidence = evidenceMode == EvidenceModes.Failures ? EvidenceModes.Failures : EvidenceModes.All,
        });
        var text = isModule
            ? $$"""
                import path from 'node:path'
                import fs from 'node:fs'
                import { createRequire } from 'node:module'
                import { pathToFileURL } from 'node:url'
                {{Extend.Value}}
                const settings = {{settings}}
                const loaded = await import(pathToFileURL(settings.configFile).href)
                export default extend('default' in loaded ? loaded.default : { ...loaded }, settings, { path, fs, createRequire })
                """
            : $$"""
                {{Extend.Value}}
                const settings = {{settings}}
                const node = { path: require('path'), fs: require('fs'), createRequire: require('module').createRequire }
                const loaded = settings.configFile ? require(settings.configFile) : {}
                module.exports = extend(loaded && typeof loaded === 'object' && 'default' in loaded ? loaded.default : loaded, settings, node)
                """;
        var file = Path.Combine(evidenceDirectory, "playwright.config" + (isModule ? ".mjs" : ".cjs"));
        File.WriteAllText(file, text, new UTF8Encoding(false));
        return file;
    }

    /// <summary>The same rule as Node: the extension decides, then "type" in the nearest package.json.</summary>
    private static bool IsModule(string configFile)
    {
        var extension = Path.GetExtension(configFile).ToLowerInvariant();
        if (extension is ".mts" or ".mjs")
        {
            return true;
        }

        if (extension is ".cts" or ".cjs")
        {
            return false;
        }

        for (var folder = Path.GetDirectoryName(configFile); folder is not null; folder = Path.GetDirectoryName(folder))
        {
            var package = Path.Combine(folder, "package.json");
            if (!File.Exists(package))
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(package));
                return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("type", out var type)
                    && type.ValueKind == JsonValueKind.String && type.GetString() == "module";
            }
            catch (JsonException)
            {
                return false;
            }
        }

        return false;
    }

    private static string ReadExtend()
    {
        using var stream = typeof(PlaywrightConfigWriter).Assembly.GetManifestResourceStream("KanbanShift.PlaywrightExtend.js")
            ?? throw new InvalidOperationException("The Playwright config template is missing from the build.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
