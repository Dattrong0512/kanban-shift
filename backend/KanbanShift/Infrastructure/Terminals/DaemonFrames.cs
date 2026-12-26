using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;

namespace KanbanShift.Infrastructure.Terminals;

/// <summary>One frame of the daemon protocol: <c>u32 length, u8 type, body</c>.</summary>
internal readonly record struct DaemonFrame(byte Type, byte[] Body)
{
    public const byte Json = 0;
    public const byte Output = 1;
    public const byte Input = 2;

    private const int MaxLength = 8 * 1024 * 1024;

    public JsonObject ReadJson() =>
        JsonNode.Parse(Body) as JsonObject ?? throw new InvalidDataException("The terminal daemon sent a frame that is not an object.");

    /// <summary>The parts of an output frame: session id, offset of the first byte, bytes.</summary>
    public (string SessionId, long Offset, ReadOnlyMemory<byte> Bytes) ReadOutput()
    {
        var idLength = Body.Length > 0 ? Body[0] : 0;
        var header = 1 + idLength + sizeof(ulong);
        if (idLength == 0 || Body.Length < header)
        {
            throw new InvalidDataException("The terminal daemon sent a broken output frame.");
        }

        var id = Encoding.ASCII.GetString(Body, 1, idLength);
        var offset = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(Body.AsSpan(1 + idLength)));
        return (id, offset, Body.AsMemory(header));
    }

    public static byte[] EncodeJson(JsonObject message) => Encode(Json, Encoding.UTF8.GetBytes(message.ToJsonString()));

    public static byte[] EncodeInput(string sessionId, ReadOnlySpan<byte> bytes)
    {
        var id = Encoding.ASCII.GetBytes(sessionId);
        var body = new byte[1 + id.Length + bytes.Length];
        body[0] = checked((byte)id.Length);
        id.CopyTo(body, 1);
        bytes.CopyTo(body.AsSpan(1 + id.Length));
        return Encode(Input, body);
    }

    /// <summary>Null when the other side closed the connection between two frames.</summary>
    public static async Task<DaemonFrame?> ReadAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[5];
        var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        if (read == 0)
        {
            return null;
        }

        if (read < header.Length)
        {
            throw new EndOfStreamException();
        }

        var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length is < 1 or > MaxLength)
        {
            throw new InvalidDataException("The terminal daemon sent a frame of a wrong size.");
        }

        var body = new byte[length - 1];
        await stream.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        return new DaemonFrame(header[4], body);
    }

    private static byte[] Encode(byte type, ReadOnlySpan<byte> body)
    {
        if (body.Length >= MaxLength)
        {
            throw new InvalidDataException("This is too large for the terminal daemon.");
        }

        var frame = new byte[5 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)body.Length + 1);
        frame[4] = type;
        body.CopyTo(frame.AsSpan(5));
        return frame;
    }
}
