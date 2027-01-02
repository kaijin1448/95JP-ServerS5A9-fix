using System.Collections.Frozen;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Pvp;
using DfoServer.Game.Skills;
using DfoServer.GameWorld.Pvp;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static partial class PvpTrainingTcpTests
{
    internal static async Task QuestPracticeAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        PvpArcadeCatalogTests.RunResources(resources.Archive);
        int before = Count;
        CheckManualTownAndPrereq(resources, before);
        await ManualExitThenTriggerTcpAsync(source, Path.Combine(root, "pvp-p30-manual"), resources);
        await QuestStartDifficultyTcpAsync(source, Path.Combine(root, "pvp-p30-difficulty"), resources);
        Console.WriteLine($"PASS P30 决斗练习回退与2674秘笈城镇收尾断言组（增量 {Count - before} 断言）");
    }

    // ① 单元/session 边界：未持秘笈、条件未满、秘笈过期或锁定时城镇33(0x40)不能通过；全集时 ClearTrigger 精确匹配线上样例。
    static void CheckManualTownAndPrereq(TcpTestResources resources, int before)
    {
        var towns = resources.Towns;
        var position = towns.Areas[(10, 4)].Gate ?? new Location(10, 4, 575, 350);
        var quest = resources.Quests.Get(2674);
        var manual = PvpTrainingProgress.Manual(quest);
        That(manual, "2674符合秘笈合同");

        DfoServer.Game.Characters.NewCharacter WithSeed(string name, bool book, uint scalar, bool locked = false)
        {
            var seed = CharacterCreation.Prepare(name, resources.Characters.Get(15), position, position, resources.Learning.Get);
            var items = book
                ? seed.Inventory.Items.Add(new DfoServer.Game.Inventory.Models.InventoryItem(0,
                    new(DfoServer.Game.Inventory.Models.InventoryListType.Main, 3),
                    DfoServer.Game.Inventory.Services.InventoryRewardGrantService.Create(resources.ItemResources.Items.Get(10158452)) with
                    { EquipmentLockId = locked ? (byte)1 : (byte)0 }))
                : seed.Inventory.Items;
            return seed with
            {
                Job = 15, GrowType = 34, Level = 86, AcceptedStoryLevel = 85,
                CompletedQuests = [2670, 2671, 2672, 2673, 2675, 2676, 2677, 2678],
                ActiveMainQuests = [new(0, 2674, scalar) { AcceptanceId = Guid.NewGuid() }],
                Inventory = seed.Inventory with { Items = items }
            };
        }

        string root = Path.Combine(Path.GetTempPath(), "s5a9-p30-unit-" + Guid.NewGuid().ToString("N"));
        try
        {
            var repo = new CharacterRepository(Path.Combine(root, "game.db"), resources.Quests);
            using var owner = new AccountOwners().Acquire("p30-unit", () => { });
            foreach (var (book, scalar, locked, expectedOk, label) in new[]
            {
                (true, 0u, false, true, "2674 ConditionState=0且背包有未锁秘笈时城镇33(0x40)幂等确认"),
                (false, 0u, false, false, "未持有秘笈即使ConditionState=0仍拒绝"),
                (true, 0x40000u, false, false, "ConditionState=0x40000条件未满仍拒绝"),
                (true, 0u, true, false, "秘笈处于锁定状态时拒绝")
            })
            {
                var created = repo.Create(owner, WithSeed("Mc" + Guid.NewGuid().ToString("N")[..8], book, scalar, locked));
                var session = new DfoServer.Game.Session.GameSession(repo, towns, owner);
                session.Select(created.Slot);
                session.MarkReady();
                var trigger = new DfoServer.Game.Quests.QuestClientCondition(0x40, 0, 0);
                var receipt = session.ObservePvpTrainingTrigger(2674, trigger, resources.Quests);
                if (expectedOk)
                {
                    That(receipt is { Outcome: DfoServer.Game.Quests.QuestLifecycleOutcome.Unchanged, Commit: null } &&
                        session.CanPublishQuestLifecycle(receipt),
                        label);
                    That(Convert.ToHexString(DfoServer.Network.Builders.QuestPackets.ClearTrigger(2674, 0)) == "01720A00000000",
                        "ClearTrigger(2674,0)编码与线上成功样例01720A00000000完全一致");
                }
                else
                {
                    That(receipt is null || receipt.Outcome == DfoServer.Game.Quests.QuestLifecycleOutcome.Rejected, label);
                }
            }

            // ④ 2679 进度规则：difficulty=2/channel 0x10 可推进，difficulty=1 不推进。
            var q2679 = resources.Quests.Get(2679);
            var masterMode = new PvpArcadeCatalog(resources.Archive).Modes[2];
            That(masterMode.Index == 2 && masterMode.Difficulty == 2 && masterMode.Rounds == 7, "PVF mode2为difficulty=2勇士级7轮");
            var scalar2679 = PvpTrainingProgress.Initial(q2679);
            That(PvpTrainingProgress.TryApply(q2679, scalar2679, PvpTrainingFact.OpponentsDefeated, 2, out uint afterMaster) &&
                afterMaster == 0, "2679在difficulty=2胜利事实下清零通道");
            That(!PvpTrainingProgress.TryApply(q2679, scalar2679, PvpTrainingFact.OpponentsDefeated, 1, out uint afterExpert) &&
                afterExpert == scalar2679, "2679在difficulty=1冒险级胜利事实下不推进");

            // 2679 街机入场计划：Mode=3 映射到模式索引 2（difficulty=2），枪剑士 grow=2 的 Prepare 必须非空。
            var arc = new PvpArcadeCatalog(resources.Archive);
            int arcIdx = PvpTrainingProgress.ArcadeIndex(q2679, 3);
            var planM = arc.Resolve(15, 2, arcIdx);
            var opM = planM is not null ? arc.Opponents.GetValueOrDefault(((byte)15, (byte)2, planM.Mode.Index)) : null;
            var charM = WithSeed("ArcCheck", false, 1);
            charM = charM with { ActiveMainQuests = [new(0, 2679, 1) { AcceptanceId = Guid.NewGuid() }], CompletedQuests = [2670, 2671, 2672, 2673, 2674] };
            var createdM = repo.Create(owner, charM);
            var loadedM = repo.LoadCharacter(owner, createdM.Slot);
            var srcM = opM ?? new PvpArcadeOpponents(System.Collections.Frozen.FrozenDictionary<int, System.Collections.Immutable.ImmutableArray<int>>.Empty, planM!.Mode.RandomOpponents);
            var entryM = planM is not null ? PvpTrainingEntry.Prepare(loadedM, q2679, planM.Mode, srcM) : null;
            That(arcIdx == 2 && planM is { Mode.Index: 2, Mode.Difficulty: 2 } &&
                entryM is not null,
                $"2679街机模式解析断言 arcIdx={arcIdx} planNull={planM is null} planDiff={planM?.Mode.Difficulty} active={loadedM.ActiveMainQuests.Length} cond={loadedM.ActiveMainQuests.FirstOrDefault()?.ConditionState} expOk={PvpTrainingExposure.Allows(loadedM, q2679)} valid={PvpTrainingProgress.Valid(q2679, loadedM.ActiveMainQuests.FirstOrDefault()?.ConditionState ?? 99)} fixedCnt={opM?.FixedRounds.Count} randCnt={opM?.RandomOpponents.Length} pos={loadedM.Position}");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    static void AssertMissionRewardNotice(WirePacket packet) =>
        That(packet is { Kind: 0, Opcode: 14 or 578 or 579 }, $"末轮胜利后仅允许MSN奖励/进度通知，实际kind={packet.Kind} op={packet.Opcode}");

    static void MoveArea(TcpPeer peer, byte area, ushort x, ushort y, byte previousArea)
    {
        peer.Send(36, Area(10, area, x, y, 10, previousArea));
        peer.SendBarrier();
        bool gotArea = false, gotUsers = false;
        for (int i = 0; i < 64; i++)
        {
            var p = peer.Read();
            if (p is { Kind: 1, Opcode: 1347 })
            {
                That(gotArea && gotUsers, $"换区到10/{area}必须收到23与24");
                return;
            }
            if (p is { Kind: 0, Opcode: 23 }) { That(p.Body[2] == 10 && p.Body[3] == area, "23区域号正确"); gotArea = true; continue; }
            if (p is { Kind: 0, Opcode: 24 }) { gotUsers = true; continue; }
            // 道场进出附带的训练技能装载通知或场景跳跃提示
            if (p.Kind == 0 && (p.Opcode is 1233 or 1234 or 1707)) continue;
            throw new InvalidDataException($"换区途中出现未预期包 (kind={p.Kind}, op={p.Opcode})");
        }
        throw new InvalidDataException("换区通知超过有界数量");
    }

    // 收集选角/接任务到屏障之间的所有包，只对成功31 ACK做断言，不依赖1233/1235等附带通知的先后顺序。
    static void AcceptPeer(TcpPeer peer, ushort questId)
    {
        byte lo = (byte)questId, hi = (byte)(questId >> 8);
        peer.Send(31, [31, 0, lo, hi]);
        peer.SendBarrier();
        bool acked = false;
        for (int i = 0; i < 64; i++)
        {
            var p = peer.Read();
            if (p is { Kind: 1, Opcode: 1347 }) { That(acked, $"任务{questId}接取必须有成功ACK31"); return; }
            if (p is { Kind: 1, Opcode: 31 }) { That(p.Body.Length >= 3 && p.Body[0] == 1 && U16(p.Body, 1) == questId, $"任务{questId}接取ACK正文成功"); acked = true; }
        }
        throw new InvalidDataException("接取31响应超过有界数量");
    }

    // ①②③ 端到端 TCP：1269领书→52退房→城镇33(0x40)回01720A00000000；之后剩2679在道场发连招包回退mode6；再验证条件未满2674仍进训练房。
    static async Task ManualExitThenTriggerTcpAsync(ServerOptions source, string dir, TcpTestResources resources)
    {
        await using var f = new TcpTestFixture(source, dir, resources: resources);
        const string account = "p30-manual-tcp";
        var repo = new CharacterRepository(f.Database, resources.Quests);
        var town = resources.Towns.Areas[(10, 4)];
        var gate = town.Gate ?? new Location(10, 4, 575, 350);
        var growth = SelfTestCatalogs.Growth(resources.Archive, resources.Learning);
        ushort id;
        using (var owner = new AccountOwners().Acquire(account, () => { }))
        {
            const byte job = 15, growType = 34, level = 86;
            var seed = CharacterCreation.Prepare("P30Manual", resources.Characters.Get(job), new Location(10, 0, 474, 234),
                resources.Towns.InitialReturn, resources.Learning.Get);
            var free = resources.Learning.FreeSkills(job, growType);
            // 已完成2670–2673与2675–2678，只留2674活跃（复刻线上特工接取2674后又接2679的前一状态）。
            id = repo.Create(owner, seed with
            {
                GrowType = growType, Level = level, AcceptedStoryLevel = 85,
                CompletedQuests = [2670, 2671, 2672, 2673, 2675, 2676, 2677, 2678],
                Skills = free.ToArray(),
                InitialLearning = SkillPointLedger.Synchronize(job, growType, level,
                    SkillLearning.Initialize(job, free, resources.Learning).State! with
                    { Experience = growth.GetLevelStartExperience(level) }, resources.Learning)
            }).Id;
        }
        await f.StartAsync();
        var endpoints = ChannelTcpTests.Endpoints(f);
        byte pvp = ChannelTcpTests.PvpChannelNumber(f);
        // preset=0, u32 titleLen=2 + 2字节标题, u16 map=0, u8 setting=0, u8 kind, u8 mode
        static byte[] RoomReq(byte kind, byte mode) => [0, 2, 0, 0, 0, 0xD1, 0xB5, 0, 0, 0, kind, mode];
        byte[] arcade82 = RoomReq(3, 2);
        byte[] comboReq = RoomReq(1, 0);

        using (var peer = Open(f, account, gamePort: endpoints[pvp], channelNumber: pvp))
        {
            peer.Select(prepared: true); peer.Barrier();
            MoveArea(peer, 1, 800, 250, 0);
            AcceptPeer(peer, 2674);
            MoveArea(peer, 4, gate.X, gate.Y, 1);
            AcceptPeer(peer, 2679);

            // ③ 有活跃可训练2674时，Kind=1 Mode=0 仍进训练房（mode 6 但绑定任务连招实例）。
            peer.Send(50, comboReq); peer.Expect(1, 50, [1]);
            That(ExpectTrainingRoom(peer)[13] == 6, "同时挂2674/2679且2674可连招训练时，决斗练习入口仍进训练连招实例");
            peer.Send(52, [0, 254]); peer.Expect(0, 43, [(byte)id, (byte)(id >> 8), 6, 1, 0, 0, 255, 255]);
            PvpArenaTcpTests.TownReturn(peer, gate); peer.Barrier();

            // 清2674第1通道(0x10)与第2通道(0x20)。
            peer.Send(29, [0, 0, 3]); peer.Expect(1, 29); peer.Barrier();
            peer.Send(33, [33, 0, 0x72, 0x0A, 0x10, 0, 0]); peer.Expect(1, 33); peer.Barrier();
            peer.Send(50, comboReq); peer.Expect(1, 50, [1]); ExpectTrainingRoom(peer);
            peer.Send(33, [33, 0, 0x72, 0x0A, 0x20, 0, 0]); peer.Expect(1, 33); peer.Barrier();
            peer.Send(52, [0, 254]); peer.Expect(0, 43, [(byte)id, (byte)(id >> 8), 6, 1, 0, 0, 255, 255]);
            PvpArenaTcpTests.TownReturn(peer, gate); peer.Barrier();

            // 进mode 82赢4轮，1269领秘笈，随后按真人客户端顺序先52退房回城再发33(0x40)。
            peer.Send(50, arcade82); peer.Expect(1, 50, [1]); ExpectTrainingRoom(peer);
            int[] opponents = [1205, 1206, 1207, 1208];
            for (byte round = 1; round <= 4; round++)
            {
                int opponent = opponents[round - 1];
                peer.Send(1287, Build(w => { w.Write((byte)0); w.Write(opponent); w.Write((byte)4); w.Write(round); w.Write(0u); w.Write((byte)0); w.Write((byte)0); w.Write((ushort)0); w.Write(0u); }));
                peer.Send(1287, Build(w => { w.Write((byte)1); w.Write(opponent); w.Write((byte)4); w.Write(round); w.Write(0u); w.Write((byte)0); w.Write((byte)1); w.Write((ushort)0); w.Write(0u); }));
            }
            peer.Barrier(AssertMissionRewardNotice);
            // 退房前：条件未满或错误参数仍拒。
            peer.Send(33, [33, 0, 0x72, 0x0A, 0x40, 1, 0]); peer.Expect(1, 33, [0, 19, 0]); peer.Barrier();
            peer.Send(1269, []); peer.Expect(0, 14); peer.Barrier();
            That(f.Query("SELECT condition_state FROM character_active_main_quests WHERE character_id=$p0 AND quest_id=2674", id) is [[0L]],
                "1269领书已将2674三通道全部清零");

            peer.Send(52, [0, 254]); peer.Expect(0, 43, [(byte)id, (byte)(id >> 8), 10, 1, 0, 0, 255, 255]);
            PvpArenaTcpTests.TownReturn(peer, gate); peer.Barrier();

            string before = f.Snapshot();
            peer.Send(33, [33, 0, 0x72, 0x0A, 0x40, 0, 0]); peer.Expect(1, 33, [0x01, 0x72, 0x0A, 0, 0, 0, 0]); peer.Barrier();
            That(f.Snapshot() == before, "城镇秘笈收尾33为幂等确认，不新增事务或改动角色资产");
            // 重放同样成功。
            peer.Send(33, [33, 0, 0x72, 0x0A, 0x40, 0, 0]); peer.Expect(1, 33, [0x01, 0x72, 0x0A, 0, 0, 0, 0]); peer.Barrier();

            // ② 只剩2679活跃（或2674全清+2679）时，决斗练习回退进自由练习（mode 6）不被拒。
            peer.Send(50, comboReq); peer.Expect(1, 50, [1]);
            var freeRoom = ExpectTrainingRoom(peer);
            That(freeRoom[13] == 6 && f.Snapshot() == before, "剩2674全清与2679时决斗练习回退自由练习mode 6且不改任务进度");
            peer.Send(52, [0, 254]); peer.Expect(0, 43, [(byte)id, (byte)(id >> 8), 6, 1, 0, 0, 255, 255]);
            PvpArenaTcpTests.TownReturn(peer, gate); peer.Barrier();

            // 交付2674后仅剩2679，决斗练习同样回退自由练习。
            peer.Send(34, [34, 0, 0x72, 0x0A, 255, 255, 1, 0, 255, 255]); peer.Expect(1, 34); QuestLifecycleTcpTests.DrainNotifications(peer);
            string only2679Before = f.Snapshot();
            peer.Send(50, comboReq); peer.Expect(1, 50, [1]);
            That(ExpectTrainingRoom(peer)[13] == 6, "仅剩2679活跃时决斗练习按钮进入自由练习mode 6");
            peer.Send(52, [0, 254]); peer.Expect(0, 43, [(byte)id, (byte)(id >> 8), 6, 1, 0, 0, 255, 255]);
            PvpArenaTcpTests.TownReturn(peer, gate); peer.Barrier();
            That(f.Snapshot() == only2679Before, "只剩2679的自由练习入场退出不改动任务或资产");
        }
        await f.StopAsync();
    }

    // ④ 端到端 TCP：只剩2679时请求Mode=3进入mode 2（difficulty=2，7轮），channel 0x10胜利事实清零并交付2679。
    static async Task QuestStartDifficultyTcpAsync(ServerOptions source, string dir, TcpTestResources resources)
    {
        await using var f = new TcpTestFixture(source, dir, resources: resources);
        const string account = "p30-master-tcp";
        var repo = new CharacterRepository(f.Database, resources.Quests);
        var town = resources.Towns.Areas[(10, 4)];
        var gate = town.Gate ?? new Location(10, 4, 575, 350);
        var growth = SelfTestCatalogs.Growth(resources.Archive, resources.Learning);
        ushort id;
        using (var owner = new AccountOwners().Acquire(account, () => { }))
        {
            const byte job = 15, growType = 34, level = 86;
            var seed = CharacterCreation.Prepare("P30Master", resources.Characters.Get(job), new Location(10, 4, gate.X, gate.Y),
                resources.Towns.InitialReturn, resources.Learning.Get);
            var free = resources.Learning.FreeSkills(job, growType);
            id = repo.Create(owner, seed with
            {
                GrowType = growType, Level = level, AcceptedStoryLevel = 85,
                CompletedQuests = [2670, 2671, 2672, 2673, 2674],
                ActiveMainQuests = [new(0, 2679, 1) { AcceptanceId = Guid.NewGuid() }],
                Skills = free.ToArray(),
                InitialLearning = SkillPointLedger.Synchronize(job, growType, level,
                    SkillLearning.Initialize(job, free, resources.Learning).State! with
                    { Experience = growth.GetLevelStartExperience(level) }, resources.Learning)
            }).Id;
        }
        await f.StartAsync();
        var endpoints = ChannelTcpTests.Endpoints(f);
        byte pvp = ChannelTcpTests.PvpChannelNumber(f);
        using (var peer = Open(f, account, gamePort: endpoints[pvp], channelNumber: pvp))
        {
            peer.Select(prepared: true); peer.Barrier();
            MoveArea(peer, 1, 800, 250, 0);
            MoveArea(peer, 4, gate.X, gate.Y, 1);
            // Mode=3 -> request.Mode-1=2（勇士级）-> mode 2；验证服务端记录ResourceMode=2（通过mode 2的7轮与mode 2对手池可证实）。
            peer.Send(50, [0, 2, 0, 0, 0, 0xD1, 0xB5, 0, 0, 0, 3, 3]); peer.Expect(1, 50, [1]);
            That(ExpectTrainingRoom(peer)[13] == 10, "2679 Mode=3进入街机房间mode 10");
            // mode 1是6轮、mode 2是7轮：用mode 2随机池内的不同APC跑满7轮（TotalRounds=7）才计胜利，验证服务端实例确为mode 2（7轮）而非mode 1（6轮）。
            int[] pool = [1209, 1211, 1212, 56208, 56209, 56210, 56211];
            for (byte round = 1; round <= 7; round++)
            {
                int apc = pool[round - 1];
                peer.Send(1287, Build(w => { w.Write((byte)0); w.Write(apc); w.Write((byte)7); w.Write(round); w.Write(0u); w.Write((byte)0); w.Write((byte)0); w.Write((ushort)0); w.Write(0u); }));
                peer.Send(1287, Build(w => { w.Write((byte)1); w.Write(apc); w.Write((byte)7); w.Write(round); w.Write(0u); w.Write((byte)0); w.Write((byte)1); w.Write((ushort)0); w.Write(0u); }));
            }
            peer.Barrier(AssertMissionRewardNotice);
            // 勇士级胜利事实：channel 0x10 清零2679，回01770A00000000。
            peer.Send(33, [33, 0, 0x77, 0x0A, 0x10, 0, 0]); peer.Expect(1, 33, [1, 0x77, 0x0A, 0, 0, 0, 0]); peer.Barrier();
            peer.Send(52, [0, 254]); peer.Expect(0, 43, [(byte)id, (byte)(id >> 8), 10, 1, 0, 0, 255, 255]);
            PvpArenaTcpTests.TownReturn(peer, gate); peer.Barrier();
            peer.Send(34, [34, 0, 0x77, 0x0A, 255, 255, 1, 0, 255, 255]); peer.Expect(1, 34); QuestLifecycleTcpTests.DrainNotifications(peer);
            That(f.Query("SELECT quest_id FROM character_completed_quests WHERE character_id=$p0 AND quest_id=2679", id) is [[2679L]],
                "2679勇士级胜利后channel 0x10推进并完成交付");
        }
        await f.StopAsync();
    }
}
