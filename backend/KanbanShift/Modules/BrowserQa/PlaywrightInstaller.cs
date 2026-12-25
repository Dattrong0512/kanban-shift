using System.ComponentModel;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.BrowserQa.Contracts;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.BrowserQa;

/// <summary>
/// Installs the pinned Playwright CLI into KanbanShift's own folder, after the first start or when it is needed. The user's global npm packages do not change,
/// no install script runs, and no browser is downloaded: the CLI uses the installed Edge or Chrome.
/// </summary>
internal sealed class PlaywrightInstaller(PlaywrightLocator locator, BrowserQaOptions options, ProcessLauncher launcher, SecretRedactor redactor,
    ILogger<PlaywrightInstaller> log) : ITool, IDisposable
{
    public string Name => "Playwright CLI";

    public bool IsInstalled => locator.Find() is not null;

    public Task InstallAsync(CancellationToken ct) => EnsureAsync(ct);

    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<PlaywrightCommand> EnsureAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (locator.Find() is { } found)
            {
                return found;
            }

            var npm = locator.Npm() ?? throw NodeMissing();
            await InstallAsync(npm, ct).ConfigureAwait(false);
            return locator.Find() ?? throw Failed("npm finished, but the Playwright CLI is not there.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public static BrowserQaException NodeMissing() =>
        new("node_missing", "Browser QA needs Node.js 20 or newer. Install it from https://nodejs.org, then restart KanbanShift.");

    private async Task InstallAsync(string npm, CancellationToken ct)
    {
        var target = locator.InstallFolder;
        var parent = Path.GetDirectoryName(target)!;
        // Installed beside its place and moved there at the end, so a stopped install never looks finished.
        var staging = Path.Combine(parent, ".install-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(staging);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(staging, "package.json"), """{"private":true}""", ct).ConfigureAwait(false);
            log.LogInformation("Installing {Package}.", PlaywrightLocator.Package);
            var result = await launcher.RunToEndAsync(new ProcessSpec(npm,
                ["install", PlaywrightLocator.Package, "--save-exact", "--ignore-scripts", "--no-audit", "--no-fund"], staging, "browserQaInstall"),
                options.InstallTimeout, ct).ConfigureAwait(false);
            if (result.TimedOut)
            {
                throw Failed("npm did not finish in time.");
            }

            if (result.ExitCode != 0)
            {
                var output = redactor.Redact((result.Stderr + "\n" + result.Stdout).Trim());
                throw Failed(output.Length > 600 ? output[..600] + "…" : output);
            }

            if (Directory.Exists(target))
            {
                // An incomplete copy: the locator did not find the CLI in it.
                Directory.Delete(target, recursive: true);
            }

            Directory.Move(staging, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            throw Failed(ex.Message);
        }
        finally
        {
            try
            {
                if (Directory.Exists(staging))
                {
                    Directory.Delete(staging, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.LogWarning("The files of an unfinished install could not be removed: {Error}", ex.GetType().Name);
            }
        }
    }

    private static BrowserQaException Failed(string reason) =>
        new("install_failed", $"The Playwright CLI could not be installed. {reason}");

    public void Dispose() => _gate.Dispose();
}
