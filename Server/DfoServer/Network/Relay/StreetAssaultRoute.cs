using DfoServer.Game.Pvp;
using DfoServer.Network.Parsers;

namespace DfoServer.Network.Relay;

internal sealed class StreetAssaultRoute(StreetMatch match, Func<bool> current)
{
    internal StreetMatch Match => match;
    internal PartyRelayGroup Group => PartyRelayGroup.StreetAssault(match.Id);

    internal bool Allows(PartyRelayGroup group, StreetPeer from, StreetPeer to, ReadOnlySpan<byte> body)
    {
        if (group != Group || !current() || body.Length is 0 or > NativeGameplayRecords.MaximumLength) return false;
        var (sender, recipient) = from.Id == match.A.Peer.Id ? (match.A, match.B) : (match.B, match.A);
        if (!sender.Peer.SameSelection(from) || !recipient.Peer.SameSelection(to) || sender.Slot == recipient.Slot) return false;
        return TryRecords(body.ToArray(), sender, out _);
    }

    internal static bool PrepareNative(NativePacket packet, StreetLink from, StreetLink to)
    {
        if (packet.Kind != 1 || from.Token == 0 || to.Token == 0 || from.Token == to.Token ||
            packet.Association != from.Token || packet.Route != to.Token || !ReferenceEquals(from.Match, to.Match) ||
            !from.Current() || !to.Current()) return false;
        var match = from.Match;
        if (!(from.Member == match.A && to.Member == match.B || from.Member == match.B && to.Member == match.A) ||
            !TryRecords(packet.Body, from.Member, out var records)) return false;
        // 整帧逐条核验通过后才转换初查，避免部分改写含错槽记录的帧。
        int offset = 0;
        foreach (var row in records)
        {
            PvpPeerHandshake.Normalize(packet.Body.AsSpan(offset, row.Wire.Length), from.Member.Slot, from.Member.Peer.Id);
            offset += row.Wire.Length;
        }
        return true;
    }

    static bool TryRecords(byte[] body, StreetMember sender, out NativeGameplayRecord[] records)
    {
        records = [];
        try
        {
            records = NativeGameplayRecords.Read(body);
            if (records.Length == 0) return false;
            foreach (var row in records)
            {
                if (row.SourceSlot != sender.Slot) return false;
                ushort actor = PvpPeerHandshake.InitialActor(row.Wire.Span);
                if (actor != 0 && actor != sender.Peer.Id) return false;
            }
            return true;
        }
        catch (InvalidDataException) { return false; }
    }
}
