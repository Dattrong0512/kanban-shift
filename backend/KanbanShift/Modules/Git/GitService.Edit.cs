using System.Text;
using KanbanShift.Modules.Git.Contracts;

namespace KanbanShift.Modules.Git;

/// <summary>Saving a file that the user edited in a diff (D26).</summary>
internal sealed partial class GitService
{
    private const int MaxEditableBytes = 2 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Writes <paramref name="content"/> to an existing text file. <paramref name="expected"/> is the text the user started from: when the
    /// file holds something else now, nothing is written, so an agent's or editor's work is never lost. Both use LF, as diffs do. The file
    /// keeps its own line endings and byte order mark.
    /// </summary>
    public async Task SaveFileAsync(string repo, string? path, string? expected, string? content, CancellationToken ct = default)
    {
        if (expected is null || content is null || content.Contains('\0', StringComparison.Ordinal))
        {
            throw new GitOperationException("invalid_content", "There is no text to save.");
        }

        // Rejects links and everything outside the checkout.
        var relative = GitRefs.NormalizeRelativePath(repo, path);
        if (relative.Split('/').Any(s => s.TrimEnd('.', ' ').Equals(".git", StringComparison.OrdinalIgnoreCase)))
        {
            throw new GitOperationException("invalid_path", "Files of Git itself cannot be edited here.");
        }

        if (GitRefs.IsInsideNestedRepository(repo, relative))
        {
            throw new GitOperationException("nested_repository", $"'{relative}' is a separate Git repository. Edit it there.");
        }

        try
        {
            // One handle for the check and the write, and nobody else can write in between.
            await using var stream = new FileStream(Path.Combine(repo, relative), FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 16 * 1024,
                useAsync: true);
            if (stream.Length > MaxEditableBytes || Encoding.UTF8.GetByteCount(content) > MaxEditableBytes)
            {
                throw new GitOperationException("too_large", $"'{relative}' is too large to edit here.");
            }

            var bytes = new byte[stream.Length];
            await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            var current = StrictUtf8.GetString(bytes);
            if (!string.Equals(current.Replace("\r\n", "\n", StringComparison.Ordinal), expected, StringComparison.Ordinal))
            {
                throw new GitOperationException("file_changed", $"'{relative}' changed on disk since you started. Copy your edit, then load the file again.");
            }

            var saved = StrictUtf8.GetBytes(KeepLineEndings(current, content.Replace("\r\n", "\n", StringComparison.Ordinal)));
            stream.Position = 0;

            // The write is short, and stopping halfway would damage the file.
            await stream.WriteAsync(saved, CancellationToken.None).ConfigureAwait(false);
            stream.SetLength(saved.Length);
        }
        catch (DecoderFallbackException)
        {
            throw new GitOperationException("not_text", $"'{relative}' is not UTF-8 text, so it cannot be edited here.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new GitOperationException("file_changed", $"'{relative}' does not exist now.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new GitOperationException("save_failed", $"'{relative}' could not be written. Another program may have it open, or it is read-only.");
        }
        finally
        {
            _cache.Invalidate(repo);
        }
    }

    /// <summary>
    /// Gives edited text (LF) the line endings of the original. Untouched lines at the start and end keep theirs, so a file with mixed
    /// endings shows no other changes. New lines get the ending that the file uses most.
    /// </summary>
    internal static string KeepLineEndings(string original, string edited)
    {
        if (!original.Contains("\r\n", StringComparison.Ordinal))
        {
            return edited;
        }

        var before = SplitKeepingEnds(original);
        var after = SplitKeepingEnds(edited);
        var crlf = before.Count(l => l.EndsWith("\r\n", StringComparison.Ordinal));
        var usual = crlf * 2 >= before.Count(l => l.EndsWith('\n')) ? "\r\n" : "\n";

        var shared = Math.Min(before.Count, after.Count);
        var start = 0;
        while (start < shared && SameLine(before[start], after[start]))
        {
            start++;
        }

        var end = 0;
        while (end < shared - start && SameLine(before[^(end + 1)], after[^(end + 1)]))
        {
            end++;
        }

        var changed = after.Skip(start).Take(after.Count - start - end).Select(l => l.EndsWith('\n') ? l[..^1] + usual : l);
        return string.Concat([.. before.Take(start), .. changed, .. before.Skip(before.Count - end)]);
    }

    private static bool SameLine(string original, string edited) =>
        string.Equals(original.Replace("\r\n", "\n", StringComparison.Ordinal), edited, StringComparison.Ordinal);

    private static List<string> SplitKeepingEnds(string text)
    {
        var lines = new List<string>();
        for (var start = 0; start < text.Length;)
        {
            var end = text.IndexOf('\n', start);
            var next = end < 0 ? text.Length : end + 1;
            lines.Add(text[start..next]);
            start = next;
        }

        return lines;
    }
}
