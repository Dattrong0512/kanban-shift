namespace KanbanShift.Infrastructure;

/// <summary>
/// The programs that the installer puts beside the backend (D31): Node.js, Z3 and the Playwright CLI. A development build has none of them,
/// and then KanbanShift looks for them elsewhere.
/// </summary>
/// <param name="root">The folder that holds "backend", "terminal-daemon" and "tools".</param>
public sealed class BundledTools(string? root)
{
    public static BundledTools BesideThisProgram() => new(Path.GetDirectoryName(Path.GetDirectoryName(Environment.ProcessPath)));

    public string? Node => Existing("terminal-daemon", OperatingSystem.IsWindows() ? "node.exe" : "node");

    public string? Tool(string name, string version, string file) => Existing("tools", name, version, file);

    private string? Existing(params string[] parts)
    {
        var path = root is null ? null : Path.Combine([root, .. parts]);
        return File.Exists(path) ? path : null;
    }
}
