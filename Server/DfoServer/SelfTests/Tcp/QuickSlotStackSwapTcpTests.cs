using System.Buffers.Binary;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Items;
using DfoServer.Persistence;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

// P31/P31b 回归：快捷栏 6 号格（Main 槽 8）放普通装备时，用背包里的 stackable 消耗品/礼盒替换。
// 客户端跨分栏覆盖走 empty-first CMD19（First=目标槽且 itemId=0、Second=源物品格）：
//   包1 把快捷栏装备挪到背包空格（触发快捷栏全量兜底），包2 把 stackable 放进快捷栏空格。
// P31 旧修法把包2的 ACK19 方向从「目标→源」改为真实「源→目标」，解决了方向反置；
// 但线上实测装备进出快捷栏有 NOTI14+NOTI13 全量兜底（正常），非装备 stackable 只有 ACK19 无兜底
// （客户端本地搬移未就位后卡死，退出选角才恢复）。
// 因此服务端现对「任何物品改动快捷栏 3–8」统一补发 NOTI14（清空格）+ NOTI13（Main 全量）对齐。
internal static class QuickSlotStackSwapTcpTests
{
    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        var itemResources = resources.ItemResources;
        var catalog = itemResources.Items;
        var gear = catalog.Get(101010912);
        var crystalBox = catalog.Get(10309039);
        var potion = catalog.Get(1106);
        var otherGear = catalog.Get(101040526);
        var amulet = catalog.Get(100310849);
        var boosterBox = catalog.Get(490014061);
        var oreMat = catalog.Get(2683441);
        That(amulet.Kind == ItemKind.Equipment && boosterBox.StackLimit >= 2 && oreMat.StackLimit >= 2,
             "线上复现物品类型核对：项链为装备、490014061 与 2683441 为 StackLimit>=2 的 stackable");
        That(gear.Kind == ItemKind.Equipment && gear.EquipmentSlot == 12 && !gear.IsQuickSlotEquipment &&
             crystalBox.StackLimit > 1 && potion.StackLimit > 1,
            "夹具使用真实普通装备 101010912/101040526 与可堆叠消耗品 10309039/1106");

        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "quickslot-stack-swap"), resources: resources);
        var repository = new CharacterRepository(fixture.Database);
        ushort characterId;
        using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            characterId = repository.Create(owner, Prepare("QsStackSwap", (8, gear.Id, 1), (71, crystalBox.Id, 47), (68, potion.Id, 3))).Id;
            _ = repository.Create(owner, Prepare("QsEquipSwap", (8, gear.Id, 1), (42, otherGear.Id, 1), (65, potion.Id, 20)));
            // 线上角色 2 / 角色 1 的原样现场物品：项链 100310849、礼盒 490014061、材料 2683441。
            _ = repository.Create(owner, Prepare("QsLiveRole2", (21, amulet.Id, 1), (77, boosterBox.Id, 2)));
            _ = repository.Create(owner, Prepare("QsLiveRole1", (8, gear.Id, 1), (71, oreMat.Id, 2)));
        }

        NewCharacter Prepare(string name, params (short Slot, int ItemId, int Count)[] entries)
        {
            var baseCharacter = CharacterCreation.Prepare(name, resources.Characters.Get(0), resources.Towns.Room,
                resources.Towns.InitialReturn, resources.Learning.Get);
            var slots = entries.Select(entry => entry.Slot).Append((short)8).ToHashSet();
            var items = baseCharacter.Inventory.Items.Where(w =>
                w.Position.List != InventoryListType.Equipment || w.Position.Index != 12).ToList();
            items.RemoveAll(item => item.Position.List == InventoryListType.Main && slots.Contains(item.Position.Index));
            foreach (var (slot, itemId, count) in entries)
                items.Add(new(0, new(InventoryListType.Main, slot),
                    InventoryRewardGrantService.Create(catalog.Get(itemId), count)));
            return baseCharacter with { Level = 95, Inventory = new([.. items]) };
        }

        await fixture.StartAsync();
        using (var peer = Open(fixture))
        {
            peer.Select();
            peer.Barrier();
            That(MainSlotId(characterId, 8) == gear.Id && MainSlotId(characterId, 71) == crystalBox.Id &&
                 MainSlotId(characterId, 68) == potion.Id,
                "初始落库：快捷栏 I8 是普通装备、I71 是 47 个净化的异形结晶、I68 是药水");

            // ---- 场景1（P31 原样复现）：两连包把净化的异形结晶替换到放装备的快捷栏 I8 ----
            peer.Send(19, EmptyFirst(40, 8, gear.Id));
            peer.Expect(1, 19, MoveAck(8, 1, 40));
            Bytes(peer.Expect(0, 14).Body.AsSpan(0, 9), [0, 1, 0, 8, 0, 255, 255, 255, 255], "包1快捷栏装备移出先清 I8");
            var fullAfterPack1 = peer.Expect(0, 13).Body;
            CheckEntry(fullAfterPack1, 8, -1, 0, true);
            CheckEntry(fullAfterPack1, 40, gear.Id, -1, true);
            CheckEntry(fullAfterPack1, 71, crystalBox.Id, 47, true);

            peer.Send(19, EmptyFirst(8, 71, crystalBox.Id));
            peer.Expect(1, 19, MoveAck(71, 47, 8));
            // 非装备 stackable 进入快捷栏同样补发全量兜底：先 NOTI14 清耗尽的源格 I71，再 NOTI13 全量。
            Bytes(peer.Expect(0, 14).Body.AsSpan(0, 9), [0, 1, 0, 71, 0, 255, 255, 255, 255], "包2结晶移入快捷栏清耗尽源格 I71");
            var fullAfterPack2 = peer.Expect(0, 13).Body;
            CheckEntry(fullAfterPack2, 8, crystalBox.Id, 47, true);
            CheckEntry(fullAfterPack2, 40, gear.Id, -1, true);
            CheckAbsent(fullAfterPack2, 71, true);
            peer.Barrier();
            That(MainSlotId(characterId, 8) == crystalBox.Id && ValueAt(characterId, 8) == 47 &&
                 MainSlotId(characterId, 71) == -1 && MainSlotId(characterId, 40) == gear.Id,
                "替换后服务端真实槽位：结晶在 I8(47)，装备在 I40，I71 已清空");

            // 原槽 I71 已空：对它发旧的 CMD160 开启请求不再消费已就位的快捷栏物品。
            peer.Send(160, Build(w => { w.Write((short)71); w.Write(1); }));
            peer.Expect(1, 160, [0, 19, 0]);
            peer.Barrier();
            That(ValueAt(characterId, 8) == 47, "原槽 I71 已空，对 I71 的过期请求拒绝且不影响已就位的快捷栏结晶");

            // 在新位置快捷栏 I8 使用净化的异形结晶：服务端真实持有该物品，ACK160 成功，不报 source_missing。
            peer.Send(160, Build(w => { w.Write((short)8); w.Write(1); }));
            var openAck = peer.Expect(1, 160).Body;
            That(openAck.Length >= 8 && openAck[0] == 1 && U32(openAck, 2) == 10309039u && U16(openAck, 6) == 8,
                "使用快捷栏 I8 的净化的异形结晶成功返回 ACK160，不再出现 source_missing/未知错误");
            CheckEntry(peer.Expect(0, 14).Body, 8, crystalBox.Id, 46, false);
            peer.Barrier();
            That(ValueAt(characterId, 8) == 46, "开启后服务端 I8 结晶正确扣减为 46 个");

            // ---- 场景2：stackable 移出快捷栏与放入快捷栏均补 NOTI14+NOTI13 ----
            peer.Send(19, SourceFirst(8, crystalBox.Id, 71));
            peer.Expect(1, 19, MoveAck(8, 46, 71));
            Bytes(peer.Expect(0, 14).Body.AsSpan(0, 9), [0, 1, 0, 8, 0, 255, 255, 255, 255], "结晶移出快捷栏先清 I8");
            var backTo71 = peer.Expect(0, 13).Body;
            CheckEntry(backTo71, 71, crystalBox.Id, 46, true);
            CheckAbsent(backTo71, 8, true);
            peer.Barrier();
            That(MainSlotId(characterId, 71) == crystalBox.Id && ValueAt(characterId, 71) == 46 && MainSlotId(characterId, 8) == -1,
                "把结晶从 I8 移回 I71 后槽位归位");

            peer.Send(19, EmptyFirst(8, 68, potion.Id));
            peer.Expect(1, 19, MoveAck(68, 3, 8));
            Bytes(peer.Expect(0, 14).Body.AsSpan(0, 9), [0, 1, 0, 68, 0, 255, 255, 255, 255], "药水移入快捷栏先清耗尽源格 I68");
            var potionTo8 = peer.Expect(0, 13).Body;
            CheckEntry(potionTo8, 8, potion.Id, 3, true);
            CheckEntry(potionTo8, 71, crystalBox.Id, 46, true);
            CheckAbsent(potionTo8, 68, true);
            peer.Barrier();
            That(MainSlotId(characterId, 8) == potion.Id && ValueAt(characterId, 8) == 3 &&
                 MainSlotId(characterId, 68) == -1 && MainSlotId(characterId, 71) == crystalBox.Id && ValueAt(characterId, 71) == 46,
                "药水 empty-first 放入快捷栏 I8 后 ACK 方向与落库一致（I8=3 药水、I68 空、I71=46 结晶）");

            // ---- 场景3：普通背包内 empty-first 移格（非快捷栏槽）ACK 也回真实源→真实目标 ----
            peer.Send(19, EmptyFirst(72, 71, crystalBox.Id));
            peer.Expect(1, 19, MoveAck(71, 46, 72));
            peer.Barrier();
            That(MainSlotId(characterId, 72) == crystalBox.Id && ValueAt(characterId, 72) == 46 && MainSlotId(characterId, 71) == -1,
                "背包页内 empty-first 移格 ACK 与落库一致（结晶到 I72，I71 清空）");
        }

        // ---- 第二角色：装备↔装备替换对照 & 再次非装备替换 ----
        using (var peer = Open(fixture))
        {
            peer.Select(1);
            peer.Barrier();
            That(MainSlotId(peer.Id, 8) == gear.Id, "第二角色独立槽位验证");

            // 非空目标装备互换：客户端 source-first 请求（源槽在首位并带源模板号）。
            peer.Send(19, MoveBody(42, otherGear.Id, 8, gear.Id));
            peer.Expect(1, 19, MoveAck(42, 1, 8));
            // 两格互换后均非空（emptySlots 为空），投影只发 NOTI13 全量，不发 NOTI14 清槽。
            var swapList = peer.Expect(0, 13).Body;
            CheckEntry(swapList, 8, otherGear.Id, -1, true);
            CheckEntry(swapList, 42, gear.Id, -1, true);
            peer.Barrier();
            That(MainSlotId(peer.Id, 8) == otherGear.Id && MainSlotId(peer.Id, 42) == gear.Id,
                "装备换装备后 I8 为 101040526、I42 为 101010912");

            // 非装备替换放装备的快捷栏：两连包先挪装备到背包空格 I40，再空目标 I8 放药水。
            peer.Send(19, EmptyFirst(40, 8, otherGear.Id));
            peer.Expect(1, 19, MoveAck(8, 1, 40));
            Bytes(peer.Expect(0, 14).Body.AsSpan(0, 9), [0, 1, 0, 8, 0, 255, 255, 255, 255], "挪出装备清快捷栏 I8");
            CheckEntry(peer.Expect(0, 13).Body, 40, otherGear.Id, -1, true);
            peer.Barrier();
            peer.Send(19, EmptyFirst(8, 65, potion.Id));
            peer.Expect(1, 19, MoveAck(65, 20, 8));
            Bytes(peer.Expect(0, 14).Body.AsSpan(0, 9), [0, 1, 0, 65, 0, 255, 255, 255, 255], "药水移入快捷栏清 I65");
            CheckEntry(peer.Expect(0, 13).Body, 8, potion.Id, 20, true);
            peer.Barrier();
            That(MainSlotId(peer.Id, 8) == potion.Id && MainSlotId(peer.Id, 65) == -1 && MainSlotId(peer.Id, 40) == otherGear.Id,
                "另一角色上装备→非装备替换同样一次到位，不残留客户端/服务端错位");
        }

        // ---- 线上原样复现：按线上抓包原始 hex 背靠背连发（不等中间 Barrier），验证每包都带权威兜底 ----
        using (var peer = Open(fixture))
        {
            peer.Select(2);
            peer.Barrier();
            var id3 = peer.Id;
            That(MainSlotId(id3, 8) == -1 && MainSlotId(id3, 21) == amulet.Id &&
                 MainSlotId(id3, 77) == boosterBox.Id && ValueAt(id3, 77) == 2,
                "角色3初始：I8 空、I21 项链、I77 两个 490014061 礼盒");

            // 线上包1：000800…I21(100310849) 把 I21 项链放进快捷栏 I8（ACK 21→8 + NOTI14清I21 + NOTI13）
            peer.Send(19, Convert.FromHexString("0008000000000000000000001500419FFA0500000000FFFFFFFF0000"));
            // 线上包2：001500…I8(100310849) 把项链从 I8 挪回 I21（与下一包背靠背连发，模拟线上 4ms 间隔）
            peer.Send(19, Convert.FromHexString("0015000000000000000000000800419FFA0500000000FFFFFFFF0000"));
            // 线上包3：000800…I77(490014061) 把 2 个礼盒放进 I8（P31b 实际卡死点）
            peer.Send(19, Convert.FromHexString("0008000000000000000000004D006D05351D00000000FFFFFFFF0000"));

            peer.Expect(1, 19, MoveAck(21, 1, 8));
            Bytes(peer.Expect(0, 14).Body.AsSpan(0, 9), [0, 1, 0, 21, 0, 255, 255, 255, 255], "线上包1清项链源格 I21");
            CheckEntry(peer.Expect(0, 13).Body, 8, amulet.Id, -1, true);

            peer.Expect(1, 19, MoveAck(8, 1, 21));
            Bytes(peer.Expect(0, 14).Body.AsSpan(0, 9), [0, 1, 0, 8, 0, 255, 255, 255, 255], "线上包2项链撤回清快捷栏 I8");
            CheckEntry(peer.Expect(0, 13).Body, 21, amulet.Id, -1, true);

            peer.Expect(1, 19, MoveAck(77, 2, 8));
            Bytes(peer.Expect(0, 14).Body.AsSpan(0, 9), [0, 1, 0, 77, 0, 255, 255, 255, 255], "线上包3礼盒入快捷栏必须补发 NOTI14 清 I77（旧实现缺失）");
            var liveFull2 = peer.Expect(0, 13).Body;
            CheckEntry(liveFull2, 8, boosterBox.Id, 2, true);
            CheckEntry(liveFull2, 21, amulet.Id, -1, true);
            CheckAbsent(liveFull2, 77, true);
            peer.Barrier();
            That(MainSlotId(id3, 8) == boosterBox.Id && ValueAt(id3, 8) == 2 &&
                 MainSlotId(id3, 21) == amulet.Id && MainSlotId(id3, 77) == -1,
                "线上角色2原样三连包后：礼盒在快捷栏 I8(2)、项链在 I21、原格 I77 已清空");
        }

        using (var peer = Open(fixture))
        {
            peer.Select(3);
            peer.Barrier();
            var id4 = peer.Id;
            // 线上角色1：先把 I8 太刀与空格 I43 交换腾出 I8，14ms 内紧接把 I71 材料(2) 放进 I8。
            peer.Send(19, Convert.FromHexString("002B000000000000000000000800E04D050600000000FFFFFFFF0000"));
            peer.Send(19, Convert.FromHexString("000800000000000000000000470031F2280000000000FFFFFFFF0000"));

            peer.Expect(1, 19, MoveAck(8, 1, 43));
            Bytes(peer.Expect(0, 14).Body.AsSpan(0, 9), [0, 1, 0, 8, 0, 255, 255, 255, 255], "角色1包1太刀移出清快捷栏 I8");
            CheckEntry(peer.Expect(0, 13).Body, 43, gear.Id, -1, true);

            peer.Expect(1, 19, MoveAck(71, 2, 8));
            Bytes(peer.Expect(0, 14).Body.AsSpan(0, 9), [0, 1, 0, 71, 0, 255, 255, 255, 255], "角色1包2材料入快捷栏必须补发 NOTI14 清 I71（旧实现缺失）");
            var liveFull1 = peer.Expect(0, 13).Body;
            CheckEntry(liveFull1, 8, oreMat.Id, 2, true);
            CheckEntry(liveFull1, 43, gear.Id, -1, true);
            CheckAbsent(liveFull1, 71, true);
            peer.Barrier();
            That(MainSlotId(id4, 8) == oreMat.Id && ValueAt(id4, 8) == 2 &&
                 MainSlotId(id4, 43) == gear.Id && MainSlotId(id4, 71) == -1,
                "线上角色1原样两连包后：材料在快捷栏 I8(2)、太刀在 I43、原格 I71 已清空");
        }

        int MainSlotId(ushort cid, short slot) => Convert.ToInt32(fixture.Query(
            "SELECT json_extract(i.item_core,'$.ItemId') FROM character_inventory_slots s JOIN character_inventory_items i USING(item_uid) WHERE s.character_id=$p0 AND s.list_type=0 AND s.slot_index=$p1", cid, slot) is [[long id]] ? id : -1L);
        int ValueAt(ushort cid, short slot) => Convert.ToInt32(fixture.Query(
            "SELECT json_extract(i.item_core,'$.Value') FROM character_inventory_slots s JOIN character_inventory_items i USING(item_uid) WHERE s.character_id=$p0 AND s.list_type=0 AND s.slot_index=$p1", cid, slot) is [[long v]] ? v : -1L);
    }

    static void CheckEntry(byte[] body, short slot, int itemId, int count, bool full)
    {
        int header = full ? 5 : 3;
        int entries = U16(body, full ? 3 : 1);
        That(body[0] == 0 && body.Length == header + entries * 123, "Main 列表/差量包结构完整");
        foreach (int index in Enumerable.Range(0, entries))
        {
            int at = header + index * 123;
            if (U16(body, at) != slot) continue;
            int actualId = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(at + 2));
            int actualValue = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(at + 6));
            That(actualId == itemId && (itemId == -1 || count < 0 || actualValue == count), $"槽 {slot} 条目符合预期 ({itemId},{count})，实际 ({actualId},{actualValue})");
            return;
        }
        if (itemId != -1)
            That(false, $"包内缺少非空槽 {slot}");
    }

    static void CheckAbsent(byte[] body, short slot, bool full)
    {
        int header = full ? 5 : 3;
        int entries = U16(body, full ? 3 : 1);
        for (int index = 0; index < entries; index++)
            That(U16(body, header + index * 123) != slot, $"全量列表不应包含已清空的槽 {slot}");
    }

    static byte[] EmptyFirst(short targetSlot, short originSlot, int originItemId) => MoveBody(targetSlot, 0, originSlot, originItemId);
    static byte[] SourceFirst(short originSlot, int originItemId, short targetSlot) => MoveBody(originSlot, originItemId, targetSlot, 0);
    static byte[] MoveBody(short firstSlot, int firstId, short secondSlot, int secondId) => Build(w =>
    {
        w.Write((byte)0); w.Write(firstSlot); w.Write(firstId); w.Write(0);
        w.Write((byte)0); w.Write(secondSlot); w.Write(secondId); w.Write(0);
        w.Write(-1); w.Write((byte)0); w.Write((byte)0);
    });
    static byte[] MoveAck(short sourceSlot, int count, short targetSlot) => Build(w =>
    {
        w.Write((byte)1); w.Write((byte)0); w.Write(sourceSlot); w.Write(count); w.Write((byte)0); w.Write(targetSlot);
    });
}
