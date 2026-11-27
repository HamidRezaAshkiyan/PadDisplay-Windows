using System.Buffers.Binary;

namespace PadDisplay.Core;

public static class Frames
{
    public static byte[] Control(MessageType type, ReadOnlySpan<byte> json)
    {
        var buffer = new byte[1 + json.Length];
        buffer[0] = (byte)type;
        json.CopyTo(buffer.AsSpan(1));
        return buffer;
    }

    public static byte[] Video(bool keyframe, long timestampUnixMs, ReadOnlySpan<byte> annexB)
    {
        var buffer = new byte[10 + annexB.Length];
        buffer[0] = (byte)MessageType.Video;
        buffer[1] = keyframe ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(2), timestampUnixMs);
        annexB.CopyTo(buffer.AsSpan(10));
        return buffer;
    }

    public static byte[] Jpeg(long timestampUnixMs, ReadOnlySpan<byte> jpegBytes)
    {
        var buffer = new byte[9 + jpegBytes.Length];
        buffer[0] = (byte)MessageType.Jpeg;
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(1), timestampUnixMs);
        jpegBytes.CopyTo(buffer.AsSpan(9));
        return buffer;
    }

    public static byte[] Cursor(int x, int y, int hotX, int hotY, bool visible, byte[]? rgba, int width, int height)
    {
        var hasImage = rgba is { Length: > 0 };
        var size = 11 + (hasImage ? 4 + rgba!.Length : 0);
        var buffer = new byte[size];
        buffer[0] = (byte)MessageType.Cursor;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(1), (ushort)Math.Clamp(x, 0, 65535));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(3), (ushort)Math.Clamp(y, 0, 65535));
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(5), (short)Math.Clamp(hotX, short.MinValue, short.MaxValue));
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(7), (short)Math.Clamp(hotY, short.MinValue, short.MaxValue));
        buffer[9] = visible ? (byte)1 : (byte)0;
        buffer[10] = hasImage ? (byte)1 : (byte)0;
        if (hasImage)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(11), (ushort)width);
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(13), (ushort)height);
            rgba!.CopyTo(buffer.AsSpan(15));
        }
        return buffer;
    }

    public static byte[] Ping(long ticks)
    {
        var buffer = new byte[9];
        buffer[0] = (byte)MessageType.Ping;
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(1), ticks);
        return buffer;
    }

    public static byte[] Pong(long ticks, long serverUnixMs)
    {
        var buffer = new byte[17];
        buffer[0] = (byte)MessageType.Pong;
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(1), ticks);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(9), serverUnixMs);
        return buffer;
    }

    public static bool TryReadVideo(ReadOnlySpan<byte> payload, out bool keyframe, out long timestampUnixMs, out ReadOnlySpan<byte> annexB)
    {
        keyframe = false;
        timestampUnixMs = 0;
        annexB = default;
        if (payload.Length < 9)
        {
            return false;
        }
        keyframe = (payload[0] & 1) == 1;
        timestampUnixMs = BinaryPrimitives.ReadInt64LittleEndian(payload[1..]);
        annexB = payload[9..];
        return true;
    }

    public static bool TryReadJpeg(ReadOnlySpan<byte> payload, out long timestampUnixMs, out ReadOnlySpan<byte> jpegBytes)
    {
        timestampUnixMs = 0;
        jpegBytes = default;
        if (payload.Length < 8)
        {
            return false;
        }
        timestampUnixMs = BinaryPrimitives.ReadInt64LittleEndian(payload);
        jpegBytes = payload[8..];
        return true;
    }
}
