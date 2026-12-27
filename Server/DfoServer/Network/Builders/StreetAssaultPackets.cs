using DfoServer.Game.Pvp;

namespace DfoServer.Network.Builders;

internal static class StreetAssaultPackets
{
    public static byte[] Price() => [1, 0, 0, 0, 0];

    public static (NotiPacketType Type, byte[] Body)[] Close(StreetMatch match, byte stamina)
    {
        List<(NotiPacketType, byte[])> frames = [];
        if (match.PendingDefeat is { } defeat)
        {
            ushort id = defeat.Loser.Peer.Id;
            frames.Add((NotiPacketType.DIE_ASSAULT_PLAYER, [(byte)id, (byte)(id >> 8)]));
            frames.Add((NotiPacketType.END_ASSAULT, [1, defeat.Winner.Team, 0, 0]));
        }
        else frames.Add((NotiPacketType.END_ASSAULT, [0]));
        frames.Add((NotiPacketType.CLOSE_ASSAULT, [stamina]));
        frames.Add((NotiPacketType.USER_STATE, TownPackets.ActorState(match.A.Peer.Id)));
        frames.Add((NotiPacketType.USER_STATE, TownPackets.ActorState(match.B.Peer.Id)));
        return frames.ToArray();
    }

    // 客户端 0237DDF0 读 u16 角色 id，按 id 找到槽位再置已加载；不是槽号。
    public static byte[] Loaded(StreetMember member) => [(byte)member.Peer.Id, (byte)(member.Peer.Id >> 8)];
    public static byte[] Hp(ushort actor, ReadOnlySpan<byte> percent) => [(byte)actor, (byte)(actor >> 8), ..percent];

    // 客户端 0238D0D0 的读取序：u32、城镇、区域、模式（与 13 比较）、x、y、人数、
    // 每项（槽、队伍、角色 id）、尾计数。u32 只存进场景对象 +8，从未被读，写 0。
    public static byte[] Move(StreetMatch match) => SocialPackets.Build(w =>
    {
        var p = match.Position;
        w.Write(0u);
        w.Write(p.Town); w.Write(p.Area); w.Write(match.Mode == 13 ? (byte)4 : match.Mode);
        w.Write(p.X); w.Write(p.Y);
        w.Write((byte)2);
        foreach (var member in new[] { match.A, match.B })
        {
            w.Write(member.Slot); w.Write(member.Team); w.Write(member.Peer.Id);
        }
        w.Write((byte)0);
    });
    // 443/444 暂用通用 peer 布局，邀请模式原样保留，不在这里做移动模式转换。
    public static byte[] Peer(ushort actor, byte mode, uint value) => PartyPackets.Peer(actor, mode, value);

    // ACK10 模式 4/13 在 023645FD 还读一个 u32；错误 133 在 03B36FBC 关闭等待窗并提示拒绝，未用该值。
    public static byte[] RequestFailure(ushort error, byte mode) => [.. PartyPackets.Failure(error, mode), 0, 0, 0, 0];
}
