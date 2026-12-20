using System.Buffers;
using System.Globalization;
using System.Text;

namespace KanbanShift.Modules.Terminals;

/// <summary>
/// Tracks the modes in the discarded part of a PTY stream. Only replay known mode controls,
/// never arbitrary OSC payloads or device queries. Retain bounded parser state across chunks.
/// </summary>
internal sealed class TerminalModeTracker
{
    private const byte Escape = 0x1b;
    private static readonly SearchValues<byte> RegionParameters = SearchValues.Create("0123456789;"u8);
    private readonly List<(int Key, string Sequence)> _modes = [];
    private readonly byte[] _pending = new byte[128];
    private int _length;

    public TerminalModeTracker Copy()
    {
        var copy = new TerminalModeTracker { _length = _length };
        copy._modes.AddRange(_modes);
        _pending.AsSpan(0, _length).CopyTo(copy._pending);
        return copy;
    }

    public void Consume(ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            if (_length == 0)
            {
                var index = data.IndexOf(Escape);
                if (index < 0)
                {
                    return;
                }

                data = data[index..];
            }

            var value = data[0];
            data = data[1..];
            if (value == Escape)
            {
                _pending[0] = Escape;
                _length = 1;
            }
            else if (_length == 1)
            {
                if (value == '[')
                {
                    _pending[_length++] = value;
                    continue;
                }

                if (value is (byte)'=' or (byte)'>')
                {
                    Remember(-1, value == '=' ? "\x1b=" : "\x1b>");
                }
                else if (value == 'c')
                {
                    _modes.Clear();
                }

                _length = 0;
            }
            else if (value is >= 0x40 and <= 0x7e)
            {
                FinishCsi(_pending.AsSpan(2, _length - 2), (char)value);
                _length = 0;
            }
            else if (value is >= 0x30 and <= 0x3f && _length < _pending.Length)
            {
                _pending[_length++] = value;
            }
            else
            {
                _length = 0;
            }
        }
    }

    public string Prefix()
    {
        var prefix = new StringBuilder();
        foreach (var mode in _modes)
        {
            prefix.Append(mode.Sequence);
        }

        // The retained tail may itself start in the middle of a control.
        return prefix.Append(Encoding.ASCII.GetString(_pending, 0, _length)).ToString();
    }

    private void FinishCsi(ReadOnlySpan<byte> parameters, char final)
    {
        if (final is 'h' or 'l' && parameters.StartsWith("?"u8))
        {
            foreach (var part in parameters[1..].Split((byte)';'))
            {
                if (int.TryParse(parameters[1..][part], CultureInfo.InvariantCulture, out var mode)
                    && mode is 1 or 6 or 7 or 12 or 25 or 47 or 1000 or 1002 or 1003 or 1004 or 1005 or 1006 or 1015 or 1047 or 1049 or 2004)
                {
                    Remember(mode, $"\x1b[?{mode}{final}");
                }
            }
        }
        else if (final == 'r' && parameters.IndexOfAnyExcept(RegionParameters) < 0)
        {
            Remember(-2, $"\x1b[{Encoding.ASCII.GetString(parameters)}r");
        }
        else if (final is 'm' or 'u' && parameters.StartsWith(">"u8))
        {
            Remember(final == 'u' ? -3 : -4, $"\x1b[{Encoding.ASCII.GetString(parameters)}{final}");
        }
    }

    private void Remember(int key, string sequence)
    {
        // Keep last-write order for mutually exclusive modes such as mouse tracking protocols.
        var index = _modes.FindIndex(mode => mode.Key == key);
        if (index >= 0)
        {
            _modes.RemoveAt(index);
        }

        _modes.Add((key, sequence));
    }
}
