using DfoServer.Game.Party;
using DfoServer.Game.Dungeons;
using DfoServer.GameWorld.Dungeons;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    // 队伍投影可能在其他账号的提交边界内执行，仅读本人已发布的不可变次数快照。
    sealed record DailyView<T>(ushort Character, long Epoch, int Day, T Value);
    volatile DailyView<uint>? partyDaybreak;
    volatile DailyView<AssaultDailyCounts>? partyAssault;

    internal (uint DaybreakUsed, byte Clears, byte Hidden) PartyDaily(ushort id)
    {
        var clock = timeProvider ?? TimeProvider.System;
        var daybreak = partyDaybreak;
        var assault = partyAssault;
        long epoch = SelectionEpoch;
        uint used = daybreak != null && daybreak.Character == id && daybreak.Epoch == epoch &&
            daybreak.Day == DungeonIncountPolicy.Period(clock.GetUtcNow()).Day ? daybreak.Value : 0u;
        var counts = assault != null && assault.Character == id && assault.Epoch == epoch &&
            assault.Day == AssaultModeEntryPolicy.DayKey(clock.GetLocalNow()) ? assault.Value : default;
        return (used, (byte)Math.Clamp(counts.Clears, 0, AssaultModeCatalog.DailyClearLimit),
            (byte)Math.Clamp(counts.Hidden, 0, AssaultModeCatalog.DailyHiddenLimit));
    }

    // 沿用原单人队伍的会话门禁；共享队伍服务在账号提交边界内复核。
    internal bool CanChangeTownParty => Ready && Phase == SessionPhase.Town && Selected is not null && pendingRental is null && pvpMatching is null &&
        !HasPendingTownQuestCommit && !HasActiveDungeonContinuation && !HasPendingQuestReplay && !HasPendingFormalCard &&
        !Strongway2019BlocksTownActions;
    PartyEndpoint? partyEndpoint;
    long partyMembershipVersion;
    internal long PartyMembershipVersion => Volatile.Read(ref partyMembershipVersion);
    internal long AdvancePartyMembership() => Interlocked.Increment(ref partyMembershipVersion);
    public uint PeerAccount { get; private set; }
    public PartyEndpoint? PartyEndpoint => Volatile.Read(ref partyEndpoint);
    public void SetPeerAccount(uint value) => owner.Execute(() => { PeerAccount = value; return true; });
    public void SetPartyEndpoint(PartyEndpoint value) => owner.Execute(() => { Volatile.Write(ref partyEndpoint, value); return true; });
    public Action<PartyNotice>? PartyNoticeArrived { get; set; }
    public Func<bool>? HasMultiplePartyMembers { get; set; }
    public Func<PartySnapshot?>? CurrentParty { get; set; }
}
