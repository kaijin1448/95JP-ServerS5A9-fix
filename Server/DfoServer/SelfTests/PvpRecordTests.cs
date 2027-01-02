using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Pvp;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Towns;
using DfoServer.Network.Builders;
using DfoServer.Network.Projection;
using DfoServer.Persistence;
using DfoServer.Testing;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class PvpRecordTests
{
    internal static void RunCore()
    {
        int count = Count;
        string root = Path.Combine(Path.GetTempPath(), "S5A9-pvp-record-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var repository = new CharacterRepository(Path.Combine(root, "game.db"));
            var owners = new AccountOwners();
            using var first = owners.Acquire("record-first", () => { });
            using var second = owners.Acquire("record-second", () => { });
            var location = new Location(10, 0, 10, 10);
            var a = repository.Create(first, new NewCharacter("RecordA", location, location));
            var b = repository.Create(second, new NewCharacter("RecordB", location, location));
            var rules = PvpRatingTests.Fixture();
            var calculator = new PvpRatingCalculator(rules);
            var ratings = new PvpRatingSettlement(repository, calculator);
            var projection = new PvpRecordProjection(rules, ratings, new(repository, PvpArenaCatalogTests.Fixture()),
                new(repository, ratings, calculator), repository);
            var initial = calculator.Initial();
            var ranked = new PvpRatingState(6150, 1112, 1112, 0, 4, 3, 0, 1, 3, 0, true);
            Bytes(PvpRecordPackets.Personal(rules, initial, null), PvpRecordTcpChecks.Empty, "角色7无评分初始51B");
            Bytes(PvpRecordPackets.Personal(rules, ranked, null), Convert.FromHexString(
                "03000000000000000618000000000000E02E00000000FFFFFFFF58040000580400000400000000000000000000000000000000"),
                "角色2经验6150、3胜0负1平、RP1112的完整51B");
            var roster = new PvpTotalTeam(Guid.NewGuid(), 1, "战绩", [7, 2, 4]);
            var matchId = Guid.NewGuid();
            PvpRatingReceipt Row(ushort id, int start, int end) => new(matchId, id, first.Account, PvpArenaOutcome.Win,
                0, 1, new(initial with { Experience = start }, initial with { Experience = end },
                    rules.Grade(start), rules.Grade(end)), PvpRatingCalculator.RuleVersion);
            var total = new PvpTotalRatingReceipt(matchId, roster.Id, first.Account, PvpArenaOutcome.Win, 0, 1,
                new(initial, ranked, 0, 0), [Row(4, 15000, 27000), Row(7, 11999, 12001), Row(2, 12000, 11900)],
                PvpRatingCalculator.RuleVersion);
            var expanded = PvpRecordPackets.Personal(rules, initial with { PowerTitle = 9 }, ranked, 1, roster, total);
            That(expanded.Length == 129 && expanded[21] == 9 && TcpPeer.U32(expanded, 22) == 1 &&
                TcpPeer.U32(expanded, 43) == 1112 && TcpPeer.U32(expanded, 47) == 4, "总力129B保留称号、旧等级和队伍评分");
            Bytes(expanded[51..], TcpPeer.Build(w =>
            {
                foreach (var (start, end, from, to) in new[] { (11999, 12001, 0, 1), (12000, 11900, 1, 0), (15000, 27000, 1, 1) })
                {
                    w.Write(start); w.Write(end); w.Write((byte)from); w.Write((byte)to);
                    w.Write(from == 0 ? 0 : 12000); w.Write(from == 0 ? 12000 : 27000);
                    w.Write(to == 0 ? 0 : 12000); w.Write(to == 0 ? 12000 : 27000);
                }
            }), "打乱回执后按冻结名册输出升、降、满级三人各自的上下限");
            That(repository.ReadPvpRecord(first, a.Id) == PvpRecordStatistics.Empty, "新角色查询返回真实空战绩");
            Reject<InvalidOperationException>(() => repository.ReadPvpRecord(first, b.Id), "战绩存储禁止借本人owner读取对方角色");
            var map = new TownMap("record-fixture.map", [new(new(0, 0, 100, 100), [], [])], [], false, []);
            var towns = new TownCatalog(new() { [(10, 0)] = new(10, 0, 1, [], [], [], location, map, [], []) },
                location, location, new(0, [], []), [], new Dictionary<uint, uint[]>());
            // 此处刻意不在重选时补结未到账局，真实等级由 PvpGradeProjectionTests 覆盖。
            var session = new GameSession(repository, towns, first);
            var peer = new GameSession(repository, towns, second);
            session.Select(0); session.MarkReady();
            peer.Select(0); peer.MarkReady();
            var actor = session.CaptureSocialActor()!;
            var query = new PvpRecordQuery(repository, repository);
            foreach (var outcome in new[] { PvpArenaOutcome.Win, PvpArenaOutcome.Win, PvpArenaOutcome.Win, PvpArenaOutcome.Draw })
                Match(PvpRatingMode.Matching, outcome, true);
            var winner = query.Capture(actor, a.Id, 6, true, -1)!;
            var loser = query.Capture(peer.CaptureSocialActor()!, b.Id, 6, true, -1)!;
            Bytes(PvpRecordPackets.Score(winner with { CharacterId = 2 }), Convert.FromHexString(
                "01020006010000" + "0300000000000000030001" + "00000000000000000000000003000000" +
                "00000000010000000000000000000000000000000000000000000000" + "010F00030000000000000001000000"),
                "角色2对职业15的375完整77B，三胜一平");
            Bytes(PvpRecordPackets.Score(loser with { CharacterId = 5 }), Convert.FromHexString(
                "01050006010000" + "0000000000000000000301" + "00000000000000000000000000000000" +
                "03000000010000000000000000000000000000000000000000000000" + "010B00000000000300000001000000"),
                "角色5对职业11的375完整77B，三负一平");
            Match(PvpRatingMode.Matching, PvpArenaOutcome.Lose, true, 0);
            foreach (var outcome in new[] { PvpArenaOutcome.Win, PvpArenaOutcome.Lose,
                PvpArenaOutcome.Win, PvpArenaOutcome.Lose, PvpArenaOutcome.Win, PvpArenaOutcome.Draw,
                PvpArenaOutcome.Win, PvpArenaOutcome.Win })
                Match(PvpRatingMode.Matching, outcome, true, null);
            var expected = new PvpRecordStatistics(8, 3, 2, 5, 3, 2, 2, 3);
            That(repository.ReadPvpRecord(first, a.Id) == expected,
                "十三局真实结算统计胜负平、最近十局、当前及最高连胜，不把较早胜局算入近期");
            Match(PvpRatingMode.Ordinary, PvpArenaOutcome.Win, true);
            Match(PvpRatingMode.Matching, PvpArenaOutcome.Cancelled, true);
            Match(PvpRatingMode.Matching, PvpArenaOutcome.Win, false);
            var reopened = new CharacterRepository(Path.Combine(root, "game.db"));
            That(reopened.ReadPvpRecord(first, a.Id) == expected,
                "普通局、取消及未到账匹配不污染战绩，重开仓储仍读取真实已结算记录");
            var alt = repository.Create(first, new NewCharacter("RecordAlt", location, location));
            var main = projection.Body(first, actor.Character.Id);
            That(PvpRecordProjection.Current(actor) && TcpPeer.U32(main, 0) == 8 && TcpPeer.U32(main, 4) == 3 &&
                TcpPeer.U32(main, 34) == 13, "48个人匹配口径与375一致，不计普通房、取消和未结算来源");
            That(!PvpRecordProjection.Current(actor with { Epoch = actor.Epoch - 1 }) &&
                !PvpRecordProjection.Current(actor with { Character = actor.Character with { } }), "48拒绝旧epoch或同ID不同角色快照");
            var records = new PvpRecordQuery(reopened, reopened);
            Bytes(PvpRecordPackets.Score(records.Capture(actor, a.Id, 6, true, -1)!)[62..],
                Convert.FromHexString("02" + "0000000000000100000000000000" + "0F00030000000000000001000000"),
                "职业0和15独立成行，无职业、普通、取消和未到账均不增加分类");
            That(records.Capture(actor, a.Id, 6, true, -1)?.Statistics == expected &&
                records.Capture(actor, a.Id, 5, true, -1)?.Statistics == PvpRecordStatistics.Empty,
                "当前页查询真实记录，旧赛季页不复制当前数据");
            That(records.Capture(actor, b.Id, 6, false, -1) is null,
                "目录定位与身份捕获之间换角时，不能把另一角色的有效身份当成原请求目标");
            session.ReturnToRoster(); session.Select(alt.Slot); session.MarkReady();
            That(session.Selected!.Id == alt.Id && !PvpRecordProjection.Current(actor), "同账号切角旧48不能发布");
            Bytes(projection.Body(first, session.Selected.Id), PvpRecordTcpChecks.Empty, "切角不沿用上一角色战绩");
            session.ReturnToRoster(); session.Select(0); session.MarkReady();
            Bytes(projection.Body(first, session.Selected!.Id), main, "重选原角色恢复真实个人战绩");
            That(records.Capture(actor, a.Id, 6, true, -1) is null, "小退重选后旧选角身份不能查询或发布");
            actor = session.CaptureSocialActor()!;
            That(records.Capture(actor, a.Id, 6, true, 3) is null && records.Capture(actor, a.Id, 1, true, -1) is null,
                "领域边界拒绝非法页面及成员索引，不依赖网络解析器兜底");
            using var replacement = owners.Acquire(first.Account, () => { });
            Reject<InvalidOperationException>(() => reopened.ReadPvpRecord(first, a.Id), "被接管owner不能继续读取战绩");
            That(records.Capture(actor, a.Id, 6, true, -1) is null, "战绩用例将接管失效转为拒绝，不抛出到连接循环");
            That(reopened.ReadPvpRecord(replacement, a.Id) == expected, "新owner读取相同持久战绩");

            void Match(PvpRatingMode mode, PvpArenaOutcome outcome, bool settle, byte? job = 15)
            {
                var other = outcome == PvpArenaOutcome.Win ? PvpArenaOutcome.Lose :
                    outcome == PvpArenaOutcome.Lose ? PvpArenaOutcome.Win : outcome;
                var result = new PvpArenaResultRecord(Guid.NewGuid(), Guid.NewGuid(), 47, PvpArenaMode.Individual,
                    [new(first.Account, a.Id, 0, 0, outcome)
                        { Job = 11, Rating = mode == PvpRatingMode.Matching ? ratings.Capture(first, a.Id) : null },
                     new(second.Account, b.Id, 1, 1, other)
                        { Job = job, Rating = mode == PvpRatingMode.Matching ? ratings.Capture(second, b.Id) : null }],
                    false, 0) { RatingMode = mode };
                repository.CommitPvpArenaResult(first, result);
                if (!settle) return;
                ratings.Settle(first, a.Id, result.MatchId);
                ratings.Settle(second, b.Id, result.MatchId);
            }
        }
        finally { TestFiles.DeleteDirectory(root, true); }
        Console.WriteLine($"PASS {Count - count} 决斗战绩只读聚合与持久来源断言");
    }
}
