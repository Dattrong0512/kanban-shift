using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Infrastructure.Windows;
using KanbanShift.Modules.Git.Contracts;

namespace KanbanShift.Modules.Git;

/// <summary>An application of this computer that can open a file.</summary>
internal sealed record OpenApp(string Id, string Name);

internal interface IFileOpener
{
    Task<IReadOnlyList<OpenApp>> AppsAsync(CancellationToken ct);

    /// <param name="app">One of <see cref="AppsAsync"/>.</param>
    /// <param name="folder">The checkout, which code editors open as their project.</param>
    /// <param name="file">The full path of the file.</param>
    /// <param name="ct">Stops looking for the application.</param>
    Task OpenAsync(string app, string folder, string file, CancellationToken ct);
}

/// <summary>
/// Opens a file of a checkout in a program that the user picks. The browser only sends the id of a program, never a path or arguments.
/// The program belongs to the user: it is not in a job object and stays open when KanbanShift closes.
/// </summary>
internal sealed class FileOpener : IFileOpener
{
    private const string Choose = "choose";
    private const string Reveal = "folder";

    /// <param name="Id">Stable, sent by the browser.</param>
    /// <param name="Name">For the menu.</param>
    /// <param name="Find">The program, or null when it is not installed.</param>
    /// <param name="Arguments">From the checkout and the file.</param>
    private sealed record Editor(string Id, string Name, Func<string?> Find, Func<string, string, string[]> Arguments);

    private static readonly Func<string, string, string[]> FolderAndFile = (folder, file) => [folder, "--goto", file];
    private static readonly Func<string, string, string[]> FileOnly = (_, file) => [file];

    private static readonly Editor[] Editors =
    [
        new("vscode", "Visual Studio Code", () => First(@"Microsoft VS Code\Code.exe"), FolderAndFile),
        new("cursor", "Cursor", () => First(@"cursor\Cursor.exe"), FolderAndFile),
        new("windsurf", "Windsurf", () => First(@"Windsurf\Windsurf.exe"), FolderAndFile),
        new("antigravity", "Antigravity", () => First(@"Antigravity IDE\Antigravity IDE.exe", @"Antigravity\Antigravity.exe"), FolderAndFile),
        new("visualstudio", "Visual Studio", FindVisualStudio, (_, file) => ["/Edit", file]),
        new("rider", "Rider", () => JetBrains("Rider", "rider64.exe"), FileOnly),
        new("intellij", "IntelliJ IDEA", () => JetBrains("IntelliJ IDEA", "idea64.exe"), FileOnly),
        new("webstorm", "WebStorm", () => JetBrains("WebStorm", "webstorm64.exe"), FileOnly),
        new("pycharm", "PyCharm", () => JetBrains("PyCharm", "pycharm64.exe"), FileOnly),
        new("sublime", "Sublime Text", () => First(@"Sublime Text\sublime_text.exe"), FileOnly),
        new("notepadpp", "Notepad++", () => First(@"Notepad++\notepad++.exe"), FileOnly),
        new("notepad", "Notepad", () => Path.Combine(Environment.SystemDirectory, "notepad.exe"), FileOnly),
    ];

    private readonly Lazy<Task<IReadOnlyDictionary<string, string>>> _found = new(() => Task.Run(FindAll));

    private static IReadOnlyDictionary<string, string> FindAll() =>
        Editors.Select(e => (e.Id, Path: e.Find())).Where(e => e.Path is not null).ToDictionary(e => e.Id, e => e.Path!, StringComparer.Ordinal);

    public async Task<IReadOnlyList<OpenApp>> AppsAsync(CancellationToken ct)
    {
        var found = await _found.Value.WaitAsync(ct).ConfigureAwait(false);
        return
        [
            .. Editors.Where(e => found.ContainsKey(e.Id)).Select(e => new OpenApp(e.Id, e.Name)),
            new OpenApp(Choose, "Choose an application…"),
            new OpenApp(Reveal, "Show in folder"),
        ];
    }

    public async Task OpenAsync(string app, string folder, string file, CancellationToken ct)
    {
        // Detached: a program in the job of KanbanShift would close together with it.
        try
        {
            switch (app)
            {
                case Choose:
                    // Windows asks which program to use. The default program is never started on its own: it would run a script.
                    DetachedProcessLauncher.StartDetachedRaw(Path.Combine(Environment.SystemDirectory, "rundll32.exe"), "shell32.dll,OpenAs_RunDLL " + file);
                    break;
                case Reveal:
                    DetachedProcessLauncher.StartDetachedRaw(
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"/select,\"{file}\"");
                    break;
                default:
                    var found = await _found.Value.WaitAsync(ct).ConfigureAwait(false);
                    var editor = Array.Find(Editors, e => e.Id == app);
                    if (editor is null || !found.TryGetValue(app, out var program))
                    {
                        throw new GitOperationException("unknown_app", "This application was not found on this computer.");
                    }

                    DetachedProcessLauncher.StartDetached(program, editor.Arguments(folder, file), Path.GetDirectoryName(program));
                    break;
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new GitOperationException("open_failed", "Windows could not start this application.");
        }
    }

    /// <summary>The first program that exists under the user's or the computer's program folders.</summary>
    private static string? First(params string[] relative)
    {
        string[] roots =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        ];
        return roots.SelectMany(root => relative.Select(path => Path.Combine(root, path))).FirstOrDefault(File.Exists);
    }

    /// <summary>JetBrains puts the version in the folder name, except for the installs of its Toolbox.</summary>
    private static string? JetBrains(string product, string program)
    {
        string[] roots =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "JetBrains"),
        ];
        return roots.Where(Directory.Exists)
            .SelectMany(root => Directory.EnumerateDirectories(root, "*" + product + "*"))
            .OrderDescending(StringComparer.OrdinalIgnoreCase)
            .Select(folder => Path.Combine(folder, "bin", program))
            .FirstOrDefault(File.Exists);
    }

    private static string? FindVisualStudio()
    {
        var locator = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Visual Studio", "Installer", "vswhere.exe");
        if (!File.Exists(locator))
        {
            return null;
        }

        var result = CommandProbe.RunAsync(locator, ["-latest", "-property", "productPath"], TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        return result.Output?.Trim() is { Length: > 0 } path && File.Exists(path) ? path : null;
    }
}
