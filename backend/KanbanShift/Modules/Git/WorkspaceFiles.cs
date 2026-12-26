using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace KanbanShift.Modules.Git;

internal sealed record WorkspaceFileEntry(string Name, string Path, string Kind, long? Size, bool Ignored);

internal sealed record WorkspaceFileList(IReadOnlyList<WorkspaceFileEntry> Entries);

internal sealed record WorkspaceFileSearch(IReadOnlyList<string> Paths, bool Truncated);

internal sealed record WorkspaceFileContent(string Path, string? Content, string Hash, long Size, bool Binary, bool TooLarge, string Eol);

internal sealed record WorkspaceFileSave(string Hash);

internal sealed record WorkspaceFileHashes(IReadOnlyDictionary<string, string?> Hashes);

internal sealed class WorkspaceFileChangedException(string path, string? currentHash)
    : Exception($"'{path}' changed on disk. Reload it before saving.")
{
    public string Code => "file_changed";

    public string? CurrentHash { get; } = currentHash;
}

internal sealed class WorkspaceFiles(GitService git)
{
    private const int MaxBytes = 2 * 1024 * 1024;
    private const int MaxPaths = 200;

    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly byte[] Bom = [0xef, 0xbb, 0xbf];

    private sealed record Snapshot(byte[]? Bytes, string Hash, long Size);

    public async Task<WorkspaceFileList> ListAsync(string folder, string? path, CancellationToken ct)
    {
        var relative = string.IsNullOrEmpty(path) ? "" : Normalize(folder, path);
        var directory = Path.GetFullPath(Path.Combine(folder, relative));
        var entries = new List<WorkspaceFileEntry>();

        try
        {
            foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();

                if (IsGitSegment(item.Name))
                {
                    continue;
                }

                var attributes = item.Attributes;
                var kind = attributes.HasFlag(FileAttributes.ReparsePoint) ? "link"
                    : attributes.HasFlag(FileAttributes.Directory) ? "folder" : "file";
                var entryPath = relative.Length == 0 ? item.Name : $"{relative}/{item.Name}";
                var size = kind == "file" ? ((FileInfo)item).Length : (long?)null;
                entries.Add(new WorkspaceFileEntry(item.Name, entryPath, kind, size, false));
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw Missing(relative);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new GitOperationException("read_failed", $"Could not list '{relative}'.");
        }

        if (entries.Count == 0)
        {
            return new WorkspaceFileList(entries);
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var ignoreRoot = directory;

        while (!string.Equals(ignoreRoot, root, StringComparison.Ordinal) && !GitRefs.HasGitMarker(ignoreRoot))
        {
            ignoreRoot = Path.GetDirectoryName(ignoreRoot)!;
        }

        var prefix = Path.GetRelativePath(ignoreRoot, directory).Replace('\\', '/');
        var candidates = entries.Select(entry =>
        {
            var name = prefix == "." ? entry.Name : $"{prefix}/{entry.Name}";
            return entry.Kind == "folder" ? name + "/" : name;
        }).ToArray();
        var ignored = await CheckIgnoredAsync(ignoreRoot, candidates, ct).ConfigureAwait(false);

        return new WorkspaceFileList(entries
            .Select((entry, index) => entry with { Ignored = ignored.Contains(candidates[index].TrimEnd('/')) })
            .OrderBy(entry => entry.Kind != "folder")
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Name, StringComparer.Ordinal)
            .ToArray());
    }

    public async Task<WorkspaceFileSearch> FindAsync(string folder, string? query, int? limit, CancellationToken ct)
    {
        var count = Math.Clamp(limit ?? 50, 1, MaxPaths);
        var words = query?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [];
        var result = await GitRunner.RunAsync(folder, ["ls-files", "-z", "--cached", "--others", "--exclude-standard"],
            readOnly: true, ct: ct).ConfigureAwait(false);

        if (!result.Ok)
        {
            throw new GitOperationException("find_failed", "Could not search the workspace.", result.Message);
        }

        var matches = new HashSet<string>(StringComparer.Ordinal);

        foreach (var path in result.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            ct.ThrowIfCancellationRequested();

            if (!Matches(path, words))
            {
                continue;
            }

            try
            {
                var relative = Normalize(folder, path);

                if (Attributes(Path.Combine(folder, relative)) is { } attributes && !attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    matches.Add(relative);
                }
            }
            catch (GitOperationException ex) when (ex.Code == "invalid_path")
            {
                // Git can track names that cannot be opened by the workspace file API.
            }
        }

        var paths = matches.OrderBy(path => !Matches(Path.GetFileName(path), words))
            .ThenBy(path => path.Length)
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(path => path, StringComparer.Ordinal)
            .Take(count + 1)
            .ToArray();

        return new WorkspaceFileSearch(paths.Take(count).ToArray(), paths.Length > count);
    }

