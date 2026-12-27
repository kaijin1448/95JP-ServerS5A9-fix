using DfoServer.Game.Characters;
using DfoServer.Game.Pvp;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Inventory.Models;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using DfoServer.GameWorld.Characters;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    StreetLink? streetLink;
    StreetMatch? lastStreet;
    StreetReturnReceipt? streetReturn;
    internal Action? CancelStreetInvite { get; set; }
    internal Func<Character, Character[]>? StreetAreaPeers { get; set; }
    internal StreetLink? CurrentStreet => Volatile.Read(ref streetLink);
    internal bool BindStreet(StreetLink link)
    {
        if (Interlocked.CompareExchange(ref streetLink, link, null) != null) return false;
        Interlocked.Exchange(ref streetReturn, null);
        Volatile.Write(ref lastStreet, link.Match);
        return true;
    }
    internal void UnbindStreet(StreetLink link)
    {
        if (!ReferenceEquals(CurrentStreet, link)) return;
        if (link.Match.Published && CanReceiveStreetClose(link.Match, link.Member.Peer))
            Volatile.Write(ref streetReturn, new(link.Match.Id, link.Member.Peer));
        Interlocked.CompareExchange(ref streetLink, null, link);
    }

    internal StreetReturnResult StreetReturn(int connection, int length)
    {
        if (length != 0 || !Ready || Selected == null || Phase != SessionPhase.Town || CurrentStreet != null ||
            CurrentPvpArena != null) return StreetReturnResult.Reject;
        var receipt = Volatile.Read(ref streetReturn);
        if (receipt == null) return StreetReturnResult.AckOnly;
        if (receipt.Peer.Connection != connection || receipt.Peer.Id != Selected.Id || receipt.Peer.Epoch != SelectionEpoch ||
            Volatile.Read(ref lastStreet) is not { Published: true, Stage: StreetStage.Finished } match ||
            match.Id != receipt.AssaultId || (match.A.Peer != receipt.Peer && match.B.Peer != receipt.Peer))
            return StreetReturnResult.Reject;
        return ReferenceEquals(Interlocked.CompareExchange(ref streetReturn, null, receipt), receipt)
            ? StreetReturnResult.Rebuild : StreetReturnResult.Reject;
    }

    internal StreetMatch? LastStreet => Volatile.Read(ref lastStreet);

    void DetachStreet()
    {
        CancelStreetInvite?.Invoke();
        CancelStreetInvite = null;
        StreetAreaPeers = null;
        Volatile.Write(ref lastStreet, null);
        Interlocked.Exchange(ref streetReturn, null);
        CurrentStreet?.Detach?.Invoke();
    }

    internal bool CanReceiveStreetClose(StreetMatch match, StreetPeer peer) => owner.IsCurrent && Ready &&
        SelectionEpoch == peer.Epoch && Selected?.Id == peer.Id && ReferenceEquals(Volatile.Read(ref lastStreet), match) &&
        (CurrentStreet is not { } active || ReferenceEquals(active.Match, match));

    // 同一服务实例下跨连接保留固定处罚，不持有旧 Session、连接或场次。账号锁串行化原提交和重新选角。
    sealed record StreetDebt(Guid Match, long Until, long Before);
    static readonly ConditionalWeakTable<ICharacterRepository, ConcurrentDictionary<(string,ushort), StreetDebt>> debts = new();

    internal bool StageStreetDefeat(StreetLink link, StreetDefeat defeat) => owner.Execute(() =>
    {
        if (!ReferenceEquals(CurrentStreet,link) || !ReferenceEquals(link.Match.PendingDefeat,defeat) ||
            link.Member != defeat.Loser || Selected is not { } character || character.Id != link.Member.Peer.Id ||
            SelectionEpoch != link.Member.Peer.Epoch || link.Match.DefeatConfirmed) return false;
        var debt = debts.GetOrCreateValue(repository).GetOrAdd((owner.Account,character.Id), _ =>
            new StreetDebt(link.Match.Id, StaminaRecoveryService.ApplyStreetAssaultDefeat(character.Inventory,defeat.At).StaminaUntil,
                character.Inventory.StaminaUntil));
        if (debt.Match != link.Match.Id) return false;
        link.Match.DefeatRecorded = true;
        return true;
    });

    internal bool HasStreetDebt(Guid match, ushort id) => debts.TryGetValue(repository,out var pending) &&
        pending.TryGetValue((owner.Account,id),out var debt) && debt.Match == match;

    static InventoryResult StreetPlan(InventorySnapshot inventory, StreetDebt debt)
    {
        // 恢复效果只能清掉死亡时已有的虚弱，不能清除之后另一次独立处罚。
        long until = debt.Until == 0 ? (inventory.StaminaUntil == debt.Before ? 0 : inventory.StaminaUntil)
            : Math.Max(debt.Until, inventory.StaminaUntil);
        return new(true,0,new(inventory, inventory with { StaminaUntil = until }, "street_assault_defeat"));
    }

    Character RecoverStreetDefeat(Character character)
    {
        var key = (owner.Account,character.Id);
        if (!debts.TryGetValue(repository,out var pending) || !pending.TryGetValue(key,out var debt)) return character;
        var result = InventoryService.Commit(repository,owner,character,StreetPlan(character.Inventory,debt));
        pending.TryRemove(key,out _);
        return result;
    }

    internal bool CommitStreetDefeat(StreetLink link, StreetDefeat defeat)
    {
        if (!StageStreetDefeat(link,defeat)) return false;
        var pending = debts.GetOrCreateValue(repository);
        var key = (owner.Account,link.Member.Peer.Id);
        if (!pending.TryGetValue(key,out var debt) || debt.Match != link.Match.Id) return false;
        return PlanAndCommitInventory(character => StreetPlan(character.Inventory,debt),
            1, requireTown: true, allowSettlement: false, additionalGuard: () => ReferenceEquals(CurrentStreet, link) &&
                ReferenceEquals(link.Match.PendingDefeat, defeat) && !link.Match.DefeatConfirmed && link.Member == defeat.Loser &&
                SelectionEpoch == defeat.Loser.Peer.Epoch && Selected?.Id == defeat.Loser.Peer.Id,
                onCommitted: () => pending.TryRemove(key,out _)).Accepted;
    }

    // GameProtocolHandler 将城镇投影的同一份 stats 注入 accountSupportStats。
    internal CharacterStats StreetPlayerStats(Character character) =>
        (accountSupportStats ?? throw new InvalidOperationException("街头入场缺少角色属性计算器")).Compute(character);
}
