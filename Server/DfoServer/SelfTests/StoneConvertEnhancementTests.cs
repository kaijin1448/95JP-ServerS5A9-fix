using System.Collections.Immutable;
using DfoServer.Game.Characters;
using DfoServer.Game.Currency;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Items;
using DfoServer.Infrastructure;
using DfoServer.Network.Parsers.Inventory;
using DfoServer.Testing;

namespace DfoServer;

// 红尾乔纳森「精炼的时空石强化器」：NPC 476（配置 [upgrade gold convert to material] 10158964 100000），
// 客户端 CMD80 末尾两字段为 NPC ID 与精炼的时空石背包槽位；无色、概率、失败惩罚与普通凯丽强化共用 upgrade.etc。
internal static class StoneConvertEnhancementTests
{
    sealed class FixedRandom(int roll) : Random
    {
        public int Roll { get; set; } = roll;
        public override int Next(int maxValue) => Roll;
    }

    const int LightSwordId = 101040526; // 苍穹幕落光剑
    const int StoneItemId = 10158964;   // 精炼的时空石

    public static void RunResources(ItemResources resources)
    {
        int beforeCount = TestCheck.Count;
        using var f = new MailboxPersistenceTests.Fixture();
        var now = DateTimeOffset.UtcNow;

        InventoryItem MakeTarget(byte level, long uid = 5001) => new(uid,
            new InventorySlot(InventoryListType.Main, 18),
            InventoryRewardGrantService.Create(resources.Items.Get(LightSwordId), 1, now) with { Attr = level });

        InventoryItem MakeStone(int count, long uid = 5002, short slot = 122) => new(uid,
            new InventorySlot(InventoryListType.Main, slot),
            InventoryRewardGrantService.Create(resources.Items.Get(StoneItemId), count, now));

        Character BuildCharacter(InventoryItem target, InventoryItem stone, uint gold = 20_000_000)
        {
            var baseInv = f.Sender.Inventory;
            return f.Sender with
            {
                Inventory = baseInv with
                {
                    Items = ImmutableArray.Create(target, stone),
                    Gold = gold,
                    AccountWallet = baseInv.AccountWallet.Set(CurrencyKind.ClearCube, 10219)
                }
            };
        }

        var rng = new FixedRandom(99999);
        var ampService = new InventoryAmplifyUpgradeService(resources.Items, resources.AmplifyUpgrades,
            resources.Enhancements, resources.Disjoint, resources.GoldLimits, resources.EpicPieces,
            random: rng, clock: TimeProvider.System);
        var service = new InventoryEnhancementService(resources.Items, resources.Enhancements, resources.MedalUpgrades,
            random: rng, clock: TimeProvider.System, amplification: ampService);

        // 1. 线上真实失败包字节（光剑在18槽、无色358虚拟槽、NPC 476、精炼石槽122）解析后可直接强化成功
        byte[] rawPacket = Convert.FromHexString("000012008EC105066601FFFF0C000000B2D4F1B7C4BBC2E4B9E2BDA3DC017A00");
        var request = EnhancementRequests.Read(rawPacket);
        TestCheck.That(request.AuxiliarySlot0 == 476 && request.AuxiliarySlot1 == 122 && request.MaterialSlot == 358,
            "真实乔纳森强化器CMD80解析出NPC 476与精炼石槽122");

        var c1 = BuildCharacter(MakeTarget(0), MakeStone(680));
        long goldBefore = c1.Inventory.Gold;
        int cubeBefore = c1.Inventory.AccountWallet.Get(CurrencyKind.ClearCube);
        var r1 = service.Plan(c1, request, out var receipt1, 0);
        TestCheck.That(r1.Accepted && r1.Plan is not null && receipt1 is { NewLevel: 1, GoldCost: 0 }, "乔纳森强化器光剑+0强化成功且金币不扣");
        var p1 = r1.Plan!;
        var targetAfter1 = p1.After.Find(new(InventoryListType.Main, 18))!;
        var stoneAfter1 = p1.After.Find(new(InventoryListType.Main, 122))!;
        TestCheck.That(targetAfter1.Core.Upgrade == 1, "强化后光剑等级变为+1");
        TestCheck.That(stoneAfter1.Uid == 5002 && stoneAfter1.Core.Count == 680 - 4,
            $"精炼的时空石按ceil(354600/100000)=4个扣除，实际扣={680 - stoneAfter1.Core.Count}");
        TestCheck.That(cubeBefore - p1.After.AccountWallet.Get(CurrencyKind.ClearCube) == 10, "无色小晶块按普通表扣10个");
        TestCheck.That((long)p1.After.Gold == goldBefore, "背包金币完全不变");
        TestCheck.That(p1.EquipmentEnhancement is { } fact1 && fact1.Matches(p1, p1.After), "强化事实凭证Matches通过（可与仓库提交/战令任务共存）");

        // 2. +7→+8：官方攻略实测无色80、凯丽金币921960 → 精炼的时空石ceil(921960/100000)=10个
        var c2 = BuildCharacter(MakeTarget(7), MakeStone(680));
        var r2 = service.Plan(c2, request, out var receipt2, 0);
        TestCheck.That(r2.Accepted && r2.Plan is not null && receipt2 is { NewLevel: 8 }, "乔纳森强化器光剑+7强化成功到+8");
        var p2 = r2.Plan!;
        var stoneAfter2 = p2.After.Find(new(InventoryListType.Main, 122))!;
        TestCheck.That(680 - stoneAfter2.Core.Count == 10 && cubeBefore - p2.After.AccountWallet.Get(CurrencyKind.ClearCube) == 80 &&
            (long)p2.After.Gold == (long)c2.Inventory.Gold, "+7强化扣10个精炼石与80无色、0金币（对齐官服截图）");

        // 2b. +7失败惩罚（level 1..9 失败不掉级，code 1）：无色和精炼石照样各扣一次、金币不变
        rng.Roll = 0;
        var cFail = BuildCharacter(MakeTarget(7), MakeStone(680));
        var rFail = service.Plan(cFail, request, out var receiptFail, 0);
        TestCheck.That(rFail.Accepted && rFail.Plan is not null && receiptFail is { OutcomeCode: 1, NewLevel: 7, GoldCost: 0 },
            "精炼石强化+7失败按普通表保留等级且不扣金币");
        var pFail = rFail.Plan!;
        TestCheck.That(680 - pFail.After.Find(new(InventoryListType.Main, 122))!.Core.Count == 10 &&
            cubeBefore - pFail.After.AccountWallet.Get(CurrencyKind.ClearCube) == 80 &&
            (long)pFail.After.Gold == (long)cFail.Inventory.Gold, "+7失败同样扣10精炼石与80无色");
        TestCheck.That(pFail.EquipmentEnhancement is { } factFail && factFail.Matches(pFail, pFail.After), "失败分支强化事实凭证Matches通过");
        rng.Roll = 99999;

        // 3. 材料不足整笔拒绝、库存不动
        var c3 = BuildCharacter(MakeTarget(0), MakeStone(3));
        string snapshotBefore = c3.Inventory.Items.Length.ToString() + ":" + c3.Inventory.Gold;
        var r3 = service.Plan(c3, request, out _, 0);
        TestCheck.That(!r3.Accepted && r3.Plan is null && r3.Error == 23 && c3.Inventory.Items[1].Core.Count == 3, "精炼的时空石不足时整笔拒绝且不改资产");

        // 4. 伪造非乔纳森NPC号、错误材料槽位、槽内不是精炼石均拒绝
        var wrongNpc = request with { AuxiliarySlot0 = 999 };
        TestCheck.That(!service.Plan(c1, wrongNpc, out _, 0).Accepted, "无折算配置NPC不能走精炼石折算");
        var wrongSlot = request with { AuxiliarySlot1 = 121 };
        TestCheck.That(!service.Plan(c1, wrongSlot, out _, 0).Accepted, "精炼石槽位与实物不符时拒绝");
        var mismatchStone = MakeStone(680, slot: 123);
        var c5 = BuildCharacter(MakeTarget(0), mismatchStone);
        TestCheck.That(!service.Plan(c5, request, out _, 0).Accepted, "AuxiliarySlot1指定空槽时拒绝");
        var protectedSlot = request with { ProtectionSlot = 5 };
        TestCheck.That(!service.Plan(c1, protectedSlot, out _, 0).Accepted, "未知保护券槽组合仍拒绝");

        // 5. 普通凯丽路径（末尾-1,-1）仍按原表扣金币与无色
        var normalRequest = request with { AuxiliarySlot0 = -1, AuxiliarySlot1 = -1 };
        var cn = BuildCharacter(MakeTarget(0), MakeStone(680));
        var rn = service.Plan(cn, normalRequest, out var receiptN, 0);
        TestCheck.That(rn.Accepted && rn.Plan is { } pn && receiptN is { GoldCost: 354600 } && pn.After.Gold == cn.Inventory.Gold - 354600 &&
            pn.After.Find(new(InventoryListType.Main, 122))!.Core.Count == 680, "普通凯丽强化仍扣原金币354600且不碰精炼石");

        // 6. 真实 SQLite 仓库提交（复核触发器/凭证/库存写入）与成功 ACK 组包
        using var owner = f.Owners.Acquire("stone-convert-owner", () => { });
        var targetItem = MakeTarget(0, uid: 0);
        var stoneItem = MakeStone(680, uid: 0);
        var initialInventory = new InventorySnapshot(ImmutableArray.Create(
            targetItem with { Position = new(InventoryListType.Main, 20) },
            stoneItem with { Position = new(InventoryListType.Main, 123) }), Gold: 20_000_000);
        var persistedChar = f.Repository.Create(owner, new("StoneHero", f.Sender.Position, f.Sender.Return)
        {
            Level = 95, Inventory = initialInventory
        });
        var walletPlan = new InventoryPlan(persistedChar.Inventory,
            persistedChar.Inventory with { AccountWallet = persistedChar.Inventory.AccountWallet.Set(CurrencyKind.ClearCube, 10219) }, "test_cube");
        InventoryService.Commit(f.Repository, owner, persistedChar, new(true, 0, walletPlan));
        persistedChar = f.Repository.LoadCharacter(owner, persistedChar.Slot);
        int cubeBeforeDb = persistedChar.Inventory.AccountWallet.Get(CurrencyKind.ClearCube);
        var targetSlotActual = persistedChar.Inventory.Items.Single(item => item.Core.ItemId == LightSwordId).Position.Index;
        var stoneSlotActual = persistedChar.Inventory.Items.Single(item => item.Core.ItemId == StoneItemId).Position.Index;
        var slotReq = new EnhancementRequest(EnhancementMode.Reinforce,
            new InventorySlot(InventoryListType.Main, targetSlotActual), LightSwordId, 358, -1, ReadOnlyMemory<byte>.Empty, 476, (short)stoneSlotActual);
        var plannedDb = service.Plan(persistedChar, slotReq, out var dbReceipt, 0);
        TestCheck.That(plannedDb.Accepted && plannedDb.Plan is not null, "落库角色精炼石强化规划通过");
        var committed = InventoryService.Commit(f.Repository, owner, persistedChar, plannedDb);
        var reloaded = f.Repository.LoadCharacter(owner, persistedChar.Slot);
        var stonePersisted = reloaded.Inventory.Items.Single(item => item.Core.ItemId == StoneItemId);
        var targetPersisted = reloaded.Inventory.Items.Single(item => item.Core.ItemId == LightSwordId);
        TestCheck.That(targetPersisted.Core.Upgrade == 1 && stonePersisted.Core.Count == 676 &&
            reloaded.Inventory.Gold == persistedChar.Inventory.Gold &&
            cubeBeforeDb - reloaded.Inventory.AccountWallet.Get(CurrencyKind.ClearCube) == 10,
            "真实SQLite提交后等级+1、精炼石680→676、无色扣10、金币不变");
        var ack = DfoServer.Network.Builders.Inventory.EnhancementPackets.Ack(plannedDb, dbReceipt);
        TestCheck.That(ack.Length == 27 && ack[0] == 1, "乔纳森强化成功ACK为27字节标准合同");

        Console.WriteLine($"PASS {TestCheck.Count - beforeCount} 精炼的时空石强化器规划与落库断言");
    }
}
