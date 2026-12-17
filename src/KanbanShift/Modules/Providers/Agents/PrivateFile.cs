using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace KanbanShift.Modules.Providers.Agents;

/// <summary>
/// Short-lived files that carry a secret to a child process (e.g. the MCP proxy bearer token for <c>claude --mcp-config</c>,
/// or <c>GEMINI_CLI_SYSTEM_SETTINGS_PATH</c>) so it never appears on a command line.
/// Only the current user can read them; they are deleted when the agent stops, and leftovers from a crash are removed
/// the next time the directory is used.
/// </summary>
internal static class PrivateFile
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly Lock CleanLock = new();
    private static readonly HashSet<string> Cleaned = new(StringComparer.OrdinalIgnoreCase);

    public static string Write(string directory, string prefix, string content, string extension = ".json")
    {
        Directory.CreateDirectory(directory);
        RemoveStale(directory);
        var path = Path.Combine(directory, $"{prefix}-{Guid.NewGuid():N}{extension}");
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var user = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("The current Windows user has no SID.");
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        using (var stream = new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.Read, 4096, FileOptions.None, security))
        using (var writer = new StreamWriter(stream, Utf8NoBom))
        {
            writer.Write(content);
        }

        return path;
    }

    public static void Delete(string? path)
    {
        if (path is null)
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still open by a process that is shutting down; RemoveStale takes it next time.
        }
    }

    /// <summary>Once per directory and process run: files older than a minute belong to a previous run.</summary>
    private static void RemoveStale(string directory)
    {
        lock (CleanLock)
        {
            if (!Cleaned.Add(directory))
            {
                return;
            }
        }

        foreach (var file in Directory.EnumerateFiles(directory))
        {
            var ext = Path.GetExtension(file);
            if (!ext.Equals(".json", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".md", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".toml", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddMinutes(-1))
            {
                Delete(file);
            }
        }
    }
}
