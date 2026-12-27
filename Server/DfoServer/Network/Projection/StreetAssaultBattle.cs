using DfoServer.Game.Pvp;
using DfoServer.Network.Builders;

namespace DfoServer.Network.Projection;

// 每场只持有 S2 已经发布的端点和两条带身份守卫的发送队列，不重新分配中继。
internal sealed class StreetAssaultBattle(StreetMatch match, byte[] endpoints, Func<bool> current,
    Func<ushort, byte[], string, Func<bool>, bool> postA, Func<ushort, byte[], string, Func<bool>, bool> postB,
    Func<StreetMember, byte?>? stamina = null, Func<StreetMember, bool>? canClose = null)
{
    internal readonly object Gate = new();
    bool committing;
    readonly int[] queued = new int[2];

    internal bool ReportDeath(StreetMember sender, byte killer, DateTimeOffset now, Func<StreetDefeat, bool> commit)
    {
        StreetDefeat defeat;
        lock (Gate)
        {
            if (committing || match.DefeatDeferred || !current() && match.PendingDefeat == null ||
                match.ReportDeath(sender, killer, now) is not { } pending) return false;
            if (match.DefeatConfirmed) return Publish();
            defeat = pending;
            committing = true;
        }

        // SQLite 忙锁由分发层重试同一条 147。只交还执行权，保留首次上报的败者和截止时间基准。
        bool accepted = false;
        try { accepted = commit(defeat); }
        finally
        {
            lock (Gate)
            {
                committing = false;
                if (accepted) match.ConfirmDefeat(defeat);
            }
        }
        lock (Gate) return accepted && Publish();
    }

    internal bool DetachPending(StreetMember offline)
    {
        lock (Gate)
        {
            if (committing || !match.DefeatRecorded || match.PendingDefeat?.Loser != offline || match.DefeatConfirmed) return false;
            match.DeferDefeat();
            return Publish();
        }
    }

    internal bool Evade()
    {
        lock (Gate)
        {
            if (match.PendingDefeat != null && !match.DefeatConfirmed && !match.DefeatDeferred) return false;
            match.Evade();
            return Publish();
        }
    }

    bool Publish()
    {
        if (match.Published) return true;
        if (stamina == null || canClose == null) throw new InvalidOperationException("街头关闭缺少接收者状态");
        bool Send(StreetMember member, Func<ushort, byte[], string, Func<bool>, bool> post)
        {
            bool Guard() => canClose(member);
            if (!Guard() || stamina(member) is not { } percent) return true;
            var frames = StreetAssaultPackets.Close(match, percent);
            ref int next = ref queued[member.Slot];
            for (; next < frames.Length; next++)
            {
                var frame = frames[next];
                if (!post((ushort)frame.Type, frame.Body, "street_close", Guard)) return !Guard();
            }
            return true;
        }
        // 一边断线/队列失败也要尝试另一边；失败重试从未入队的帧继续。
        if (!(Send(match.A, postA) & Send(match.B, postB))) return false;
        match.ConfirmDeathPublished();
        return true;
    }

    bool Both(NotiPacketType type, byte[] body) =>
        postA((ushort)type, body, "street_battle", current) && postB((ushort)type, body, "street_battle", current);

    // false 仅表示入队失败，交给入口回收该场；重复/过时上报无副作用。
    internal bool Report(StreetMember sender, Packet request)
    {
        lock (Gate)
        {
            if (!current() || (sender != match.A && sender != match.B)) return true;
            switch ((CmdPacketType)request.Opcode)
            {
                case CmdPacketType.CONNECT_P2P_ASSAULT:
                    return true; // 146 只是连接报告，不参与加载屏障。
                case CmdPacketType.COMPLETE_LOAD_ASSAULT when request.Body.Length == 0:
                    if (!match.CompleteLoad(sender)) return true;
                    if (match.Stage == StreetStage.Loading)
                        return Both(NotiPacketType.COMPLETE_LOAD_ASSAULT, StreetAssaultPackets.Loaded(sender));
                    return Both(NotiPacketType.COMPLETE_LOAD_ASSAULT, StreetAssaultPackets.Loaded(match.A)) &&
                        Both(NotiPacketType.COMPLETE_LOAD_ASSAULT, StreetAssaultPackets.Loaded(match.B)) &&
                        Both(NotiPacketType.USER_UDP_IP_PORT, endpoints) &&
                        Both(NotiPacketType.UDP_HOST, PartyPackets.Host(match.A.Slot)) &&
                        Both(NotiPacketType.START_ASSAULT, []);
                case CmdPacketType.CHANGE_HP when request.Body.Length == 4 && match.Stage == StreetStage.Started:
                    return Both(NotiPacketType.CHANGE_HP, StreetAssaultPackets.Hp(sender.Peer.Id, request.Body));
                default:
                    return true;
            }
        }
    }
}
