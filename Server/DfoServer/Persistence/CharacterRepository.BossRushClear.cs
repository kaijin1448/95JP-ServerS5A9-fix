using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Mailbox;
using Microsoft.Data.Sqlite;
using System.Collections.Immutable;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    // 各分部的静态字段初始化完毕后登记：领取事实随原角色删除，不复制到新角色。
    static CharacterRepository()
    {
        const string table = "character_boss_rush_rank_rewards";
        DeletionTables = [table, .. DeletionTables];
        UncopiedCharacterTables.Add(table);
    }

    public bool HasBossRushRankReward(AccountOwners.Lease owner, ushort characterId, int day, byte rank) => owner.Execute(() =>
    {
        using var db = database.Open();
        return HasBossRushRankReward(db, null, owner.Account, characterId, day, rank);
    });

    // 选图面板「可领取的奖励」由客户端拿 1487 rank 字段（写 +0x114）与 S/A/B/C=4/3/2/1 比较：rank>=段位 → 0/1。
    // 通关 rank 会把 1..rank 全部领掉，当日账本必是 1..max 连续前缀，最高已领段位即完整已领状态。
    public byte LoadBossRushClaimedRank(AccountOwners.Lease owner, ushort characterId, int day) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT coalesce(max(rank),0) FROM character_boss_rush_rank_rewards WHERE character_id=$id AND account=$account AND day_key=$day";
        command.Parameters.AddWithValue("$id", characterId);
        command.Parameters.AddWithValue("$account", owner.Account);
        command.Parameters.AddWithValue("$day", day);
        return (byte)Convert.ToInt32(command.ExecuteScalar() ?? 0);
    });

    static bool HasBossRushRankReward(SqliteConnection db, SqliteTransaction? tx, string account, ushort id, int day, byte rank)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT 1 FROM character_boss_rush_rank_rewards WHERE character_id=$id AND account=$account AND day_key=$day AND rank=$rank";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$account", account);
        command.Parameters.AddWithValue("$day", day);
        command.Parameters.AddWithValue("$rank", rank);
        return command.ExecuteScalar() is 1L;
    }

    uint? CommitBossRushClear(SqliteConnection db, SqliteTransaction tx, AccountOwners.Lease owner,
        Character expected, PreparedDungeonSettlement prepared)
    {
        if (prepared.BossRush is not { } clear) return null;
        if (prepared.Card is not null || prepared.Options is not null || prepared.Grief is not null)
            throw new InvalidDataException("BossRush 通关不能同时提交普通翻牌或悲叹奖励");
        var delivery = clear.Delivery;
        if (clear.Rank > 4 || clear.Score < 0 || clear.Rank != 0 && clear.DayKey <= 0 ||
            clear.Rank == 0 && !clear.Awards.IsDefaultOrEmpty)
            throw new InvalidDataException("BossRush 冻结段位与奖励不一致");
        // 通关 rank 时 1..rank 每个段位要么本次发放、要么当日已领；本次发放按段位升序且不能与当日账本重复。
        var awarded = new bool[5];
        var claimed = new bool[5];
        for (int tier = 1; tier <= clear.Rank; tier++)
            claimed[tier] = HasBossRushRankReward(db, tx, owner.Account, expected.Id, clear.DayKey, (byte)tier);
        ImmutableArray<BossRushRankAward> awards = clear.Awards.IsDefault ? [] : clear.Awards;
        for (int index = 0; index < awards.Length; index++)
        {
            var award = awards[index];
            if (award.Rank < 1 || award.Rank > clear.Rank || index > 0 && award.Rank <= awards[index - 1].Rank ||
                award.Item.ItemId <= 0 || award.Item.Count <= 0 || awarded[award.Rank] || claimed[award.Rank])
                throw new InvalidDataException("BossRush 结算发放段位与当日账本不一致");
            awarded[award.Rank] = true;
        }
        for (int tier = 1; tier <= clear.Rank; tier++)
            if (!awarded[tier] && !claimed[tier])
                throw new InvalidDataException("BossRush 达标段位缺少当日领取记录");
        if (awards.Length == 0)
        {
            if (delivery.Rewards.Length != 0 || delivery.Inventory.Changed || !delivery.MailItems.IsEmpty)
                throw new InvalidDataException("无奖时不能发放 BossRush 物品");
            return null;
        }
        if (delivery.Rewards.Length != awards.Length)
            throw new InvalidDataException("BossRush 完整核心数量与冻结奖励不一致");
        for (int index = 0; index < awards.Length; index++)
            if (delivery.Rewards[index].Item is not { } core || core.ItemId != awards[index].Item.ItemId || core.Count != awards[index].Item.Count)
                throw new InvalidDataException("BossRush 完整核心与冻结奖励不一致");
        ValidateCardDelivery(delivery, delivery.Rewards, 0);
        // 同一结算已由 receipt 短路；不同结算抢同一额度时必须整笔回滚，不能忽略冲突后继续交付。
        foreach (var award in awards)
        {
            using var claim = db.CreateCommand();
            claim.Transaction = tx;
            claim.CommandText = "INSERT INTO character_boss_rush_rank_rewards(character_id,account,day_key,rank) VALUES($id,$account,$day,$rank)";
            claim.Parameters.AddWithValue("$id", expected.Id);
            claim.Parameters.AddWithValue("$account", owner.Account);
            claim.Parameters.AddWithValue("$day", clear.DayKey);
            claim.Parameters.AddWithValue("$rank", award.Rank);
            claim.ExecuteNonQuery();
        }
        var current = Require(db, tx, owner.Account, expected.Name);
        if (!SameInventory(current.Inventory, delivery.Inventory))
            throw new InvalidOperationException("BossRush 奖励背包前提已变化");
        if (delivery.Inventory.Changed)
            WriteInventory(db, tx, owner, expected.Id, delivery.Inventory, delivery.Inventory.After);
        uint? mail = null;
        if (!delivery.MailItems.IsEmpty)
        {
            var recipient = new MailboxRecipient(expected.Id, owner.Account, expected.Name, expected.Job, expected.GrowType, current.Level);
            var attachments = delivery.MailItems.Select(item => new Game.Inventory.Models.InventoryItem(0,
                new(Game.Inventory.Models.InventoryListType.Main, 9), item)).ToImmutableArray();
            var message = new MailboxDelivery("boss-rush-clear:" + prepared.EventId.ToString("N"), recipient, "灵魂之冢奖励",
                "背包空间不足，通关物品已通过永久邮件保存。", 0, attachments, delivery.Rewards[0].CreatedAt);
            var (error, id) = DeliverMailInTransaction(db, tx, message);
            if (error != MailboxError.None) throw new InvalidOperationException("BossRush 奖励邮件失败: " + error);
            mail = id;
        }
        return mail;
    }
}
