using DfoServer.GameWorld.Channels;
using DfoServer.GameWorld.Towns;

namespace DfoServer.Game.Pvp;

internal sealed record StreetPeer(ushort Id, int Connection, long Epoch, ChannelIdentity Channel,
    Location Position, bool Available)
{
    public bool SameSelection(StreetPeer other) => Id == other.Id && Connection == other.Connection && Epoch == other.Epoch;
    public bool SameArea(StreetPeer other) => Channel == other.Channel && Position.Town == other.Position.Town &&
        Position.Area == other.Position.Area;
}

internal sealed record StreetInvite(StreetPeer From, StreetPeer To, byte Mode, uint Token, DateTimeOffset Expires,
    CancellationToken OriginStop, Func<bool>? NotifyRefused);
internal sealed record StreetMember(StreetPeer Peer, byte Slot, byte Team);
internal sealed record StreetDefeat(StreetMember Loser, StreetMember Winner, DateTimeOffset At);
internal enum StreetReturnResult { Reject, AckOnly, Rebuild }
internal sealed record StreetReturnReceipt(Guid AssaultId, StreetPeer Peer);
internal enum StreetStage { Created, Loading, Started, Finished }
internal sealed record StreetMatch(Guid Id, byte Mode, Location Position, StreetMember A, StreetMember B)
{
    volatile StreetStage stage;
    public StreetStage Stage => stage;
    public StreetDefeat? PendingDefeat { get; private set; }
    public bool DefeatConfirmed { get; private set; }
    public bool DefeatDeferred { get; private set; }
    // 新连接可能在旧连接的清理回调之前就完成补交，不能用队列当下是否仍有记录判定能否解绑。
    internal volatile bool DefeatRecorded;
    public bool Published { get; private set; }
    byte loaded;

    // 调用方按场串行处理标记和双端入队，保持 S2 的场次引用不变。
    public bool CompleteLoad(StreetMember member)
    {
        if (Stage is StreetStage.Started or StreetStage.Finished || (member != A && member != B)) return false;
        byte bit = (byte)(1 << member.Slot);
        if ((loaded & bit) != 0) return false;
        loaded |= bit;
        stage = loaded == 3 ? StreetStage.Started : StreetStage.Loading;
        return true;
    }

    internal StreetDefeat? ReportDeath(StreetMember sender, byte killer, DateTimeOffset now)
    {
        if (Published || (sender != A && sender != B)) return null;
        var winner = sender == A ? B : A;
        if (killer != byte.MaxValue && killer != winner.Slot) return null;
        if (Stage == StreetStage.Finished) return PendingDefeat?.Loser == sender ? PendingDefeat : null;
        if (Stage != StreetStage.Started) return null;
        PendingDefeat = new(sender, winner, now);
        stage = StreetStage.Finished;
        return PendingDefeat;
    }

    internal void Evade() => stage = StreetStage.Finished;
    internal void DeferDefeat() => DefeatDeferred = true;
    internal void ConfirmDefeat(StreetDefeat defeat)
    {
        if (!ReferenceEquals(defeat, PendingDefeat)) throw new InvalidOperationException("街头处罚与待办不一致");
        DefeatConfirmed = true;
    }
    internal void ConfirmDeathPublished()
    {
        if (Stage != StreetStage.Finished || PendingDefeat != null && !DefeatConfirmed && !DefeatDeferred)
            throw new InvalidOperationException("街头结算尚未确认");
        Published = true;
    }
}
internal sealed record StreetAnswer(StreetInvite Invite, StreetMatch? Match);
internal sealed record StreetLink(StreetMatch Match, StreetMember Member, uint Token, Func<bool> Current, Action? Detach = null);
