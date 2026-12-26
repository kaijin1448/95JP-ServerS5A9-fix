using System.Security.Cryptography;
using System.Text;
using DfoServer.Game.Currency;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    RechargeTicket? rechargeTicket;
    InventoryResult? rechargeInventoryProjection;

    // 网页/命令行充值黑钻在契约56写库成功后，把称号期限同步到同一owner已提交快照并登记一次背包投影。
    public InventoryResult CommitRechargeTitleSync(ItemCatalog? itemCatalog, DateTimeOffset now) => owner.Execute(() =>
    {
        if (Selected is null || HasPendingInventoryCommit) return InventoryResult.Reject(17);
        var planned = InventoryCashShopService.PlanBlackDiamondTitleSync(Selected, itemCatalog, now);
        var result = CommitInventory(Selected, new(true, 0,
            planned ?? new InventoryPlan(Selected.Inventory, Selected.Inventory, "black_diamond_title_sync")), 17);
        if (result is { Accepted: true, Plan.Changed: true, Receipt: not null })
            rechargeInventoryProjection = result with
            {
                // 契约56及体力差量已由契约/疲劳通知负责；背包刷新只携带称号物品差量，避免重复发送1760/66。
                Plan = new InventoryPlan(result.Plan!.Before with
                {
                    AccountWallet = result.Plan.After.AccountWallet,
                    StaminaUntil = result.Plan.After.StaminaUntil
                }, result.Plan.After, result.Plan.Reason)
            };
        return result;
    });

    public InventoryResult? TakeRechargeInventoryProjection() => owner.Execute(() =>
    {
        var pending = rechargeInventoryProjection;
        rechargeInventoryProjection = null;
        return pending is { Receipt: { } receipt } && CanPublishInventory(receipt) ? pending : null;
    });

    public RechargeTicket? IssueRechargeTicket(DateTimeOffset now) => owner.Execute(() =>
    {
        if (!Ready || Selected is null || Phase == SessionPhase.Loading)
            return null;
        return rechargeTicket = RechargeTicket.Create(owner.Account, owner.Generation, SelectionEpoch, Selected.Id, now);
    });

    public bool CanPublishRechargeTicket(RechargeTicket ticket) => owner.Execute(() =>
        ReferenceEquals(rechargeTicket, ticket) && ticket.Generation == owner.Generation &&
        Selected?.Id == ticket.CharacterId && SelectionEpoch == ticket.SelectionEpoch && Ready);

    public T WithRechargeTicket<T>(string token, uint key, DateTimeOffset now, Func<T> action) => owner.Execute(() =>
    {
        var ticket = rechargeTicket;
        if (ticket is null || now >= ticket.ExpiresAt || ticket.Generation != owner.Generation ||
            ticket.SelectionEpoch != SelectionEpoch || ticket.CharacterId != Selected?.Id || !Ready || key != ticket.Key ||
            !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(ticket.Token), Encoding.ASCII.GetBytes(token)))
            throw new InvalidDataException("充值票据无效或已到期，请从当前游戏角色重新打开充值页");
        // 验票和实际加值保持在同一个owner内，不能在换角/接管后借用新的会话提交旧票据。
        return action();
    });
}
