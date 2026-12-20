using System.Buffers;
using System.Text;
using KanbanShift.Modules.Terminals.Contracts;

namespace KanbanShift.Modules.Terminals;

internal sealed class TerminalOutputBuffer(string terminalId)
{
    private static readonly Encoding Utf8Safe = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
    private readonly Lock _lock = new();
    private readonly StringBuilder _pending = new();
    private long _pendingStartOffset = -1;
    private long _pendingEndOffset;
    private readonly byte[] _utf8Tail = new byte[3];
    private int _utf8TailLength;
    private long _lastRawEndOffset;

    public int PendingLength
    {
        get
        {
            lock (_lock)
            {
                return _pending.Length;
            }
        }
    }

    public bool Append(ReadOnlySpan<byte> bytes, long chunkStart, long chunkEnd)
    {
        lock (_lock)
        {
            _lastRawEndOffset = chunkEnd;
            var prevTailLength = _utf8TailLength;
            var totalLength = prevTailLength + bytes.Length;
            byte[]? rentedBytes = null;
            ReadOnlySpan<byte> combined;
            if (prevTailLength == 0)
            {
                combined = bytes;
            }
            else
            {
                rentedBytes = ArrayPool<byte>.Shared.Rent(totalLength);
                _utf8Tail.AsSpan(0, prevTailLength).CopyTo(rentedBytes);
                bytes.CopyTo(rentedBytes.AsSpan(prevTailLength));
                combined = rentedBytes.AsSpan(0, totalLength);
            }

            try
            {
                var newTailLength = ScrollbackRingBuffer.CountTrailingIncompleteUtf8Bytes(combined);
                var completeLength = combined.Length - newTailLength;
                if (newTailLength > 0)
                {
                    combined[completeLength..].CopyTo(_utf8Tail);
                }

                _utf8TailLength = newTailLength;
                if (completeLength <= 0)
                {
                    return false;
                }

                var completeBytes = combined[..completeLength];
                var maxChars = Utf8Safe.GetMaxCharCount(completeLength);
                var rentedChars = ArrayPool<char>.Shared.Rent(maxChars);
                try
                {
                    var charCount = Utf8Safe.GetChars(completeBytes, rentedChars);
                    if (charCount <= 0)
                    {
                        return false;
                    }

                    var validStart = chunkStart - prevTailLength;
                    var validEnd = chunkEnd - newTailLength;
                    if (_pendingStartOffset < 0)
                    {
                        _pendingStartOffset = validStart;
                    }

                    _pending.Append(rentedChars, 0, charCount);
                    _pendingEndOffset = validEnd;
                    return true;
                }
                finally
                {
                    ArrayPool<char>.Shared.Return(rentedChars);
                }
            }
            finally
            {
                if (rentedBytes is not null)
                {
                    ArrayPool<byte>.Shared.Return(rentedBytes);
                }
            }
        }
    }

    public TerminalOutputChunk? Drain(bool flushDecoderTail)
    {
        lock (_lock)
        {
            if (flushDecoderTail && _utf8TailLength > 0)
            {
                var tailText = Utf8Safe.GetString(_utf8Tail, 0, _utf8TailLength);
                if (tailText.Length > 0)
                {
                    if (_pendingStartOffset < 0)
                    {
                        _pendingStartOffset = _lastRawEndOffset - _utf8TailLength;
                    }

                    _pending.Append(tailText);
                    _pendingEndOffset = _lastRawEndOffset;
                }

                _utf8TailLength = 0;
            }

            if (_pending.Length == 0)
            {
                return null;
            }

            var data = _pending.ToString();
            var start = _pendingStartOffset < 0 ? 0 : _pendingStartOffset;
            var end = _pendingEndOffset;
            _pending.Clear();
            _pendingStartOffset = -1;
            return new TerminalOutputChunk(terminalId, data, start, end);
        }
    }
}
