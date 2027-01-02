using System.Buffers.Binary;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Skills;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

// P25 回归：上周通关后未领周奖励的角色，跨周进眩惑之塔点确认后收到 ACK16 246（客户端据此弹「贮藏箱中有未领取的奖励」），
// 而不是静默错误 9；领完上周奖励后可立即入场新周。
internal static class DazzlementWeeklyRewardTcpTests
{
    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        var clock = new Inventory.DailyBoosterTestClock(DateTimeOffset.Parse("2026-10-29T12:00:00+08:00"));
        var period = DazzlementTowerAdmission.At(clock.GetUtcNow());
        int lastWeek = period.Week - 7;
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "dazzlement-weekly-reward"), resources: resources, clock: clock);
        await fixture.StartAsync();

        var catalog = resources.Dungeons.DazzlementTower;
        var area = resources.Towns.Areas.Values.First(row => row.DungeonWorldMap is { } world &&
            resources.Towns.DungeonMaps[world].Options.Any(option => option.DungeonId == 7601));
        var done = area.Quests.Concat(area.AnyQuests.Take(1)).Concat(area.Default.Bounds.SelectMany(row => row.Quests))
            .Concat(area.Default.DungeonGates.SelectMany(row => row.Quests)).Distinct().ToArray();
        var bounds = area.Map(done.ToHashSet()).Bounds.First(row => row.Conditions.Length == 0 && row.Quests.All(done.Contains)).Bounds;
        var position = new DfoServer.GameWorld.Towns.Location(area.Town, area.Area,
            checked((ushort)(bounds.X + bounds.Width / 2)), checked((ushort)(bounds.Y + bounds.Height / 2)));

        Character created;
        using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var candidate = CharacterCreation.Prepare("DazzleWk", resources.Characters.Get(0), position, position, resources.Learning.Get);
            created = new CharacterRepository(fixture.Database).Create(owner, candidate with
            {
                Level = 95, AcceptedStoryLevel = 95, CompletedQuests = done,
                InitialLearning = SkillPointLedger.Synchronize(0, 0, 95, candidate.InitialLearning with
                    { Experience = resources.Growth.GetLevelStartExperience(95) }, resources.Learning)
            });
        }

        // 复刻线上角色「测试角色」2027-01-01 的账本：上周 week=20261224 通关 5 层，基础/可选奖励均未领，储物箱有 5 格。
        var lastSlots = DazzlementTowerProgress.Initial(lastWeek).Slots.ToBuilder();
        lastSlots[0] = lastSlots[0] with { Unlocked = true };
        lastSlots[1] = lastSlots[1] with { Unlocked = true };
        var stash = Enumerable.Range(0, 5).Select(_ => new DazzlementStashEntry(10307460, 1)).ToArray();
        fixture.Sql("""
            INSERT INTO character_dazzlement_tower_progress(character_id,account,week,cleared_floors,
                basic_reward_count,basic_reward_claimed,slots_json,stash_json)
            VALUES($p0,$p1,$p2,5,25,0,$p3,$p4)
            """, created.Id, fixture.Options.DevelopmentAccount, lastWeek,
            System.Text.Json.JsonSerializer.Serialize(lastSlots.ToArray()), System.Text.Json.JsonSerializer.Serialize(stash));

        using var peer = Open(fixture);
        peer.Select(created.Slot, prepared: true, resumeTown: true, room: false);

        // 客户端打开选图时会收到 1608（名单为空或含本周绑定）与 1605 type3；1605 偏移 10 为 hasUnclaimedWeeklySettlement。
        OpenTowerSelection(peer);
        That(peer.DazzlementState is { Length: > 10 } && peer.DazzlementState[10] == 1 && peer.DazzlementState[6] == 0,
            "跨周未领奖励的 1605 置位 hasUnclaimedWeeklySettlement(+0x78)=1 且当日未入场(+0x70)=0");

        string snapshotBefore = fixture.Snapshot();
        // 线上 2027-01-01 22:13:04 实机原始 25B CMD16 请求体（DungeonIndex=7601）。
        peer.Send(16, Convert.FromHexString("B11D00000000000000FFFF00000000000000000000FFFFFFFF"));
        peer.Expect(1, 16, [0, 246, 0, 0]);
        peer.Barrier();
        That(fixture.Snapshot() == snapshotBefore,
            "上周未领奖拒绝回 ACK16 246 且不写库（不消耗入场次数、不占本周绑定名额、不重置上周奖励）");

        // 玩家按提示到希莫娜贮藏箱领取上周奖励：选 0 号基础奖励须同时选满 2 个已解锁可选槽（防锁死规则）。
        byte[] claim = new byte[33];
        claim[0] = 4;
        for (int slot = 0; slot < 4; slot++) BinaryPrimitives.WriteInt32LittleEndian(claim.AsSpan(1 + slot * 8), -1);
        BinaryPrimitives.WriteUInt32LittleEndian(claim.AsSpan(5), checked((uint)catalog.BasicRewardItemId));
        BinaryPrimitives.WriteInt32LittleEndian(claim.AsSpan(9), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(claim.AsSpan(13), 10307460);
        BinaryPrimitives.WriteInt32LittleEndian(claim.AsSpan(17), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(claim.AsSpan(21), 10307460);
        peer.Send(1592, claim);
        // 服务端先提交背包差量 NOTI14、1608→1605，再回 ACK1592 [1]。
        bool ackClaim = false;
        for (int i = 0; i < 30 && !ackClaim; i++)
        {
            var packet = peer.Read();
            if (packet is { Kind: 0, Opcode: 14 }) continue;
            if (packet is { Kind: 0, Opcode: 1608 }) { peer.ExpectDazzlementBindings(packet); continue; }
            if (packet is { Kind: 1, Opcode: 1592 }) { Bytes(packet.Body, [1], "跨周上周奖励领取成功"); ackClaim = true; }
        }
        That(ackClaim, "1592 在有效包序内返回成功回执");

        // 领完上周奖励后同一角色无需换角/重登即可进入新周眩惑之塔。
        OpenTowerSelection(peer);
        That(peer.DazzlementState[10] == 0, "领奖后新 1605 清除 hasUnclaimedWeeklySettlement 标志");
        peer.Send(16, Convert.FromHexString("B11D00000000000000FFFF00000000000000000000FFFFFFFF"));
        var bindings = peer.Expect(0, 1608).Body;
        That(bindings.Length >= 5, "领奖后首次入场1608下发本周已绑定名单");
        var state = peer.Expect(0, 1605).Body;
        That(state.Length > 10 && state[10] == 0, "入场前 1605 不再携带上周未领奖标志");
        uint dungeonId = U32(peer.Expect(0, 28).Body, 0);
        That(catalog.IsDungeon(checked((int)dungeonId)), "领取上周奖励后 CMD16 正常下发 NOTI28 眩惑地下城信息");
        peer.Expect(0, 29);

        static void OpenTowerSelection(TcpPeer p)
        {
            p.Send(15, new byte[4]);
            p.Expect(1, 15, [1]);
            p.Expect(0, 3, [1, (byte)p.Id, (byte)(p.Id >> 8), 1]);
            p.Expect(0, 1536);
            p.Expect(0, 1303);
            p.ExpectAltarEnterCounts();
            p.ExpectDazzlementBindings();
            // SelectTowerMap 之后还有 NOTI27，以及 HEAD 在 27 之后追加的 BossRush 1487（boss_rush_claim_rank_sync）。
            p.Expect(0, 27);
            p.Expect(0, 1487);
        }
    }
}