    public async Task<WorkspaceFileContent> ReadAsync(string folder, string? path, CancellationToken ct)
    {
        var relative = Normalize(folder, path);

        try
        {
            await using var stream = WorkingFile.OpenRead(Path.Combine(folder, relative));
            var snapshot = await ReadSnapshotAsync(stream, ct).ConfigureAwait(false);

            if (snapshot.Bytes is null)
            {
                return new WorkspaceFileContent(relative, null, snapshot.Hash, snapshot.Size, false, true, "lf");
            }

            var text = Decode(snapshot.Bytes);

            return new WorkspaceFileContent(relative, text?.Replace("\r\n", "\n", StringComparison.Ordinal),
                snapshot.Hash, snapshot.Size, text is null, false, text is null ? "lf" : Endings(text));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw Missing(relative);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new GitOperationException("read_failed", $"Could not read '{relative}'.");
        }
    }

    public async Task<WorkspaceFileSave> SaveAsync(string folder, string? path, string? content, string? expectedHash, CancellationToken ct)
    {
        var relative = NormalizeWrite(folder, path);

        if (content is null || content.Contains('\0', StringComparison.Ordinal))
        {
            throw new GitOperationException("invalid_content", "There is no text to save.");
        }

        try
        {
            await using var stream = new FileStream(Path.Combine(folder, relative), FileMode.Open, FileAccess.ReadWrite,
                FileShare.Read, 16 * 1024, useAsync: true);
            var snapshot = await ReadSnapshotAsync(stream, ct).ConfigureAwait(false);

            if (!string.Equals(snapshot.Hash, expectedHash, StringComparison.Ordinal))
            {
                throw new WorkspaceFileChangedException(relative, snapshot.Hash);
            }

            if (snapshot.Bytes is null || content.Length > MaxBytes)
            {
                throw TooLarge(relative);
            }

            var original = Decode(snapshot.Bytes);

            if (original is null)
            {
                throw new GitOperationException("not_text", $"'{relative}' is not UTF-8 text.");
            }

            var edited = GitService.KeepLineEndings(original, content.Replace("\r\n", "\n", StringComparison.Ordinal));
            var bomSize = snapshot.Bytes.AsSpan().StartsWith(Bom) ? Bom.Length : 0;
            var size = Utf8.GetByteCount(edited) + bomSize;

            if (size > MaxBytes)
            {
                throw TooLarge(relative);
            }

            var bytes = new byte[size];

            if (bomSize != 0)
            {
                Bom.CopyTo(bytes, 0);
            }

            Utf8.GetBytes(edited.AsSpan(), bytes.AsSpan(bomSize));
            ct.ThrowIfCancellationRequested();
            stream.Position = 0;

            await stream.WriteAsync(bytes, CancellationToken.None).ConfigureAwait(false);
            stream.SetLength(bytes.Length);

            return new WorkspaceFileSave(Hex(SHA256.HashData(bytes)));
        }
        catch (EncoderFallbackException)
        {
            throw new GitOperationException("invalid_content", "The text contains invalid Unicode.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new WorkspaceFileChangedException(relative, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new GitOperationException("save_failed", $"Could not save '{relative}'.");
        }
        finally
        {
            git.Forget(folder);
        }
    }

    public Task CreateAsync(string folder, string? path, bool isFolder, CancellationToken ct)
    {
        var relative = NormalizeWrite(folder, path);
        var target = Path.Combine(folder, relative);
        ct.ThrowIfCancellationRequested();

        if (Attributes(target) is not null)
        {
            throw Exists(relative);
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);

            if (isFolder)
            {
                Directory.CreateDirectory(target);
            }
            else
            {
                using var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
        }
        catch (IOException) when (Attributes(target) is not null)
        {
            throw Exists(relative);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new GitOperationException("create_failed", $"Could not create '{relative}'.");
        }
        finally
        {
            git.Forget(folder);
        }

        return Task.CompletedTask;
    }

    public Task RenameAsync(string folder, string? path, string? to, CancellationToken ct)
    {
        var relative = NormalizeWrite(folder, path);
        var destination = NormalizeWrite(folder, to);
        var source = Path.Combine(folder, relative);
        var target = Path.Combine(folder, destination);
        var attributes = Attributes(source) ?? throw Missing(relative);
        var isFolder = attributes.HasFlag(FileAttributes.Directory);
        ct.ThrowIfCancellationRequested();

        if (isFolder)
        {
            RejectNestedFolders(source, ct);
        }

        var parent = Path.GetDirectoryName(target)!;
        var targetExists = Attributes(target) is not null;
        var caseAlias = targetExists
            && !relative.Equals(destination, StringComparison.Ordinal)
            && relative.Equals(destination, StringComparison.OrdinalIgnoreCase)
            && Directory.EnumerateFileSystemEntries(parent).Count(item => string.Equals(
                Path.GetFileName(item), Path.GetFileName(target), StringComparison.OrdinalIgnoreCase)) == 1;

        if (targetExists && !caseAlias)
        {
            throw Exists(destination);
        }

        try
        {
            Directory.CreateDirectory(parent);

            if (caseAlias)
            {
                var temporary = Path.Combine(parent, $".ks-rename-{Guid.NewGuid():N}");
                Move(source, temporary, isFolder);

                try
                {
                    Move(temporary, target, isFolder);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Move(temporary, source, isFolder);
                    throw;
                }
            }
            else
            {
                Move(source, target, isFolder);
            }
        }
        catch (IOException) when (Attributes(target) is not null && !caseAlias)
        {
            throw Exists(destination);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new GitOperationException("rename_failed", $"Could not rename '{relative}'.");
        }
        finally
        {
            git.Forget(folder);
        }

        return Task.CompletedTask;
    }

    public async Task DeleteAsync(string folder, IReadOnlyList<string>? paths, CancellationToken ct)
    {
        if (paths is null || paths.Count == 0)
        {
            throw new GitOperationException("invalid_paths", "Choose at least one workspace path.");
        }

        var targets = paths.Select(path => Path.GetFullPath(Path.Combine(folder, NormalizeWrite(folder, path))))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var existing = new List<string>();

        foreach (var target in targets)
        {
            ct.ThrowIfCancellationRequested();

            if (Attributes(target) is not { } attributes)
            {
                continue;
            }

            if (attributes.HasFlag(FileAttributes.Directory))
            {
                RejectNestedFolders(target, ct);
            }

            existing.Add(target);
        }

        if (existing.Count == 0)
        {
            return;
        }

        string? failure = null;

        try
        {
            await git.Recycle(existing).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            failure = ex.Message;
        }
        finally
        {
            git.Forget(folder);
        }

        var remaining = existing.Where(path => Attributes(path) is not null)
            .Select(path => Path.GetRelativePath(folder, path).Replace('\\', '/'))
            .ToArray();

        if (remaining.Length != 0)
        {
            throw new GitOperationException("delete_failed", $"Could not recycle {string.Join(", ", remaining)}.", failure);
        }
    }

    public async Task<WorkspaceFileHashes> HashesAsync(string folder, IReadOnlyList<string>? paths, CancellationToken ct)
    {
        if (paths is null || paths.Count > MaxPaths)
        {
            throw new GitOperationException("invalid_paths", $"Provide at most {MaxPaths} workspace paths.");
        }

        var hashes = new Dictionary<string, string?>(StringComparer.Ordinal);

        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            var full = Path.Combine(folder, Normalize(folder, path));

            try
            {
                if (Attributes(full) is not { } attributes || attributes.HasFlag(FileAttributes.Directory))
                {
                    hashes[path] = null;
                    continue;
                }

                await using var stream = WorkingFile.OpenRead(full);
                hashes[path] = Hex(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                hashes[path] = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new GitOperationException("read_failed", $"Could not read '{path}'.");
            }
        }

        return new WorkspaceFileHashes(hashes);
    }

    private static string Normalize(string folder, string? path)
    {
        if (path is not null && (path.Split('/', '\\').Any(IsGitSegment) || (OperatingSystem.IsWindows() && path.Contains(':'))))
        {
            throw new GitOperationException("invalid_path", "This path cannot be used in the workspace.");
        }

        var relative = GitRefs.NormalizeRelativePath(folder, path);

        if (relative.Split('/').Any(IsGitSegment))
        {
            throw new GitOperationException("invalid_path", "Git metadata is outside the workspace file view.");
        }

        return relative;
    }

    private static bool IsGitSegment(string segment) =>
        segment.TrimEnd('.', ' ').Equals(".git", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeWrite(string folder, string? path)
    {
        var relative = Normalize(folder, path);

        if (GitRefs.IsInsideNestedRepository(folder, relative))
        {
            throw Nested(relative);
        }

        return relative;
    }

    private static void RejectNestedFolders(string folder, CancellationToken ct)
    {
        var pending = new Stack<string>();
        pending.Push(folder);

        while (pending.TryPop(out var directory))
        {
            ct.ThrowIfCancellationRequested();

            if (GitRefs.HasGitMarker(directory))
            {
                throw Nested(Path.GetRelativePath(folder, directory).Replace('\\', '/'));
            }

            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                if (Attributes(child) is { } attributes && !attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    pending.Push(child);
                }
            }
        }
    }

    private static FileAttributes? Attributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static void Move(string source, string target, bool isFolder)
    {
        if (isFolder)
        {
            Directory.Move(source, target);
        }
        else
        {
            File.Move(source, target);
        }
    }

    private static bool Matches(string path, string[] words) =>
        words.All(word => path.Contains(word, StringComparison.OrdinalIgnoreCase));

    private static async Task<Snapshot> ReadSnapshotAsync(FileStream stream, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var text = new MemoryStream();
        var buffer = new byte[16 * 1024];
        long size = 0;
        int count;

        while ((count = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) != 0)
        {
            hash.AppendData(buffer, 0, count);
            size += count;

            if (size <= MaxBytes)
            {
                text.Write(buffer, 0, count);
            }
        }

        return new Snapshot(size <= MaxBytes ? text.ToArray() : null, Hex(hash.GetHashAndReset()), size);
    }

    private static string? Decode(byte[] bytes)
    {
        if (Array.IndexOf(bytes, (byte)0) >= 0)
        {
            return null;
        }

        var offset = bytes.AsSpan().StartsWith(Bom) ? Bom.Length : 0;

        try
        {
            return Utf8.GetString(bytes, offset, bytes.Length - offset);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static string Endings(string text)
    {
        var lf = false;
        var crlf = false;

        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] == '\n')
            {
                if (index > 0 && text[index - 1] == '\r')
                {
                    crlf = true;
                }
                else
                {
                    lf = true;
                }
            }
        }

        return crlf ? (lf ? "mixed" : "crlf") : "lf";
    }

