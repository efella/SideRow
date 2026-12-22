using System.Buffers.Binary;
using System.Text;

namespace WatchTogether.Desktop;

internal enum DiscordIpcOpcode
{
    Handshake = 0,
    Frame = 1,
    Close = 2,
    Ping = 3,
    Pong = 4
}

internal readonly record struct DiscordIpcMessage(DiscordIpcOpcode Opcode, byte[] Payload);

internal static class DiscordIpcFrame
{
    public const int HeaderSize = 8;
    public const int MaxPayloadBytes = 1_048_576;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static byte[] Encode(DiscordIpcOpcode opcode, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayloadBytes)
            throw new ArgumentOutOfRangeException(nameof(payload), $"IPC payload exceeds {MaxPayloadBytes} bytes.");

        var buffer = new byte[HeaderSize + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, 4), (int)opcode);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4, 4), payload.Length);
        payload.CopyTo(buffer.AsSpan(HeaderSize));
        return buffer;
    }

    public static byte[] EncodeJson(DiscordIpcOpcode opcode, string json) =>
        Encode(opcode, Utf8NoBom.GetBytes(json));

    public static async ValueTask WriteAsync(
        Stream stream,
        DiscordIpcOpcode opcode,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct)
    {
        if (payload.Length > MaxPayloadBytes)
            throw new ArgumentOutOfRangeException(nameof(payload), $"IPC payload exceeds {MaxPayloadBytes} bytes.");

        var frame = Encode(opcode, payload.Span);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async ValueTask<DiscordIpcMessage?> ReadAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[HeaderSize];
        var read = await ReadHeaderAsync(stream, header, ct).ConfigureAwait(false);
        if (!read)
            return null;

        var opcodeValue = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
        if (length < 0 || length > MaxPayloadBytes)
            throw new InvalidDataException($"Invalid Discord IPC frame length: {length}.");

        var payload = length == 0 ? [] : new byte[length];
        if (length > 0)
            await ReadExactAsync(stream, payload, ct).ConfigureAwait(false);

        return new DiscordIpcMessage((DiscordIpcOpcode)opcodeValue, payload);
    }

    private static async ValueTask<bool> ReadHeaderAsync(Stream stream, byte[] header, CancellationToken ct)
    {
        var offset = 0;
        while (offset < HeaderSize)
        {
            var n = await stream.ReadAsync(header.AsMemory(offset, HeaderSize - offset), ct).ConfigureAwait(false);
            if (n == 0)
            {
                if (offset == 0)
                    return false;
                throw new EndOfStreamException("Unexpected EOF in Discord IPC header.");
            }
            offset += n;
        }
        return true;
    }

    private static async ValueTask ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n == 0)
                throw new EndOfStreamException("Unexpected EOF in Discord IPC payload.");
            offset += n;
        }
    }
}
