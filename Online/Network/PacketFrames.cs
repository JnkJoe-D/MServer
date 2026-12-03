using System.Buffers.Binary;
using GameServer.Network;
using Google.Protobuf;

namespace MServer.Online;

internal static class PacketFrames
{
    public static byte[] Encode(ushort messageId, uint sequence, IMessage message)
    {
        var payload = message.ToByteArray();
        var frame = new byte[GamePackage.HeaderSize + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, frame.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4), messageId);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(6), sequence);
        payload.CopyTo(frame, GamePackage.HeaderSize);
        return frame;
    }

    public static bool TryReadHeader(ReadOnlySpan<byte> frame, out ushort id, out uint sequence)
    {
        id = 0;
        sequence = 0;
        if (frame.Length < GamePackage.HeaderSize ||
            BinaryPrimitives.ReadInt32LittleEndian(frame) != frame.Length)
            return false;
        id = BinaryPrimitives.ReadUInt16LittleEndian(frame[4..]);
        sequence = BinaryPrimitives.ReadUInt32LittleEndian(frame[6..]);
        return true;
    }
}
