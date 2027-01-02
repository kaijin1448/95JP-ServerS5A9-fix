using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Skills;
using DfoServer.Game.Pvp;
using DfoServer.Network;
using DfoServer.Persistence;
using System.Text.Json;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static class PvpArenaTcpTests
{
    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        foreach (byte channelType in new byte[] { 24, 4, 13 })
            await RunOrdinaryAsync(source, root, resources, channelType);
        await PvpTotalTeamTcpTests.RunAsync(source, root, resources);
        await PvpMatchingTcpTests.RunAsync(source, root, resources);
        await PvpTotalBattleTcpTests.RunAsync(source, root, resources);
    }

    internal static void TownPeer(TcpPeer peer, ushort id)
    {
        var actor = peer.Expect(0, 2).Body;
        That(actor[0] == 0 && U16(actor, 121) == id, "决斗大厅同屏发布真实城镇角色");
        var state = peer.Expect(0, 3).Body;
        That(state.Length == 4 && U16(state, 1) == id, "同屏状态绑定原角色");
        var area = peer.Expect(0, 23).Body;
        That(area.Length == 10 && U16(area) == id && area[2] == 10, "同屏区域位于决斗城镇");
        var position = peer.Expect(0, 22).Body;
        That(position.Length == 9 && U16(position) == id, "同屏位置绑定原角色");
    }

    static async Task RunOrdinaryAsync(ServerOptions source, string root, TcpTestResources resources, byte channelType)
    {
        bool ordinaryChannel = channelType == 4;
        PvpRatingTests.RunResources(resources.Archive);
        // 固定当日UTC零点，全部推进最多555秒，不跨越UTC+8的06:00日切；屏障仍逐包严格核验。
        var clock = new Inventory.DailyBoosterTestClock(new DateTimeOffset(DateTimeOffset.UtcNow.UtcDateTime.Date, TimeSpan.Zero));
        await using var f = new TcpTestFixture(source, Path.Combine(root, $"pvp-manual-{channelType}"), resources: resources, clock: clock);
        var repository = new CharacterRepository(f.Database, resources.Quests);
        Console.WriteLine("PVP fixture: repository initialized");
        var growth = SelfTestCatalogs.Growth(resources.Archive, resources.Learning);
        using (var owners = new AccountOwners().Acquire("arena-tcp-host", () => { })) Seed(owners, "ArenaTCPHost");
        using (var owners = new AccountOwners().Acquire("arena-tcp-guest", () => { })) Seed(owners, "ArenaTCPGst");
        Console.WriteLine("PVP fixture: characters prepared");
        await f.StartAsync();
        var endpoints = ChannelTcpTests.Endpoints(f);
        byte pvp = channelType switch { 4 => 51, 13 => 55, _ => ChannelTcpTests.PvpChannelNumber(f) };
        int battleSeconds = ordinaryChannel ? 180 : 240;
        using var host = Open(f, "arena-tcp-host", gamePort: endpoints[pvp], channelNumber: pvp);
        That(host.LoginEndpoint[3] == channelType, "手动房 LOGIN 保留普通4、自由13、传统24的实际类型");
        host.Select(prepared: true);
        host.Barrier();
        using var guest = Open(f, "arena-tcp-guest", gamePort: endpoints[pvp], channelNumber: pvp);
        guest.Select(prepared: true, presentTownPeers: [host.Id]);
        guest.Barrier();
        TownPeer(host, guest.Id);
        host.Barrier();
        var stableColumns = f.Query("PRAGMA table_info(characters)").Select(row => (string)row[1]).Where(column => column is not ("revision" or "inventory_items_revision"));
        string StableCharacters() => f.Snapshot("SELECT " + string.Join(',', stableColumns.Select(column => "\"" + column + "\"")) + " FROM characters ORDER BY id");
        string OtherItems() => f.Snapshot("SELECT * FROM character_inventory_items WHERE json_extract(item_core,'$.ItemId')<>10092640 ORDER BY item_uid");
        string before = StableCharacters(), beforeItems = OtherItems();
        var revisions = f.Query("SELECT id,revision FROM characters").ToDictionary(row => (long)row[0], row => (long)row[1]);
        var itemRevisions = f.Query("SELECT id,inventory_items_revision FROM characters")
            .ToDictionary(row => (long)row[0], row => (long)row[1]);
        long auditStart = (long)f.Query("SELECT COALESCE(MAX(audit_id),0) FROM inventory_audit_log")[0][0];

        // 预设标题3、地图0、密码pw、普通kind0/mode0。
        host.Send(50, [3, 0, 0, 1, 2, 0, 0, 0, (byte)'p', (byte)'w', 0, 0]);
        host.Expect(1, 50, [1]);
        Actor(host, host.Id);
        WaitingPlayer(host, host.Id);
        byte[] created = host.Expect(0, 41).Body;
        ushort room = U16(created, 2);
        // 请求里的 0 是随机地图行；服务端建房时固定成实体序号，41/42/45 全程一致。
        ushort createdMap = U16(created, 7);
        That(createdMap is >= 1 and <= 5, "随机地图序号在建房时固定为实体序号");
        Room(created, room, 1, 0, createdMap, (0, host.Id, 0));
        Room(guest.Expect(0, 41).Body, room, 1, 0, createdMap, (0, host.Id, 0));
        guest.Send(51, Build(w => { w.Write(room); w.Write((byte)0); }));
        guest.Expect(1, 51, [0, 4, 0]);
        guest.Send(51, Build(w => { w.Write(room); w.Write((byte)1); w.Write(1u); w.Write((byte)'x'); }));
        guest.Expect(1, 51, [0, 19, 0]);
        guest.Barrier();
        host.Barrier();
        guest.Send(51, Build(w => { w.Write(room); w.Write((byte)1); w.Write(2u); w.Write(new byte[] { (byte)'p', (byte)'w' }); }));
        Actor(guest, host.Id);
        Actor(guest, guest.Id);
        WaitingPlayer(guest, host.Id);
        WaitingPlayer(guest, guest.Id);
        Room(guest.Expect(0, 41).Body, room, 1, 0, createdMap, (1, guest.Id, 0));
        guest.Expect(1, 51, new byte[] { 1, 0, 100, 0, 100, 0, 100, 0, 100, 0, 100, 0, 100, 0, 100, 0, 100 });
        Seats(guest, room, 1, (0, host.Id, 0), (1, guest.Id, 0));
        Ready(guest, 0, false); Ready(guest, 1, false);
        Actor(host, guest.Id);
        WaitingPlayer(host, guest.Id);
        Seats(host, room, 1, (0, host.Id, 0), (1, guest.Id, 0));
        Ready(host, 0, false); Ready(host, 1, false);

        await ArenaNativeAsync(checked((int)U32(host.LoginEndpoint, 13 + checked((int)U32(host.LoginEndpoint, 9)))),
            U32(host.LoginEndpoint, 5), U32(guest.LoginEndpoint, 5), host.Id, guest.Id);
        guest.Send(52, [7, 254]); guest.Barrier(); host.Barrier();
        host.Send(52, [1, 254]); host.Barrier(); guest.Barrier();
        host.Send(52, [7, 254]);
        foreach (var peer in new[] { host, guest })
        {
            Seats(peer, room, 1, (0, host.Id, 0), (1, guest.Id, 0), (7, ushort.MaxValue, 254));
            Ready(peer, 0, false); Ready(peer, 1, false);
        }
        host.Send(52, [7, 255]);
        foreach (var peer in new[] { host, guest })
        {
            Seats(peer, room, 1, (0, host.Id, 0), (1, guest.Id, 0));
            Ready(peer, 0, false); Ready(peer, 1, false);
        }
        host.Send(54, [3]);
        foreach (var peer in new[] { host, guest })
        {
            State(peer, room, 1, 0, createdMap, 3);
            Seats(peer, room, 3, (0, host.Id, 1), (1, guest.Id, 2));
            Ready(peer, 0, false); Ready(peer, 1, false);
        }
        host.Send(54, [0]);
        foreach (var peer in new[] { host, guest })
        {
            State(peer, room, 1, 0, createdMap, 1);
            Seats(peer, room, 1, (0, host.Id, 0), (1, guest.Id, 0));
            Ready(peer, 0, false); Ready(peer, 1, false);
        }
        guest.Send(53, [1]);
        Ready(guest, 1, true); Ready(host, 1, true);
        // 随机建房也可能已抽到 1；重选原图不会产生 42，权限和换图都要用不同的目标图验证。
        byte changedMap = createdMap == 1 ? (byte)2 : (byte)1;
        guest.Send(59, [changedMap, 0]);
        guest.Barrier(); host.Barrier();
        host.Send(59, [changedMap, 0]);
        foreach (var peer in new[] { host, guest })
        {
            State(peer, room, 1, 0, changedMap, 1);
            Seats(peer, room, 1, (0, host.Id, 0), (1, guest.Id, 0));
            Ready(peer, 0, false); Ready(peer, 1, false);
        }
        host.Send(54, [2]);
        foreach (var peer in new[] { host, guest })
        {
            State(peer, room, 1, 0, changedMap, 2);
            Seats(peer, room, 2, (0, host.Id, 1), (1, guest.Id, 2));
            Ready(peer, 0, false); Ready(peer, 1, false);
        }
        guest.Send(53, [1]); Ready(guest, 1, true); Ready(host, 1, true);
        guest.Send(52, [3, 2]);
        foreach (var peer in new[] { host, guest })
        {
            Seats(peer, room, 2, (0, host.Id, 1), (3, guest.Id, 2));
            Ready(peer, 0, false); Ready(peer, 3, false);
        }
        host.Send(53, [1]); host.Barrier(); guest.Barrier();
        guest.Send(53, [1]); Ready(guest, 3, true); Ready(host, 3, true);
        host.Send(53, [1]);
        foreach (var peer in new[] { host, guest })
        {
            StartAssembly(peer, host.Id, guest.Id);
            Ready(peer, 0, false); Ready(peer, 3, false);
            peer.Expect(0, 45, [changedMap, 2]);
            State(peer, room, 2, 0, changedMap, 2);
        }
        if (!ordinaryChannel) clock.Advance(TimeSpan.FromSeconds(35));
        else guest.Send(55, Death(guest.Id, host.Id));
        guest.Send(52, [4, 2]); host.Send(59, [0, 0]); host.Send(53, [1]);
        guest.Barrier(); host.Barrier();
        if (ordinaryChannel)
        {
            host.Send(298);
            host.Expect(0, 281, Build(w => w.Write(host.Id))); guest.Expect(0, 281, Build(w => w.Write(host.Id)));
            host.Send(298); host.Send(299, Connections(false)); host.Barrier(); guest.Barrier();
            host.Send(299, Connections(true));
            guest.Send(299, Connections(true));
            host.Barrier(); guest.Barrier();
            guest.Send(298);
            foreach (var peer in new[] { host, guest })
            {
                peer.Expect(0, 281, Build(w => w.Write(guest.Id)));
                peer.Expect(0, 282, []);
            }
        }
        host.Send(55, Death(guest.Id, host.Id));
        guest.Send(55, Death(guest.Id, 60000));
        host.Send(57); guest.Send(57);
        host.Barrier(); guest.Barrier();
        guest.Send(55, Death(guest.Id, host.Id));
        host.Expect(0, 46, [3, 0]); guest.Expect(0, 46, [3, 0]);
        Result(f, host, 0, (host.Id, 1u), (guest.Id, 0u));
        Result(f, guest, 0, (host.Id, 1u), (guest.Id, 0u));
        guest.Send(55, Death(guest.Id, host.Id)); guest.Barrier(); host.Barrier();
        var resultRows = f.Query("SELECT result_json FROM pvp_arena_match_results");
        That(resultRows.Length == 1, "真实TCP死亡及重复报告只保存一条整局回执");
        var savedResult = JsonSerializer.Deserialize<PvpArenaResultRecord>((string)resultRows[0][0])!;
        That(!savedResult.Forfeit && savedResult.Mode == PvpArenaMode.Team && savedResult.Participants.Length == 2 &&
            savedResult.Participants.Single(row => row.CharacterId == host.Id) is
                { Seat: 0, Outcome: PvpArenaOutcome.Win, Account: "arena-tcp-host" } &&
            savedResult.Participants.Single(row => row.CharacterId == guest.Id) is
                { Seat: 3, Outcome: PvpArenaOutcome.Lose, Account: "arena-tcp-guest" },
            "独立读库核对冻结账号、真实角色、挪席后的双方结果，发送失败不能替换本局事实");
        host.Send(57);
        Returned();
        host.Send(57); host.Send(53, [1]); host.Barrier(); guest.Barrier();
        guest.Send(57);
        Returned();
        guest.Send(57); guest.Barrier(); host.Barrier();
        StartAnother();
        clock.Advance(TimeSpan.FromSeconds(ordinaryChannel ? 29 : 35));
        host.Send(57); guest.Send(57); host.Barrier(); guest.Barrier();
        That(f.Query("SELECT count(*) FROM pvp_arena_match_results")[0][0] is 1L, "加载截止前不取消，旧57不能替新局确认返回");
        clock.Advance(TimeSpan.FromSeconds(ordinaryChannel ? 1 : battleSeconds + 15 - 35));
        Result(f, host, 255, (host.Id, 0u), (guest.Id, 0u));
        Result(f, guest, 255, (host.Id, 0u), (guest.Id, 0u));
        That(f.Query("SELECT result_json FROM pvp_arena_match_results").Select(row =>
                JsonSerializer.Deserialize<PvpArenaResultRecord>((string)row[0])!).Count(row =>
                row.Participants.All(player => player.Outcome == (ordinaryChannel ? PvpArenaOutcome.Cancelled : PvpArenaOutcome.Draw))) == 1,
            "无人上报时普通房按加载超时取消，自由和传统房只在战斗及报告宽限到期后按平局结束");
        host.Send(57); Returned(); guest.Send(57); Returned();
        StartAnother(); LoadAll();
        uint[] scores = new uint[8]; scores[0] = 20; scores[3] = 100;
        byte[] timeout = Build(w => { foreach (uint score in scores) w.Write(score); });
        guest.Send(56, timeout); guest.Barrier(); host.Barrier();
        That(f.Query("SELECT count(*) FROM pvp_arena_match_results")[0][0] is 2L, "提前56不能结束本频道资源时长");
        clock.Advance(TimeSpan.FromSeconds(battleSeconds));
        host.Send(56, timeout); host.Barrier(); guest.Barrier();
        That(f.Query("SELECT count(*) FROM pvp_arena_match_results")[0][0] is 2L, "最小值胜方不能冒充最大值报告者");
        guest.Send(56, timeout);
        Result(f, host, 0, (host.Id, 0u), (guest.Id, 0u));
        Result(f, guest, 0, (host.Id, 0u), (guest.Id, 0u));
        guest.Send(56, timeout); guest.Barrier(); host.Barrier();
        host.Send(57); Returned(); guest.Send(57); Returned();
        StartAnother(); LoadAll();
        clock.Advance(TimeSpan.FromSeconds(battleSeconds + 14)); host.Barrier(); guest.Barrier();
        That(f.Query("SELECT count(*) FROM pvp_arena_match_results")[0][0] is 3L, "无报告宽限结束前保留原局");
        clock.Advance(TimeSpan.FromSeconds(1));
        Result(f, host, 255, (host.Id, 0u), (guest.Id, 0u));
        Result(f, guest, 255, (host.Id, 0u), (guest.Id, 0u));
        clock.Advance(TimeSpan.FromSeconds(29)); host.Barrier(); guest.Barrier();
        clock.Advance(TimeSpan.FromSeconds(1)); Returned();
        host.Send(57); guest.Send(57); host.Barrier(); guest.Barrier();
        host.Send(13);
        Left(host, room, 2, 0);
        State(guest, room, 1, 3, changedMap, 2);
        Seats(guest, room, 2, (3, guest.Id, 2));
        Ready(guest, 3, false);
        Room(host.Expect(0, 41).Body, room, 2, 3, changedMap, (3, guest.Id, 2));
        guest.Send(52, [3, 254]);
        Left(guest, room, 2, 3);
        State(host, room, 0, 255, changedMap, 2);
        // 客人进房后目录不再刷新；删除通知沿用他在大厅最后收到的目录字段。
        State(guest, room, 0, 255, createdMap, 1);
        host.Barrier(); guest.Barrier();
        That(before == StableCharacters() && beforeItems == OtherItems(), "决斗保持角色位置、钱包及非证明物品完整状态");
        foreach (var peer in new[] { host, guest })
        {
            var daily = JsonSerializer.Deserialize<PvpDailyMissionDay>((string)f.Query(
                "SELECT state_json FROM character_pvp_daily_missions WHERE character_id=$p0 ORDER BY service_day DESC LIMIT 1", peer.Id)[0][0])!;
            int expectedProof = daily.Entries.Where(row => row.Claimed).SelectMany(row => row.Mission.Rewards).Sum(row => row.Count);
            var proofWrites = f.Query("""
                SELECT action_name,list_type,item_uid_before,item_uid_after,item_id_before,item_id_after,
                  count_before,count_after,count_delta FROM inventory_audit_log
                WHERE audit_id>$p0 AND character_id=$p1 ORDER BY audit_id
                """, auditStart, peer.Id);
            long itemRevisionDelta = 0, proofDelta = 0;
            foreach (var write in proofWrites)
            {
                bool proofCreated = write[2] is DBNull;
                That(write[0] is "pvp_mission_reward" && write[1] is 0L &&
                    write[3] is long uid && uid > 0 && write[5] is 10092640L &&
                    write[6] is long beforeCount && write[7] is long afterCount &&
                    write[8] is long delta && delta > 0 && afterCount == beforeCount + delta &&
                    (proofCreated ? write[4] is DBNull && beforeCount == 0 :
                        write[2] is long oldUid && oldUid == uid && write[4] is 10092640L && beforeCount > 0),
                    "决斗库存写入仅允许正数证明奖励，新堆无旧UID，旧堆保留同一证明UID及真实前后数量");
                // 新堆写item/slot各一次；旧堆删除旧slot、更新item并重插slot，共三次触发。
                itemRevisionDelta += proofCreated ? 2 : 3;
                proofDelta += (long)write[8];
            }
            That(proofWrites.Length >= peer.PvpMissionRewardBatches &&
                (proofWrites.Length == 0) == (peer.PvpMissionRewardBatches == 0) && proofDelta == expectedProof &&
                f.Query("SELECT inventory_items_revision FROM characters WHERE id=$p0", peer.Id) is [[long itemRevision]] &&
                itemRevision == itemRevisions[peer.Id] + itemRevisionDelta,
                "独立库存版本精确等于本段全部合法证明写入，新堆加二、旧堆加三，无奖励角色保持原版本");
            That(f.Query("""
                SELECT COALESCE(SUM(json_extract(item_core,'$.Value')),0) FROM character_inventory_items
                WHERE owner_character_id=$p0 AND json_extract(item_core,'$.ItemId')=10092640
                """, peer.Id) is [[long proof]] && proof == expectedProof &&
                f.Query("SELECT revision FROM characters WHERE id=$p0", peer.Id) is [[long revision]] &&
                revision == revisions[peer.Id] + peer.PvpMissionRewardBatches,
                "唯一资产增量等于已领取每日奖励总和，每批通知绑定一次真实revision推进");
        }
        That(f.Query("SELECT count(*) FROM pvp_arena_match_results")[0][0] is 4L,
            "结果后的离房和房主移交不重复记胜负");
        var ratingRows = f.Query("SELECT character_id,revision,state_json FROM character_pvp_ratings");
        That(ratingRows.Length == 2 && ratingRows.All(row => row[1] is 4L) &&
            JsonSerializer.Deserialize<PvpRatingState>((string)ratingRows.Single(row => Convert.ToInt64(row[0]) == host.Id)[2]) is
                { Experience: 900, Rating: 900, Played: 0 } &&
            JsonSerializer.Deserialize<PvpRatingState>((string)ratingRows.Single(row => Convert.ToInt64(row[0]) == guest.Id)[2]) is
                { Experience: 0, Rating: 900, Played: 0 } &&
            f.Query("SELECT count(*) FROM character_pvp_rating_claims WHERE receipt_json IS NOT NULL")[0][0] is 8L,
            "四局各消费双方来源一次，仅死亡胜局与有效56胜局各加450，取消和平局不加经验，不改匹配分");
        PvpRecordTcpChecks.Score(f, host, host.Id, true);
        PvpRecordTcpChecks.Score(f, guest, host.Id, false);

        void StartAnother()
        {
            guest.Send(53, [1]); Ready(guest, 3, true); Ready(host, 3, true);
            host.Send(53, [1]);
            foreach (var peer in new[] { host, guest })
            {
                StartAssembly(peer, host.Id, guest.Id);
                Ready(peer, 0, false); Ready(peer, 3, false);
                peer.Expect(0, 45, [changedMap, 2]); State(peer, room, 2, 0, changedMap, 2);
            }
        }

        void LoadAll()
        {
            if (!ordinaryChannel) return;
            foreach (var loading in new[] { host, guest })
            {
                loading.Send(298);
                foreach (var peer in new[] { host, guest }) peer.Expect(0, 281, Build(w => w.Write(loading.Id)));
            }
            host.Send(299, Connections(true)); guest.Send(299, Connections(true));
            host.Expect(0, 282, []); guest.Expect(0, 282, []);
        }

        void Returned()
        {
            foreach (var peer in new[] { host, guest })
            {
                State(peer, room, 1, 0, changedMap, 2);
                Seats(peer, room, 2, (0, host.Id, 1), (3, guest.Id, 2));
                Ready(peer, 0, false); Ready(peer, 3, false);
            }
        }

        void Seed(AccountOwners.Lease owner, string name)
        {
            var seed = CharacterCreation.Prepare(name, resources.Characters.Get(0), resources.Towns.InitialReturn,
                resources.Towns.InitialReturn, resources.Learning.Get);
            repository.Create(owner, seed with { Level = 85, AcceptedStoryLevel = 85,
                InitialLearning = SkillPointLedger.Synchronize(0, 0, 85, seed.InitialLearning with
                { Experience = growth.GetLevelStartExperience(85) }, resources.Learning) });
        }
    }

    internal static async Task ArenaNativeAsync(int port, uint a, uint b, ushort host, ushort guest)
    {
        using var first = await NativeChannelTcpTests.Connect(port);
        using var second = await NativeChannelTcpTests.Connect(port);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await NativeChannelTcpTests.Send(first, a);
        await NativeChannelTcpTests.Send(second, b);
        byte[] probe = PartyRelayTests.CheckConnect(1, guest, 3);
        byte[] request = PartyRelayTests.CheckConnect(1, guest, 0);
        byte[] ack = [0, 1, 7, 0, 0, 0, 0, 0];
        byte[] data = [8, 9, 0, 0, 0, 3, 0, 1, 0, 2, 5, 0];
        // 首个连接可能仍在绑定；重试的是宿主发给客人的独立探测。
        var receive = NativeFrame.ReadAsync(second.GetStream(), timeout.Token);
        do
        {
            await first.GetStream().WriteAsync(NativeFrame.Build(a, b, PartyRelayTests.CheckConnect(0, host, 3)), timeout.Token);
            await Task.WhenAny(receive, Task.Delay(50, timeout.Token));
        } while (!receive.IsCompleted);
        That((await receive).Body.SequenceEqual(PartyRelayTests.CheckConnect(0, host, 0)), "Native 房主初查适配");
        async Task Send(byte[] body) => await second.GetStream().WriteAsync(NativeFrame.Build(b, a, body), timeout.Token);
        await Send([..probe, 0, 0, 7, 0, 0, 0, 0, 0]); // 夹带房主席 ACK，整帧拒绝
        await Send([..probe, ..data, ..ack]);
        await Send(ack);
        var reply = await NativeFrame.ReadAsync(first.GetStream(), timeout.Token);
        That(reply.Association == b && reply.Route == a && reply.Body.AsSpan().SequenceEqual((byte[])[..request, ..data, ..ack]),
            "Native 逐记录核席，只改初查，可靠数据及 ACK 原样保留");
        That((await NativeFrame.ReadAsync(first.GetStream(), timeout.Token)).Body.SequenceEqual(ack), "Native 独立 ACK");
    }

    internal static void StartAssembly(TcpPeer peer, ushort first, ushort second, int? relayPort = null)
    {
        Actor(peer, first); Actor(peer, second);
        WaitingPlayer(peer, first); WaitingPlayer(peer, second);
        if (relayPort is { } port)
        {
            byte[] body = peer.Expect(0, 11).Body;
            That(body.Length == 45 && body[0] == 2 && new[] { 11, 33 }.All(at =>
                System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(at)) == port),
                "无双开战时两端使用真实房间中继");
        }
        else peer.Expect(0, 11, [0]);
        peer.Expect(0, 26, [0]);
    }

    internal static void WaitingPlayer(TcpPeer peer, ushort id)
    {
        var body = peer.Expect(0, 2).Body;
        That(body.Length > 36 && body[0] == 1 && U16(body, 1) == 1 && U16(body, 22) == id,
            "等待室或开战装配发送真实角色的完整Player");
    }

    static void Actor(TcpPeer peer, ushort id)
    {
        byte[] body = peer.Expect(0, 2).Body;
        That(body.Length > 123 && body[0] == 0 && U16(body, 1) == 1 && U16(body, 121) == id,
            "房间引用前装载真实成员UID");
    }

    internal static void Result(TcpTestFixture fixture, TcpPeer peer, byte winner,
        params (ushort Id, uint Kills)[] fighters)
    {
        PvpMissionTcpChecks.Update(peer, fixture);
        byte[] record = peer.Expect(0, 48).Body;
        byte[] body = peer.Expect(0, 47).Body;
        var receipts = fixture.Query("SELECT receipt_json FROM character_pvp_rating_claims WHERE receipt_json IS NOT NULL")
            .Select(row => JsonSerializer.Deserialize<PvpRatingReceipt>((string)row[0])!).ToArray();
        var own = receipts.Where(row => row.CharacterId == peer.Id).MaxBy(row => row.Revision)!;
        var frozen = JsonSerializer.Deserialize<PvpArenaResultRecord>((string)fixture.Query(
            "SELECT result_json FROM pvp_arena_match_results WHERE match_id=$p0", own.MatchId.ToString("N"))[0][0])!;
        PvpRecordTcpChecks.Result(fixture, record, own, frozen, receipts);
        That(body.Length == 26 + 23 * fighters.Length && body[0] == winner && U32(body, 1) == 0 &&
            body[5] == own.Change.Grade && U32(body, 6) == unchecked((uint)own.Change.ExperienceDelta) && body[10] == fighters.Length,
            "真实47完整长度、胜席、胜点绝对余额及本人的持久评分回执一致");
        for (int at = 0; at < fighters.Length; at++)
        {
            int start = 11 + at * 23;
            var fighter = fighters[at];
            var fact = frozen.Participants.Single(row => row.CharacterId == fighter.Id);
            That(fact.Kills == fighter.Kills && fixture.Query("SELECT job FROM characters WHERE id=$p0", fighter.Id) is [[long job]] &&
                fact.Job == job, "整局日常来源冻结真实基础职业及有效击杀，与普通/总力实际结果一致");
            That(U16(body, start) == fighter.Id && U32(body, start + 2) == fighter.Kills &&
                body[start + 6] == receipts.Where(row => row.CharacterId == fighter.Id).MaxBy(row => row.Revision)!.Change.Grade &&
                U32(body, start + 7) == 0 && U32(body, start + 11) == 0 && U32(body, start + 15) == 0 &&
                U32(body, start + 19) == fighter.Kills,
                "结果逐行引用真实角色与有效击杀，段位来自已落库回执，未消费字段保留兼容值");
        }
        Bytes(body.AsSpan(11 + 23 * fighters.Length).ToArray(),
            [0, 0, 255, 255, 0, 0, 0, 0, winner == 255 ? (byte)1 : (byte)0, 255, 0, 0, 0, 0, 0],
            "结果尾部按兼容合同保留原值，不伪造提示或追加奖励");
    }

    static void Room(byte[] body, ushort room, byte mode, byte leader, ushort map,
        params (byte Seat, ushort Id, byte State)[] members)
    {
        byte[] expected = Build(w =>
        {
            w.Write((ushort)1); w.Write(room); w.Write((byte)3); w.Write((byte)1);
            w.Write(leader); w.Write(map); w.Write(mode);
            for (byte seat = 0; seat < 8; seat++)
            {
                var match = members.Where(row => row.Seat == seat).ToArray();
                w.Write(match.Length == 0 ? (byte)255 : match[0].State);
                w.Write(match.Length == 0 ? ushort.MaxValue : match[0].Id);
            }
            w.Write((byte)0); w.Write(0u);
        });
        Bytes(body, expected, "正式普通房间按独立八席合同完整核对");
    }

    internal static void Left(TcpPeer peer, ushort room, byte mode, byte seat)
    {
        peer.Expect(0, 43, [(byte)room, (byte)(room >> 8), mode, 1, seat, 0, 255, 255]);
        TownReturn(peer);
    }

    internal static void TownReturn(TcpPeer peer, DfoServer.GameWorld.Towns.Location? expected = null)
    {
        var saved = peer.SavedTownPosition();
        var location = (expected ?? saved) with { Direction = saved.Direction };
        That(location.Town == 10, "决斗退出必须返回本频道决斗城镇");
        peer.Expect(0, 3, [1, (byte)peer.Id, (byte)(peer.Id >> 8), 0]);
        var area = peer.Expect(0, 23).Body;
        var expectedArea = Build(w =>
        {
            w.Write(peer.Id); w.Write(location.Town); w.Write(location.Area);
            w.Write(location.X); w.Write(location.Y); w.Write(location.Direction); w.Write((byte)3);
        });
        Bytes(area, expectedArea, $"决斗退房区域实际{Convert.ToHexString(area)}，预期{Convert.ToHexString(expectedArea)}");
        peer.Expect(0, 24, Build(w =>
        {
            w.Write(location.Town); w.Write(location.Area); w.Write((ushort)1); w.Write(peer.Id);
            w.Write(location.X); w.Write(location.Y); w.Write(location.Direction); w.Write((byte)3); w.Write((byte)1);
        }));
    }

    internal static void Seats(TcpPeer peer, ushort room, byte mode, params (byte Seat, ushort Id, byte State)[] members) =>
        peer.Expect(0, 43, Build(w =>
        {
            w.Write(room); w.Write(mode); w.Write((byte)8);
            for (byte seat = 0; seat < 8; seat++)
            {
                var match = members.Where(row => row.Seat == seat).ToArray();
                w.Write(seat); w.Write(match.Length == 0 ? (byte)255 : match[0].State);
                w.Write(match.Length == 0 ? ushort.MaxValue : match[0].Id);
            }
        }));

    static void Ready(TcpPeer peer, byte seat, bool value) => peer.Expect(0, 44, [seat, value ? (byte)1 : (byte)0]);
    static byte[] Death(ushort victim, ushort killer) => Build(w =>
    { w.Write(victim); w.Write(killer); w.Write((byte)0); w.Write((ushort)100); w.Write(0u); });
    static byte[] Connections(bool success) => Build(w =>
    {
        w.Write((byte)8);
        for (byte seat = 0; seat < 8; seat++) { w.Write(seat); w.Write(success ? (byte)1 : (byte)0); }
    });
    static void State(TcpPeer peer, ushort room, byte state, byte leader, ushort map, byte mode) =>
        peer.Expect(0, 42, Build(w => { w.Write(room); w.Write(state); w.Write(leader); w.Write(map); w.Write(mode); w.Write(0u); }));
}
