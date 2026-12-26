using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Network;
using DfoServer.Network.Builders;
using DfoServer.Network.Handlers;
using DfoServer.Network.Protocol;
using PvfLib;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class DungeonSettlementTests
{
    public static void RunBossRushTimeoutCore()
    {
        int before = Count;
        var clock = new Strongway2019MatchingTests.Clock();
        var rush = new BossRushRunState(BossRushRewardFixtureCatalog(), 120000, clock);
        long start = clock.GetTimestamp();
        That(rush.RemainMilliseconds(start) == 120000, "初始 120 秒");
        clock.Advance(TimeSpan.FromSeconds(60));
        That(rush.RemainMilliseconds(start) == 60000, "按注入时钟扣时");
        clock.Advance(TimeSpan.FromSeconds(60));
        That(rush.RemainMilliseconds(start) == 0 && rush.TryScore(100) && !rush.TryScore(100), "到期归零、同怪计分去重");
        var role = new Character(1, 0, "RushTime", 0, Location, Location);
        var ordinary = CreateRun(role).Run;
        That(ordinary.CompleteBossRushTimeout(ordinary.Snapshot.Identity).Outcome == DungeonRunOutcome.Rejected, "普通图不能强制收尾");
        var (run, authority) = CreateRun(role, entry => entry with { DungeonId = 337, IsBossRush = true, TimeoutMilliseconds = 120000 });
        var id = run.Snapshot.Identity;
        That(run.PrepareConfirmedDeath(authority.Death(id, 20)).Outcome == DungeonRunOutcome.Accepted &&
            run.HasPendingDeath && run.CompleteBossRushTimeout(id).Outcome == DungeonRunOutcome.Rejected,
            "待决死亡不能越过事务收尾");
        Console.WriteLine($"PASS {Count-before} BossRush 超时时钟与状态机");
    }

    public static async Task RunBossRushTimeoutResourcesAsync(PvfArchive pvf, TownCatalog towns, ItemResources items)
    {
        int before = Count;
        var dungeons = DungeonCatalog.Load(pvf);
        var rooms = DungeonRoomCatalog.Load(pvf);
        var drops = DungeonMonsterDropCatalog.Load(pvf);
        var growth = CharacterGrowthCatalog.Load(pvf);
        var kills = DungeonKillExperienceCatalog.Load(pvf);
        var clear = DungeonClearExperienceCatalog.Load(pvf);
        var stats = new CharacterStatComputer(CharacterCatalog.Load(pvf, items.Items));
        using var f = new Strongway2019MatchingTests.Fixture(towns);
        using var owner = new AccountOwners().Acquire("rush-timeout", () => { });
        var valley = towns.Areas.Values.First(area => area.DungeonWorldMap is { } world &&
            towns.DungeonMaps.TryGetValue(world, out var map) && map.Options.Any(option => option.DungeonId == 337));
        var point = valley.Gate ?? new Location(valley.Town, valley.Area, 300, 250);
        var role = f.Repository.Create(owner, new NewCharacter("RushTime", point, point) { Level = 95,
            InitialLearning = new(growth.GetLevelStartExperience(95), [new(0, 0, 0, []), new(1, 0, 0, [])]),
            DungeonState = new(256, 0, 0, 0, 0) });
        var session = new GameSession(f.Repository, towns, owner, timeProvider: f.Clock);
        session.Select(role.Slot, resumeTown: true);
        session.MarkReady();
        using var log = new ServerLog(Path.Combine(Path.GetDirectoryName(f.DatabasePath)!, "logs"));
        using var stop = new CancellationTokenSource();
        using var output = new MemoryStream();
        var frames = new List<(ushort Code, byte[] Body)>();
        await using var sender = new GameConnectionSender(owner, output, stop, 0,
            (_, code, _, body, _) => frames.Add((code, body.ToArray())));
        var context = new GameConnectionContext(new(337, System.Net.IPAddress.Loopback, output, stop), owner, session, sender);
        var handler = new DungeonSettlementHandler(log, dungeons, clear, growth, new(towns, stats, null, items.EpicPieces),
            rooms, drops, items.Items, new(stats), items.EpicPieces);
        handler.PreparePartyContext(context);
        var commands = new GameCommandRegistry();
        handler.Register(commands);
        commands.Seal();
        var report = new Packet(1, (ushort)CmdPacketType.SET_PLAY_RESULT, DungeonSettlementProtocolTests.Report(role.Id, 99));
        FormalDungeonReceipt Enter()
        {
            frames.Clear();
            var entry = session.EnterFormalDungeon(337, 0, 0, dungeons, rooms, drops, items.Items, pieces: items.EpicPieces);
            That(entry is not null, "337 准入：" + session.LastFormalDungeonRejection);
            var loaded = session.CompleteFormalDungeonLoading()!;
            That(loaded.BossRushStart is { RemainMilliseconds: 120000 } && session.CaptureBossRushTimeout() is null &&
                session.CompleteBossRushTimeoutForReport() is null, "未到期不抢跑");
            return loaded;
        }
        async Task Return()
        {
            That(session.FormalDungeonResultFocus() is not null &&
                await commands.DispatchAsync(context, new Packet(1, (ushort)CmdPacketType.EPLP_COMMAND, [1, 2])) == CommandResult.Handled &&
                session.Phase == SessionPhase.Town, "CMD72 结果回城");
        }
        var first = Enter();
        That(clear.Calculate(dungeons.Get(337), 0, 0).TotalExperience > 0 || first.Entry.AllowsZeroClearExperience, "337 通关经验可提交");
        f.Clock.Advance(TimeSpan.FromSeconds(120));
        var old = session.CaptureBossRushTimeout()!;
        var notify = session.BossRushTimeoutArrived!;
        session.CommandGate.Wait();
        try { await notify(old); }
        finally { session.CommandGate.Release(); }
        That(frames.Count == 0 && session.IsCurrentBossRushTimeout(old), "忙门跳过不丢下一轮");
        await notify(old);
        await notify(old);
        That(frames is [(31, { Length: 0 })] && session.Phase == SessionPhase.Settlement &&
            session.CaptureBossRushTimeout() is null && session.CompleteBossRushTimeoutForReport() is { ZeroDeaths: true }, "只发一次空 31");
        That(await commands.DispatchAsync(context, report) == CommandResult.Handled && frames is [_, (1489, { Length: 7 })], "31 后 46 只回 1489");
        await Return();
        var empty = Enter();
        f.Clock.Advance(TimeSpan.FromSeconds(120));
        await notify(old);
        That(frames.Count == 0 && session.Phase == SessionPhase.Dungeon, "旧 timeout 不影响新一局");
        That(await commands.DispatchAsync(context, report) == CommandResult.Handled &&
            await commands.DispatchAsync(context, report) == CommandResult.Handled && frames is [(1489, var body)] &&
            body.SequenceEqual(BossRushPackets.Result(0, 0)) && session.Selected!.Revision == empty.Character.Revision &&
            session.CaptureBossRushTimeout() is null, "空局抢跑只发一次无奖 1489，不提交、不补发 31");
        await Return();
        var current = Enter();
        if (!current.Monsters.Monsters.Any(m => m.IsBlocking))
        {
            That(session.MoveFormalDungeon(3, 2) is not null, "进入计分房间");
            current = session.CompleteFormalDungeonLoading()!;
        }
        var monster = current.Monsters.Monsters.First(m => m.IsBlocking);
        var observation = FormalDungeonSessionTests.Observation(current, monster);
        var death = session.ObserveFormalDungeonDeath(observation, kills, growth);
        That(death.Outcome == DungeonRunOutcome.Accepted && death.BossRushHud is { Score: > 0 }, "真实击杀计分");
        f.Clock.Advance(TimeSpan.FromSeconds(120));
        var pending = session.CaptureBossRushTimeout()!;
        var identity = pending.Run.Snapshot.Identity;
        int score = pending.Rush.Score;
        That(await commands.DispatchAsync(context, report) == CommandResult.Handled && session.FormalDungeonResultFocus() is not null,
            "有击杀 46 抢跑经正常事务结算");
        That(pending.Run.Phase == SinglePlayerDungeonPhase.Settlement && pending.Run.ClearFact is { ClearMap: null,
            ConfirmedDeathEvents.Count: 1 } fact && fact.Identity == (identity with { Epoch = identity.Epoch + 1 }) &&
            pending.Run.CompleteBossRushTimeout(identity).Outcome == DungeonRunOutcome.Rejected, "冻结死亡、只推进一次、不伪造终末");
        That(session.ObserveFormalDungeonDeath(observation, kills, growth).Outcome != DungeonRunOutcome.Accepted &&
            pending.Rush.Score == score, "迟到死亡不再计分");
        var revision = session.Selected!.Revision;
        That(await commands.DispatchAsync(context, report) == CommandResult.Handled && session.Selected!.Revision == revision &&
            frames.Count(x => x.Code == 1489) == 1 && frames.All(x => x.Code is not (31 or 34 or 35 or 115)) &&
            frames.Single(x => x.Code == 1489).Body.AsSpan(0, 6).SequenceEqual(BossRushPackets.Result(pending.Rush.Rank, score).AsSpan(0, 6)),
            "重复 46 不重复发放，1489 只信服务端分数");
        Console.WriteLine($"PASS {Count-before} BossRush 337 超时通知、抢跑、结算与回城");
    }
}
