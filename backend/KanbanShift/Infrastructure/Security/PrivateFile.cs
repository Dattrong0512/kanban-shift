using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace KanbanShift.Infrastructure.Security;

/// <summary>Creates short-lived files readable only by the current user.</summary>
internal static class PrivateFile
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly Lock CleanLock = new();
    private static readonly HashSet<string> Cleaned = new(StringComparer.OrdinalIgnoreCase);

    public static string Write(string directory, string prefix, string content, string extension = ".json")
    {
        Directory.CreateDirectory(directory);
        RemoveStale(directory);
        return WriteNew(Path.Combine(directory, $"{prefix}-{Guid.NewGuid():N}{extension}"), content);
    }

    /// <summary>
    /// D42: for a program that outlives the app. The name is known, so the next run finds the file; the caller removes it. Its folder must not be one
    /// that <see cref="Write"/> uses, which removes old files.
    /// </summary>
    public static string WriteNamed(string directory, string name, string content)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.Delete(path);
        return WriteNew(path, content);
    }

    private static string WriteNew(string path, string content)
    {
        using (var stream = OperatingSystem.IsWindows() ? CreateOnWindows(path) : CreateOnMac(path))
        using (var writer = new StreamWriter(stream, Utf8NoBom))
        {
            writer.Write(content);
        }

        return path;
    }

    [UnsupportedOSPlatform("windows")]
    private static FileStream CreateOnMac(string path) =>
        new(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.Read,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });

    [SupportedOSPlatform("windows")]
    private static FileStream CreateOnWindows(string path)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("The current Windows user has no SID.");
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.Read, 4096, FileOptions.None, security);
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
            // Still open by a process that is shutting down; RemoveStale removes it next time.
        }
    }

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
