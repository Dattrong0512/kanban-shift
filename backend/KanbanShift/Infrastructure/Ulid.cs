using System.Security.Cryptography;

namespace KanbanShift.Infrastructure;

/// <summary>ULID (P-3): 48-bit Unix ms timestamp + 80-bit randomness, Crockford Base32, 26 chars, sortable by time.</summary>
public static class Ulid
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public static string NewUlid() => NewUlid(DateTimeOffset.UtcNow);

    public static string NewUlid(DateTimeOffset time)
    {
        Span<byte> bytes = stackalloc byte[16];
        var ms = (ulong)time.ToUnixTimeMilliseconds();
        for (var i = 5; i >= 0; i--)
        {
            bytes[i] = (byte)(ms & 0xFF);
            ms >>= 8;
        }
        RandomNumberGenerator.Fill(bytes[6..]);
        return Encode(bytes);
    }

    private static string Encode(ReadOnlySpan<byte> b)
    {
        // 128 bits -> 26 chars of 5 bits (first char carries 3 bits).
        Span<char> c = stackalloc char[26];
        var hi = ((UInt128)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(b) << 64)
                 | System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(b[8..]);
        for (var i = 25; i >= 0; i--)
        {
            c[i] = Alphabet[(int)(hi & 0x1F)];
            hi >>= 5;
        }
        return new string(c);
    }

    public static long TimestampMs(string ulid)
    {
        ArgumentException.ThrowIfNullOrEmpty(ulid);
        if (ulid.Length != 26)
        {
            throw new FormatException("ULID must be 26 characters.");
        }

        long ms = 0;
        for (var i = 0; i < 10; i++)
        {
            var v = Alphabet.IndexOf(char.ToUpperInvariant(ulid[i]));
            if (v < 0)
            {
                throw new FormatException("Invalid ULID character.");
            }

            ms = (ms << 5) | (uint)v;
        }
        return ms;
    }
}