    private static async Task<HashSet<string>> CheckIgnoredAsync(string folder, string[] paths, CancellationToken ct)
    {
        // GitRunner closes stdin, while check-ignore needs the NUL-delimited paths on that stream.
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = folder,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        foreach (var variable in start.Environment.Keys.Where(key => key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            start.Environment.Remove(variable);
        }

        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        start.ArgumentList.Add("check-ignore");
        start.ArgumentList.Add("-z");
        start.ArgumentList.Add("--stdin");

        using var process = new Process { StartInfo = start };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        ct.ThrowIfCancellationRequested();

        try
        {
            process.Start();
        }
        catch (Win32Exception)
        {
            throw new GitOperationException("git_missing", "Could not start Git.");
        }

        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            var input = SendPathsAsync(process.StandardInput, paths, timeout.Token);
            await Task.WhenAll(stdout, stderr, input, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);

            if (process.ExitCode is not (0 or 1))
            {
                throw new GitOperationException("read_failed", "Could not check workspace ignore rules.",
                    await stderr.ConfigureAwait(false));
            }

            return (await stdout.ConfigureAwait(false)).Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Select(path => path[2..].TrimEnd('/'))
                .ToHashSet(StringComparer.Ordinal);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new GitOperationException("git_timeout", "Git took too long to check workspace ignore rules.");
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill();
                }
            }
            catch (InvalidOperationException)
            {
                // Git exited before it could be stopped.
            }
        }
    }

    private static async Task SendPathsAsync(StreamWriter input, string[] paths, CancellationToken ct)
    {
        try
        {
            // This command refuses --literal-pathspecs. After "./" a name cannot be read as a pattern.
            await input.WriteAsync((string.Concat(paths.Select(path => "./" + path + '\0'))).AsMemory(), ct).ConfigureAwait(false);
            await input.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Git can report a path error and close the pipe before reading the entire list.
        }
        finally
        {
            try
            {
                input.Close();
            }
            catch (IOException)
            {
                // The process exit code carries the failure.
            }
        }
    }

    private static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);

    private static GitOperationException Missing(string path) =>
        new("missing_file", $"'{path}' is no longer in the workspace.");

    private static GitOperationException Exists(string path) =>
        new("exists", $"'{path}' already exists.");

    private static GitOperationException Nested(string path) =>
        new("nested_repository", $"'{path}' is a separate Git repository. Edit it there.");

    private static GitOperationException TooLarge(string path) =>
        new("too_large", $"'{path}' is too large to edit here.");
}
