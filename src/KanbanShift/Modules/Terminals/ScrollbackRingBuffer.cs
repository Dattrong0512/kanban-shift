using System.Buffers;
using System.Text;

namespace KanbanShift.Modules.Terminals;

/// <summary>
/// Byte-bounded, thread-safe circular scrollback buffer (~2 MB default) with monotonic byte offsets so clients
/// reconnecting or reloading can replay missed terminal output cleanly and detect truncation on wraparound.
/// Lives strictly in memory (D33).
/// </summary>
internal sealed class ScrollbackRingBuffer
{
    private static readonly Encoding Utf8Safe = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private readonly byte[] _buffer;
    private readonly Lock _lock = new();
    private readonly TerminalModeTracker _modesAtStart = new();
    private long _startOffset;
    private long _endOffset;

    public ScrollbackRingBuffer(int capacityBytes)
    {
        if (capacityBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacityBytes), "Scrollback capacity must be positive.");
        }

        _buffer = new byte[capacityBytes];
    }

    public int Capacity => _buffer.Length;

    /// <summary>
    /// Counts how many trailing bytes (0..3) at the end of <paramref name="data"/> form an incomplete
    /// multi-byte UTF-8 sequence waiting for continuation bytes in a subsequent chunk.
    /// </summary>
    internal static int CountTrailingIncompleteUtf8Bytes(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return 0;
        }

        var searchStart = Math.Max(0, data.Length - 4);
        var leadIndex = data.Length - 1;
        while (leadIndex >= searchStart && (data[leadIndex] & 0xC0) == 0x80)
        {
            leadIndex--;
        }

        if (leadIndex < searchStart)
        {
            return 0;
        }

        var tail = data[leadIndex..];
        var status = Rune.DecodeFromUtf8(tail, out _, out _);
        return status == OperationStatus.NeedMoreData ? tail.Length : 0;
    }

    public (long StartOffset, long EndOffset) Append(ReadOnlySpan<byte> data)
    {
        lock (_lock)
        {
            if (data.IsEmpty)
            {
                return (_endOffset, _endOffset);
            }

            var chunkStart = _endOffset;
            var capacity = _buffer.Length;
            var newEnd = _endOffset + data.Length;
            var newStart = Math.Max(_startOffset, newEnd - capacity);
            if (newStart > _startOffset)
            {
                TrackRange(_modesAtStart, _startOffset, Math.Min(newStart, _endOffset));
                if (newStart > _endOffset)
                {
                    _modesAtStart.Consume(data[..^capacity]);
                    data = data[^capacity..];
                }

                _startOffset = newStart;
            }

            WriteAt(newEnd - data.Length, data);
            _endOffset = newEnd;
            return (chunkStart, _endOffset);
        }
    }

    public (string Text, long StartOffset, long EndOffset, bool Truncated, string? ModePrefix) ReadSince(long? afterOffset, int? tailBytes = null)
    {
        lock (_lock)
        {
            var validEnd = GetValidUtf8EndOffsetLocked();

            long from;
            bool truncated;
            if (afterOffset is null || afterOffset.Value <= 0)
            {
                from = _startOffset;
                truncated = _startOffset > 0;
            }
            else if (afterOffset.Value < _startOffset)
            {
                from = _startOffset;
                truncated = true;
            }
            else if (afterOffset.Value >= validEnd)
            {
                return (string.Empty, _startOffset, validEnd, false, null);
            }
            else
            {
                from = afterOffset.Value;
                truncated = false;
            }

            var tailTruncated = false;
            if (tailBytes is > 0 && validEnd - from > tailBytes.Value)
            {
                from = validEnd - tailBytes.Value;
                truncated = true;
                tailTruncated = true;
            }

            var length = (int)(validEnd - from);
            if (length <= 0)
            {
                return (string.Empty, _startOffset, validEnd, truncated, truncated ? _modesAtStart.Prefix() : null);
            }

            var slice = new byte[length];
            ReadRange(from, slice);

            var skip = 0;
            if (tailTruncated)
            {
                var startsAtLineBoundary = false;
                if (from > _startOffset)
                {
                    Span<byte> prev = stackalloc byte[1];
                    ReadRange(from - 1, prev);
                    startsAtLineBoundary = prev[0] == (byte)'\n';
                }

                if (!startsAtLineBoundary)
                {
                    var nlIndex = slice.AsSpan().IndexOf((byte)'\n');
                    if (nlIndex >= 0 && nlIndex + 1 < slice.Length)
                    {
                        skip = nlIndex + 1;
                    }
                    else
                    {
                        skip = CountLeadingContinuationBytes(slice);
                    }
                }
            }
            else if (from > 0)
            {
                // Skip up to 3 orphan UTF-8 continuation bytes left at the ring or offset boundary.
                skip = CountLeadingContinuationBytes(slice);
            }

            var text = skip >= slice.Length
                ? string.Empty
                : Utf8Safe.GetString(slice, skip, slice.Length - skip);
            var startOffset = tailTruncated ? from + skip : _startOffset;
            string? modePrefix = null;
            if (truncated)
            {
                // Capture state at the first replayed byte, not the end of the stream. Later
                // mode changes in the retained slice must still execute in their original order.
                var modes = _modesAtStart.Copy();
                TrackRange(modes, _startOffset, from + skip);
                modePrefix = modes.Prefix();
            }

            return (text, startOffset, validEnd, truncated, modePrefix);
        }
    }

    private void TrackRange(TerminalModeTracker modes, long start, long end)
    {
        var length = (int)(end - start);
        var pos = (int)(start % _buffer.Length);
        var first = Math.Min(length, _buffer.Length - pos);
        modes.Consume(_buffer.AsSpan(pos, first));
        modes.Consume(_buffer.AsSpan(0, length - first));
    }

    private long GetValidUtf8EndOffsetLocked()
    {
        var available = (int)Math.Min(_endOffset - _startOffset, 4);
        if (available <= 0)
        {
            return _endOffset;
        }

        Span<byte> tail = stackalloc byte[available];
        ReadRange(_endOffset - available, tail);
        var incomplete = CountTrailingIncompleteUtf8Bytes(tail);
        var validEnd = _endOffset - incomplete;
        return validEnd < _startOffset ? _startOffset : validEnd;
    }

    private static int CountLeadingContinuationBytes(ReadOnlySpan<byte> slice)
    {
        var skip = 0;
        while (skip < slice.Length && skip < 3 && (slice[skip] & 0xC0) == 0x80)
        {
            skip++;
        }

        return skip;
    }

    private void WriteAt(long offset, ReadOnlySpan<byte> data)
    {
        var capacity = _buffer.Length;
        var pos = (int)(offset % capacity);
        var first = Math.Min(data.Length, capacity - pos);
        data[..first].CopyTo(_buffer.AsSpan(pos, first));
        if (first < data.Length)
        {
            data[first..].CopyTo(_buffer.AsSpan(0, data.Length - first));
        }
    }

    private void ReadRange(long offset, Span<byte> destination)
    {
        var capacity = _buffer.Length;
        var pos = (int)(offset % capacity);
        var first = Math.Min(destination.Length, capacity - pos);
        _buffer.AsSpan(pos, first).CopyTo(destination[..first]);
        if (first < destination.Length)
        {
            _buffer.AsSpan(0, destination.Length - first).CopyTo(destination[first..]);
        }
    }
}
