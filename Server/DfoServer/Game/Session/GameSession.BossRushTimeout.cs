using DfoServer.Game.Dungeons;

namespace DfoServer.Game.Session;

internal sealed record BossRushTimeoutRun(SinglePlayerDungeonRun Run, long SelectionEpoch, BossRushRunState Rush);
internal sealed record BossRushTimeoutReport(FormalDungeonReceipt Receipt, byte Rank, int Score, bool ZeroDeaths,
    bool ResultPublished);

internal sealed partial class GameSession
{
    internal Func<BossRushTimeoutRun, Task>? BossRushTimeoutArrived { get; set; }

    BossRushTimeoutRun? DueBossRush()
    {
        if (!Ready || Phase is not (SessionPhase.Dungeon or SessionPhase.Settlement) ||
            formalDungeon is not { Entry.IsBossRush: true, BossRush: { } rush } dungeon ||
            dungeon.Ground.HasPendingOperation || dungeon.HasPendingFatigue || HasPendingFormalCard ||
            pendingQuestCompletion is not null || HasPendingQuestScene || dungeon.Run.HasPendingDeath ||
            dungeon.Run.HasPendingSettlement) return null;
        return dungeon.BossRushTimeoutExpired || (dungeon.Run.Phase == SinglePlayerDungeonPhase.Dungeon &&
            rush.RemainMilliseconds(dungeon.StartedTimestamp) == 0)
            ? new(dungeon.Run, SelectionEpoch, rush) : null;
    }

    internal BossRushTimeoutRun? CaptureBossRushTimeout()
    {
        try
        {
            return owner.Execute(() => formalDungeon is { BossRushTimeoutNoticePublished: false,
                BossRushTimeoutResultPublished: false } ? DueBossRush() : null);
        }
        catch (InvalidOperationException) when (!owner.IsCurrent) { return null; }
    }

    internal bool IsCurrentBossRushTimeout(BossRushTimeoutRun expected) => CaptureBossRushTimeout() == expected;

    FormalDungeonReceipt? CompleteTimeout(BossRushTimeoutRun timeout)
    {
        var dungeon = formalDungeon!;
        if (!dungeon.BossRushTimeoutExpired)
        {
            if (timeout.Run.CompleteBossRushTimeout(timeout.Run.Snapshot.Identity).Outcome != DungeonRunOutcome.Accepted)
                return null;
            dungeon.BossRushTimeoutExpired = true;
            dungeon.ClearTimeMilliseconds = checked((uint)timeout.Rush.TimeoutMilliseconds);
            SetState(SessionPhase.Settlement);
        }
        return FormalReceipt();
    }

    internal FormalDungeonReceipt? ExpireBossRushTimeout(BossRushTimeoutRun expected) => owner.Execute(() =>
        IsCurrentBossRushTimeout(expected) ? CompleteTimeout(expected) : null);

    internal void ConfirmBossRushTimeoutNotice(FormalDungeonReceipt receipt) => owner.Execute(() =>
    {
        if (formalDungeon is { BossRushTimeoutExpired: true } dungeon && CanPublishDungeonSettlement(receipt))
            dungeon.BossRushTimeoutNoticePublished = true;
        return true;
    });

    internal void ConfirmBossRushTimeoutResult(FormalDungeonReceipt receipt) => owner.Execute(() =>
    {
        if (formalDungeon is { BossRushTimeoutExpired: true } dungeon && CanPublishDungeonSettlement(receipt))
            dungeon.BossRushTimeoutResultPublished = true;
        return true;
    });

    internal BossRushTimeoutReport? CompleteBossRushTimeoutForReport() => owner.Execute<BossRushTimeoutReport?>(() =>
    {
        if (DueBossRush() is not { } timeout || CompleteTimeout(timeout) is not { } receipt) return null;
        return new(receipt, timeout.Rush.Rank, timeout.Rush.Score,
            timeout.Run.ClearFact!.ConfirmedDeathEvents.Count == 0, formalDungeon!.BossRushTimeoutResultPublished);
    });

    // 当日（UTC+8 06:00 日界）该角色灵魂之冢已领取的最高段位；0 表示今天还没领过。
    // 通关 rank 会一次领掉 1..rank 全部未领段位，所以当日已领段位是 1..max 连续前缀。
    internal byte BossRushClaimedRankToday() => owner.Execute(() =>
    {
        if (!Ready || Selected is not { } selected) return (byte)0;
        int day = DungeonIncountPolicy.Period((timeProvider ?? TimeProvider.System).GetUtcNow()).Day;
        byte rank = repository.LoadBossRushClaimedRank(owner, selected.Id, day);
        return rank <= 4 ? rank : (byte)0;
    });
}
