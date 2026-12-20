using System.Text;
using System.Text.Json;

namespace KanbanShift.Modules.Sessions.SessionLogs;

/// <summary>
/// Incremental byte-offset JSONL reader that always opens files with
/// <c>FileShare.ReadWrite | FileShare.Delete</c> so the running CLI is never blocked or locked out of its log.
/// Only advances its byte offset past complete newline-terminated lines so half-written lines are deferred to the next poll.
/// </summary>
internal sealed class SessionLogFileReader(string filePath)
{
    private const int MaxChunkBytes = 4 * 1024 * 1024;
    private long _offset;

    internal string FilePath { get; } = filePath;

    internal long ByteOffset => _offset;

    internal async Task<ReadLinesResult> ReadNewLinesAsync(bool includeTrailingIncompleteLine, CancellationToken ct)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(
                FilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                useAsync: true);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            return ReadLinesResult.Empty;
        }

        await using (stream.ConfigureAwait(false))
        {
            var length = stream.Length;
            var reset = false;
            if (length < _offset)
            {
                _offset = 0;
                reset = true;
            }

            var lastWriteMs = GetLastWriteMs(FilePath);
            if (length == _offset)
            {
                return new ReadLinesResult([], reset, lastWriteMs);
            }

            stream.Seek(_offset, SeekOrigin.Begin);
            var toRead = (int)Math.Min(length - _offset, MaxChunkBytes);
            var buffer = new byte[toRead];
            var totalRead = 0;
            while (totalRead < toRead)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(totalRead, toRead - totalRead), ct).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }

                totalRead += n;
            }

            if (totalRead == 0)
            {
                return new ReadLinesResult([], reset, lastWriteMs);
            }

            var usableBytes = totalRead;
            if (!includeTrailingIncompleteLine)
            {
                var lastNewline = Array.LastIndexOf(buffer, (byte)'\n', totalRead - 1);
                if (lastNewline < 0)
                {
                    // Trailing line is still being written by the CLI; wait for the newline.
                    return new ReadLinesResult([], reset, lastWriteMs);
                }

                usableBytes = lastNewline + 1;
            }

            _offset += usableBytes;
            var text = Encoding.UTF8.GetString(buffer, 0, usableBytes);
            var lines = SplitLines(text);
            return new ReadLinesResult(lines, reset, lastWriteMs);
        }
    }

    internal static async Task<(List<string> Lines, long FileLastWriteMs)?> ReadAllLinesAsync(string filePath, CancellationToken ct)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 16 * 1024,
                useAsync: true);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var lines = new List<string>();
        await using (stream.ConfigureAwait(false))
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 16 * 1024);
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    lines.Add(line);
                }
            }
        }

        return (lines, GetLastWriteMs(filePath));
    }

    private static List<string> SplitLines(string text)
    {
        var result = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                var len = i - start;
                if (len > 0 && text[i - 1] == '\r')
                {
                    len -= 1;
                }

                if (len > 0)
                {
                    var line = text.Substring(start, len);
                    if (line.Length > 0 && line[0] == '\uFEFF')
                    {
                        line = line[1..];
                    }

                    if (line.Length > 0)
                    {
                        result.Add(line);
                    }
                }

                start = i + 1;
            }
        }

        if (start < text.Length)
        {
            var tail = text[start..].TrimEnd('\r');
            if (tail.Length > 0 && tail[0] == '\uFEFF')
            {
                tail = tail[1..];
            }

            if (tail.Length > 0)
            {
                result.Add(tail);
            }
        }

        return result;
    }

    private static long GetLastWriteMs(string path)
    {
        try
        {
            return new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero).ToUnixTimeMilliseconds();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    internal static async Task<OffsetReadResult> ReadLinesFromOffsetAsync(string filePath, long startOffset, CancellationToken ct)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 16 * 1024,
                useAsync: true);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new OffsetReadResult([], startOffset, FileMissing: true, WasReset: false, FileLastWriteMs: 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new OffsetReadResult([], startOffset, FileMissing: false, WasReset: false, FileLastWriteMs: 0);
        }

        await using (stream.ConfigureAwait(false))
        {
            var offset = Math.Max(0, startOffset);
            var length = stream.Length;
            var wasReset = false;
            if (length < offset)
            {
                offset = 0;
                wasReset = true;
            }

            var lastWriteMs = GetLastWriteMs(filePath);
            if (length == offset)
            {
                return new OffsetReadResult([], offset, FileMissing: false, wasReset, lastWriteMs);
            }

            stream.Seek(offset, SeekOrigin.Begin);
            var toRead = (int)Math.Min(length - offset, MaxChunkBytes);
            var buffer = new byte[toRead];
            var totalRead = 0;
            while (totalRead < toRead)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(totalRead, toRead - totalRead), ct).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }

                totalRead += n;
            }

            if (totalRead == 0)
            {
                return new OffsetReadResult([], offset, FileMissing: false, wasReset, lastWriteMs);
            }

            var lastNewline = Array.LastIndexOf(buffer, (byte)'\n', totalRead - 1);
            int usableBytes;
            if (lastNewline == totalRead - 1)
            {
                usableBytes = totalRead;
            }
            else
            {
                var tailStart = lastNewline + 1;
                var tailText = Encoding.UTF8.GetString(buffer, tailStart, totalRead - tailStart).Trim();
                if (tailText.Length > 0 && IsCompleteJsonObject(tailText))
                {
                    usableBytes = totalRead;
                }
                else if (lastNewline >= 0)
                {
                    usableBytes = lastNewline + 1;
                }
                else
                {
                    return new OffsetReadResult([], offset, FileMissing: false, wasReset, lastWriteMs);
                }
            }

            var newOffset = offset + usableBytes;
            var text = Encoding.UTF8.GetString(buffer, 0, usableBytes);
            var lines = SplitLines(text);
            return new OffsetReadResult(lines, newOffset, FileMissing: false, wasReset, lastWriteMs);
        }
    }

    private static bool IsCompleteJsonObject(string line)
    {
        if (line.Length < 2 || line[0] != '{' || line[^1] != '}')
        {
            return false;
        }

        try
        {
            using var _ = JsonDocument.Parse(line);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal sealed record OffsetReadResult(
        IReadOnlyList<string> Lines,
        long NewByteOffset,
        bool FileMissing,
        bool WasReset,
        long FileLastWriteMs);

    internal sealed record ReadLinesResult(IReadOnlyList<string> Lines, bool WasReset, long FileLastWriteMs)
    {
        internal static readonly ReadLinesResult Empty = new([], false, 0);
    }
}
