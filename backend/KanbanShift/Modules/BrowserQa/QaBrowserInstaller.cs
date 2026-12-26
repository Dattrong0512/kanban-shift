using System.ComponentModel;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.BrowserQa.Contracts;

namespace KanbanShift.Modules.BrowserQa;

/// <summary>
/// Downloads the Chromium of the Playwright CLI into KanbanShift's own folder, but only on a computer without Edge and Chrome. That is
/// usually a Mac: Windows always has Edge.
/// </summary>
internal sealed class QaBrowserInstaller(PlaywrightLocator locator, PlaywrightInstaller cli, BrowserQaOptions options, ProcessLauncher launcher,
    SecretRedactor redactor, AppPaths paths) : ITool, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public string Name => "Browser for Browser QA";

    public bool IsInstalled => locator.Browser() is not null;

    public Task InstallAsync(CancellationToken ct) => EnsureAsync(ct);

    public async Task<string> EnsureAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (locator.Browser() is { } found)
            {
                return found;
            }

            var command = await cli.EnsureAsync(ct).ConfigureAwait(false);
            Directory.CreateDirectory(paths.Tools);
            var result = await launcher.RunToEndAsync(new ProcessSpec(command.FileName, [.. command.Prefix, "install-browser", "chromium", "--only-shell"],
                paths.Tools, "browserQaInstall", locator.BrowserEnvironment), options.InstallTimeout, ct).ConfigureAwait(false);
            if (locator.Browser() is { } installed)
            {
                return installed;
            }

            // The reason comes last. Lines with a bar only show the progress.
            var lines = (result.Stdout + "\n" + result.Stderr).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Where(l => l[0] != '|');
            var output = redactor.Redact(string.Join('\n', lines));
            throw Failed(result.TimedOut ? "The download did not finish in time." : output.Length > 600 ? "…" + output[^600..] : output);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            throw Failed(ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static BrowserQaException Failed(string reason) =>
        new("browser_install_failed", $"The browser for QA could not be downloaded. {reason}");

    public void Dispose() => _gate.Dispose();
}
