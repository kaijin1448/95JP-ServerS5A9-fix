using System.Collections.Immutable;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Dungeons;

// 本次结算实际发放的段位奖励（按段位升序）：一次通关可同时领取多个未领段位。
internal readonly record struct BossRushRankAward(byte Rank, DungeonSpecificCardItem Item);

// 1489 结果页的 4 个段位奖励槽按 1..rank（C/B/A/S）顺序逐行读取；未发放或当日已领的段位必须发空行占位以保持行对齐。
// 客户端 `006F2A00` 读条数后逐条写入第 i 个槽，`0B0E8B0` 对 itemId=-1 直接跳过（空槽）。
internal readonly record struct BossRushResultLine(int ItemId, int Count)
{
    public const int EmptyItemId = -1;
    public static BossRushResultLine Empty => new(EmptyItemId, 0);
    public bool IsEmpty => ItemId == EmptyItemId;
}

internal sealed record BossRushClearReward(byte Rank, int Score, ImmutableArray<BossRushRankAward> Awards, DungeonCardDelivery Delivery)
{
    public const string Rule = "boss-rush-rank-exclusive-v1";
    public int DayKey { get; private init; }
    public bool Rewarded => !Awards.IsDefaultOrEmpty;
    // 1489 只携带一个奖励图标：取本次实际发放的最高段位奖励。
    public DungeonSpecificCardItem? Item => Rewarded ? Awards[^1].Item : null;

    // 1489 按段位 1..最高发放段位 顺序输出本轮奖励行；中间已领/未发段位用 -1 空行占位。
    public ImmutableArray<BossRushResultLine> ResultLines()
    {
        if (!Rewarded) return [];
        int last = Awards[^1].Rank;
        var lines = ImmutableArray.CreateBuilder<BossRushResultLine>(last);
        int index = 0;
        for (byte tier = 1; tier <= last; tier++)
        {
            if (index < Awards.Length && Awards[index].Rank == tier)
            {
                lines.Add(new(Awards[index].Item.ItemId, Awards[index].Item.Count));
                index++;
            }
            else lines.Add(BossRushResultLine.Empty);
        }
        return lines.ToImmutable();
    }

    // 每个段位每日仅一次；通关达到 rank 段位时，一次把 1..rank 里尚未领取的段位全部领掉。
    public static BossRushClearReward Prepare(BossRushRunState rush, Character character, ItemCatalog items,
        EpicPieceCatalog pieces, Func<int, int> draw, DateTimeOffset now, Func<int, byte, bool> alreadyClaimed)
    {
        int day = DungeonIncountPolicy.Period(now).Day;
        byte rank = rush.Rank;
        var inventory = character.Inventory;
        var awards = ImmutableArray.CreateBuilder<BossRushRankAward>();
        var cores = ImmutableArray.CreateBuilder<DungeonCardReward>();
        var mails = ImmutableArray.CreateBuilder<ItemCore>();
        for (byte tier = 1; tier <= rank; tier++)
        {
            if (alreadyClaimed(day, tier)) continue;
            var selected = rush.Catalog.Roll(tier, draw) ?? throw new InvalidDataException("BossRush 段位缺少奖励");
            var item = new DungeonSpecificCardItem(selected.ItemId, selected.Weight, selected.Count);
            var template = items.Get(item.ItemId);
            var core = InventoryRewardGrantService.Create(template, item.Count, now);
            if (!core.IsStackable || core.IsExpired(now.ToUnixTimeSeconds()))
                throw new NotSupportedException("BossRush 段位奖励仅支持本版未过期的堆叠物品");
            var result = InventoryRewardGrantService.TryGrantCore(character with { Inventory = inventory }, core, template, pieces, now);
            if (!result.Accepted && result.Error != 17)
                throw new InvalidDataException("BossRush 冻结奖励不能发放: " + result.Error);
            if (result.Accepted) inventory = result.Plan!.After;
            else mails.Add(core);
            cores.Add(new(0, core, Rule, BossRushCatalog.ResourcePath, now.ToUnixTimeSeconds()));
            awards.Add(new(tier, item));
        }
        return new(rank, rush.Score, awards.ToImmutable(), new(new(character.Inventory, inventory, "dungeon_card_reward"),
            cores.ToImmutable(), mails.ToImmutable(), 0)) { DayKey = day };
    }
}
