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
            if (data.Length >= capacity)
            {
                var kept = data[^capacity..];
                var newEnd = _endOffset + data.Length;
                var newStart = newEnd - capacity;
                WriteAt(newStart, kept);
                _startOffset = newStart;
                _endOffset = newEnd;
                return (chunkStart, _endOffset);
            }

            WriteAt(_endOffset, data);
            _endOffset += data.Length;
            if (_endOffset - _startOffset > capacity)
            {
                _startOffset = _endOffset - capacity;
            }

            return (chunkStart, _endOffset);
        }
    }

    public (string Text, long StartOffset, long EndOffset, bool Truncated) ReadSince(long? afterOffset)
    {
        lock (_lock)
        {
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
            else if (afterOffset.Value >= _endOffset)
            {
                return (string.Empty, _startOffset, _endOffset, false);
            }
            else
            {
                from = afterOffset.Value;
                truncated = false;
            }

            var length = (int)(_endOffset - from);
            if (length <= 0)
            {
                return (string.Empty, _startOffset, _endOffset, truncated);
            }

            var slice = new byte[length];
            ReadRange(from, slice);

            var skip = 0;
            if (from == _startOffset && _startOffset > 0)
            {
                // Skip up to 3 orphan UTF-8 continuation bytes left at the ring boundary after wraparound.
                while (skip < slice.Length && skip < 3 && (slice[skip] & 0xC0) == 0x80)
                {
                    skip++;
                }
            }

            var text = skip >= slice.Length
                ? string.Empty
                : Utf8Safe.GetString(slice, skip, slice.Length - skip);
            return (text, _startOffset, _endOffset, truncated);
        }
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
