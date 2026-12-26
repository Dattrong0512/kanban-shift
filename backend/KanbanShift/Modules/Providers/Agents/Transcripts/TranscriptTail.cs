using System.Text;

namespace KanbanShift.Modules.Providers.Agents.Transcripts;

internal sealed class TranscriptTail
{
    private const int MaxLineBytes = 32 * 1024 * 1024;
    private const int ReadBufferSize = 64 * 1024;
    private const int CheckpointSize = 64;

    private readonly string _path;
    private long _readOffset;
    private byte[] _checkpoint = [];
    private byte[] _partialLine = [];
    private int _partialLength;
    private bool _skippingLine;

    public TranscriptTail(string path, long offset = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);

        _path = path;
        _readOffset = offset;
        Offset = offset;
    }

    public long Offset { get; private set; }

    public async Task<IReadOnlyList<string>> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        FileStream file;
        try
        {
            file = new FileStream(
                _path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1, options: FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (FileNotFoundException)
        {
            return [];
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }

        using var stream = file;
        var fileLength = stream.Length;
        var readOffset = _readOffset;
        var completeOffset = Offset;
        var partialLine = _partialLine;
        var partialLength = _partialLength;
        var skippingLine = _skippingLine;

        // A file can be truncated and grow past the previous position between reads.
        var checkpoint = new byte[CheckpointSize];
        var checkpointLength = _checkpoint.Length > 0
            ? _checkpoint.Length
            : (int)Math.Min(readOffset, CheckpointSize);
        var truncated = readOffset > fileLength;
        if (!truncated && checkpointLength > 0)
        {
            stream.Position = readOffset - checkpointLength;
            var count = await stream.ReadAtLeastAsync(
                checkpoint.AsMemory(0, checkpointLength), checkpointLength, throwOnEndOfStream: false, ct)
                .ConfigureAwait(false);
            truncated = count != checkpointLength ||
                (_checkpoint.Length > 0 && !checkpoint.AsSpan(0, count).SequenceEqual(_checkpoint));
        }

        if (truncated)
        {
            readOffset = 0;
            completeOffset = 0;
            partialLine = [];
            partialLength = 0;
            skippingLine = false;
            checkpointLength = 0;
        }

        stream.Position = readOffset;
        var lines = new List<string>();
        var buffer = readOffset < fileLength ? new byte[ReadBufferSize] : Array.Empty<byte>();
        while (readOffset < fileLength)
        {
            var available = (int)Math.Min(buffer.Length, fileLength - readOffset);
            var count = await stream.ReadAsync(buffer.AsMemory(0, available), ct).ConfigureAwait(false);
            if (count == 0)
            {
                break;
            }

            var start = 0;
            while (start < count)
            {
                var newline = Array.IndexOf(buffer, (byte)'\n', start, count - start);
                var end = newline >= 0 ? newline : count;
                var length = end - start;
                if (!skippingLine && length > 0)
                {
                    var limit = buffer[end - 1] == (byte)'\r' ? MaxLineBytes + 1 : MaxLineBytes;
                    var requiredLength = partialLength + length;
                    if (requiredLength > limit)
                    {
                        partialLine = [];
                        partialLength = 0;
                        skippingLine = true;
                    }
                    else
                    {
                        if (requiredLength > partialLine.Length)
                        {
                            var capacity = Math.Max(requiredLength, Math.Max(256, partialLine.Length * 2));
                            Array.Resize(ref partialLine, Math.Min(capacity, MaxLineBytes + 1));
                        }

                        buffer.AsSpan(start, length).CopyTo(partialLine.AsSpan(partialLength));
                        partialLength = requiredLength;
                    }
                }

                if (newline < 0)
                {
                    break;
                }

                if (!skippingLine)
                {
                    var textLength = partialLength;
                    if (textLength > 0 && partialLine[textLength - 1] == (byte)'\r')
                    {
                        textLength--;
                    }

                    var bytes = partialLine.AsSpan(0, textLength);
                    if (completeOffset == 0 && bytes.StartsWith(Encoding.UTF8.Preamble))
                    {
                        bytes = bytes[Encoding.UTF8.Preamble.Length..];
                    }

                    lines.Add(Encoding.UTF8.GetString(bytes));
                }

                completeOffset = readOffset + newline + 1;

                // Keep the previous partial bytes intact if a later read fails.
                if (partialLine.Length > ReadBufferSize ||
                    (_partialLength > 0 && ReferenceEquals(partialLine, _partialLine)))
                {
                    partialLine = [];
                }

                partialLength = 0;
                skippingLine = false;
                start = newline + 1;
            }

            var newCheckpointBytes = Math.Min(count, CheckpointSize);
            var retainedBytes = Math.Min(checkpointLength, CheckpointSize - newCheckpointBytes);
            checkpoint.AsSpan(checkpointLength - retainedBytes, retainedBytes).CopyTo(checkpoint);
            buffer.AsSpan(count - newCheckpointBytes, newCheckpointBytes).CopyTo(checkpoint.AsSpan(retainedBytes));
            checkpointLength = retainedBytes + newCheckpointBytes;
            readOffset += count;
        }

        _checkpoint = checkpoint.AsSpan(0, checkpointLength).ToArray();
        _readOffset = readOffset;
        _partialLine = partialLine;
        _partialLength = partialLength;
        _skippingLine = skippingLine;
        Offset = completeOffset;

        return lines;
    }
}
