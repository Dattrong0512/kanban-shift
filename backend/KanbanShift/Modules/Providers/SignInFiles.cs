using KanbanShift.Infrastructure;
using KanbanShift.Modules.Providers.Contracts;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Providers;

/// <summary>All that KanbanShift ever learns about a CLI's sign-in file (D5): whether it exists, its size and its time.</summary>
internal readonly record struct SignInFileStamp(bool Exists, long Size, long ModifiedAtMs)
{
    public override string ToString() => Exists ? $"{Size}:{ModifiedAtMs}" : "none";
}

/// <summary>
/// The only access to the CLIs' sign-in files. It has no way to open, read, copy or hash one: a change only means that the
/// CLI's own status command should be asked again (D5).
/// </summary>
internal interface ISignInFiles
{
    SignInFileStamp Stat(string path);

    /// <summary>Calls <paramref name="changed"/> after the file is written, replaced, created or deleted. The file and its folder may be missing.</summary>
    IDisposable Watch(string path, Action changed);
}

internal static class SignInPaths
{
    /// <summary>The user's Claude Code settings, which can hold a sign-in token (D5).</summary>
    public static string? ClaudeSettings(ProviderOptions options) =>
        ClaudeFolder(options) is { } folder ? Path.Combine(folder, "settings.json") : null;

    private static string? ClaudeFolder(ProviderOptions options)
    {
        var profile = options.UserProfileOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(profile) ? null : Path.Combine(profile, ".claude");
    }

    /// <summary>
    /// Files the CLIs rewrite on sign-in, token refresh and sign-out. Claude Code uses the user's own sign-in. Codex and Gemini
    /// CLI run in KanbanShift's isolated homes (D5), so the user's own <c>~/.codex</c> and <c>~/.gemini</c> say nothing about
    /// KanbanShift's sign-in and are not watched. <c>~/.claude.json</c> is not watched either: every Claude session rewrites it.
    /// </summary>
    public static IReadOnlyList<string> For(ProviderKind kind, ProviderOptions options, AppPaths paths)
    {
        switch (kind)
        {
            case ProviderKind.ClaudeCode:
                return ClaudeFolder(options) is { } claude ? [Path.Combine(claude, ".credentials.json")] : [];

            case ProviderKind.Codex:
                return [Path.Combine(ProviderCatalog.CodexHome(paths, options), "auth.json")];

            case ProviderKind.GeminiCli:
                var folder = Path.Combine(AdditionalCli.ProviderHome(kind, paths), ".gemini");
                return
                [
                    Path.Combine(folder, "oauth_creds.json"),
                    Path.Combine(folder, "gemini-credentials.json"),
                ];

            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported provider.");
        }
    }
}

internal sealed class SignInFiles(ILogger<SignInFiles> log) : ISignInFiles
{
    public SignInFileStamp Stat(string path)
    {
        var (size, modifiedAt) = ProviderService.StatExecutable(path);
        return size is { } s && modifiedAt is { } m ? new SignInFileStamp(true, s, m) : default;
    }

    public IDisposable Watch(string path, Action changed) => new FileWatch(path, changed, log);

    /// <summary>
    /// One Windows change notification and no polling. While the folder is missing it waits for the nearest existing parent,
    /// so a CLI that is used for the first time, or a deleted and recreated folder, is still noticed.
    /// </summary>
    private sealed class FileWatch : IDisposable
    {
        private readonly string _path;
        private readonly Action _changed;
        private readonly ILogger _log;
        private readonly Lock _sync = new();
        private FileSystemWatcher? _watcher;
        private bool _waitingForFolder;
        private bool _disposed;

        public FileWatch(string path, Action changed, ILogger log)
        {
            _path = path;
            _changed = changed;
            _log = log;
            Arm();
        }

        public void Dispose()
        {
            lock (_sync)
            {
                _disposed = true;
                _watcher?.Dispose();
                _watcher = null;
            }
        }

        private void Arm()
        {
            lock (_sync)
            {
                var again = true;
                while (again && !_disposed)
                {
                    _watcher?.Dispose();
                    _watcher = null;

                    var name = Path.GetFileName(_path);
                    var folder = Path.GetDirectoryName(_path);
                    while (folder is not null && !Directory.Exists(folder))
                    {
                        name = Path.GetFileName(folder);
                        folder = Path.GetDirectoryName(folder);
                    }

                    if (folder is null)
                    {
                        return;
                    }

                    var target = Path.Combine(folder, name);
                    _waitingForFolder = !string.Equals(target, _path, StringComparison.OrdinalIgnoreCase);
                    try
                    {
                        _watcher = Start(folder, name);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        // The next provider list still compares the file's size and time.
                        _log.LogDebug("Could not watch a sign-in folder: {Type}", ex.GetType().Name);
                        return;
                    }

                    again = _waitingForFolder && Directory.Exists(target);
                }
            }
        }

        private FileSystemWatcher Start(string folder, string name)
        {
            var watcher = new FileSystemWatcher(folder, name)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            watcher.Created += (_, _) => OnEvent();
            watcher.Changed += (_, _) => OnEvent();
            watcher.Deleted += (_, _) => OnEvent();
            watcher.Renamed += (_, _) => OnEvent();
            watcher.Error += (_, _) =>
            {
                Arm();
                _changed();
            };
            watcher.EnableRaisingEvents = true;
            return watcher;
        }

        private void OnEvent()
        {
            bool rearm;
            lock (_sync)
            {
                rearm = _waitingForFolder;
            }

            if (rearm)
            {
                Arm();
            }

            _changed();
        }
    }
}
