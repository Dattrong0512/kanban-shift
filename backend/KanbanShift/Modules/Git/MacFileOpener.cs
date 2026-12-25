using System.ComponentModel;
using KanbanShift.Infrastructure.MacOs;
using KanbanShift.Infrastructure.Windows;
using KanbanShift.Modules.Git.Contracts;

namespace KanbanShift.Modules.Git;

/// <summary>Opens a file of a checkout in a program of this Mac that the user picks. The browser only sends the id of a program.</summary>
internal sealed class MacFileOpener : IFileOpener
{
    private const string Choose = "choose";
    private const string Reveal = "folder";
    private const string Open = "/usr/bin/open";

    /// <param name="Id">Stable, sent by the browser.</param>
    /// <param name="Name">For the menu.</param>
    /// <param name="Bundles">Names of the app, the first that exists wins.</param>
    /// <param name="Command">The command inside a code editor that opens the checkout and the file together.</param>
    private sealed record Editor(string Id, string Name, string[] Bundles, string? Command = null);

    private static readonly Editor[] Editors =
    [
        new("vscode", "Visual Studio Code", ["Visual Studio Code"], "code"),
        new("cursor", "Cursor", ["Cursor"], "cursor"),
        new("windsurf", "Windsurf", ["Windsurf"], "windsurf"),
        new("antigravity", "Antigravity", ["Antigravity IDE", "Antigravity"], "antigravity"),
        new("zed", "Zed", ["Zed"]),
        new("xcode", "Xcode", ["Xcode"]),
        new("rider", "Rider", ["Rider"]),
        new("intellij", "IntelliJ IDEA", ["IntelliJ IDEA", "IntelliJ IDEA CE"]),
        new("webstorm", "WebStorm", ["WebStorm"]),
        new("pycharm", "PyCharm", ["PyCharm", "PyCharm CE"]),
        new("sublime", "Sublime Text", ["Sublime Text"]),
        new("textedit", "TextEdit", ["TextEdit"]),
    ];

    public Task<IReadOnlyList<OpenApp>> AppsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<OpenApp>>(
        [
            .. Editors.Where(e => MacApp.Find(e.Bundles) is not null).Select(e => new OpenApp(e.Id, e.Name)),
            new OpenApp(Choose, "Choose an application…"),
            new OpenApp(Reveal, "Show in Finder"),
        ]);

    public async Task OpenAsync(string app, string folder, string file, CancellationToken ct)
    {
        try
        {
            switch (app)
            {
                case Choose:
                    // The default program is never started on its own: it would run a script.
                    if (await AppleScript.ChooseApplicationAsync($"Open {Path.GetFileName(file)} with", ct).ConfigureAwait(false) is { } chosen)
                    {
                        DetachedProcessLauncher.StartDetached(Open, ["-a", chosen, file]);
                    }

                    break;
                case Reveal:
                    DetachedProcessLauncher.StartDetached(Open, ["-R", file]);
                    break;
                default:
                    var editor = Array.Find(Editors, e => e.Id == app);
                    if (editor is null || MacApp.Find(editor.Bundles) is not { } bundle)
                    {
                        throw new GitOperationException("unknown_app", "This application was not found on this computer.");
                    }

                    var command = editor.Command is null ? null : Path.Combine(bundle, "Contents", "Resources", "app", "bin", editor.Command);
                    if (File.Exists(command))
                    {
                        DetachedProcessLauncher.StartDetached(command, [folder, "--goto", file]);
                    }
                    else
                    {
                        DetachedProcessLauncher.StartDetached(Open, ["-a", bundle, file]);
                    }

                    break;
            }
        }
        catch (Win32Exception)
        {
            throw new GitOperationException("open_failed", "macOS could not start this application.");
        }
    }
}
