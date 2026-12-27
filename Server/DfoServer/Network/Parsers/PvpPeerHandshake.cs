using System.Buffers.Binary;

namespace DfoServer.Network.Parsers;

internal static class PvpPeerHandshake
{
    // 调用方已经核验房间、成员令牌和真实席位。只改一个完整的无序 CHECK_CONNECT。
    internal static void Normalize(Span<byte> wire, byte seat, ushort actor)
    {
        Span<byte> plain = stackalloc byte[5];
        if (!ReadInitial(wire, plain, out ushort uid) || uid != actor || wire[7] != seat) return;
        plain[0] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(wire[12..], GameFrame.Crc(plain));
        NativeGameplayRecords.Transform(plain, true);
        plain.CopyTo(wire[16..]);
    }

    internal static ushort InitialActor(ReadOnlySpan<byte> wire) =>
        ReadInitial(wire, stackalloc byte[5], out ushort uid) ? uid : (ushort)0;

    static bool ReadInitial(ReadOnlySpan<byte> wire, Span<byte> plain, out ushort uid)
    {
        uid = 0;
        if (wire.Length != 21 || wire[0] != 2 || BinaryPrimitives.ReadUInt16LittleEndian(wire[5..]) != 12 ||
            wire[7] > 7 || wire[9] != 1 || BinaryPrimitives.ReadUInt16LittleEndian(wire[10..]) != (ushort)UdpPacketType.CHECK_CONNECT)
            return false;
        wire[16..].CopyTo(plain);
        NativeGameplayRecords.Transform(plain, false);
        if (plain[0] != 3 || plain[1] != wire[7] || GameFrame.Crc(plain) != BinaryPrimitives.ReadUInt32LittleEndian(wire[12..]))
            return false;
        uid = BinaryPrimitives.ReadUInt16LittleEndian(plain[2..]);
        return true;
    }
}
