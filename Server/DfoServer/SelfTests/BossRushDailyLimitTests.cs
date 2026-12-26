using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using DfoServer.Game.Accounts;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;
using DfoServer.Network.Builders;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class DungeonSettlementTests
{
    public static void RunBossRushDailyLimitCore()
    {
        int before = Count;
        string root = Path.Combine(Path.GetTempPath(), "boss-rush-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(root, "game.db");
        try
        {
            var repository = new CharacterRepository(path);
            const string schema = "SELECT sql FROM sqlite_schema WHERE name='character_boss_rush_rank_rewards'";
            var fresh = Sql(schema);
            That(fresh is string, "新库包含灵魂之冢段位账本");
            Sql("DROP TABLE character_boss_rush_rank_rewards; PRAGMA user_version=224");
            repository = new CharacterRepository(path);
            That(Equals(fresh, Sql(schema)) && Equals(Sql("PRAGMA user_version"), (long)SqliteMigrations.CurrentVersion),
                "v224 升级后段位账本与新库一致");

            var owners = new AccountOwners();
            using var owner = owners.Acquire("rushdaily", () => { });
            var role = repository.Create(owner, Fixture("RushDaily"));
            var items = new ItemCatalog(null!, new Dictionary<int,string>(), new Dictionary<int,string>(), 0);
            items.PrefillTemplates(new Dictionary<int,ItemTemplate>
            {
                [1001] = new(1001, ItemKind.Material, 0, 1, 0, 999, 1, 0, 1, "[free]", 65535, 0, "段位材料")
            });
            var pieces = new EpicPieceCatalog("[piece list]\n60000 70001\n[/piece list]");
            var growth = RushGrowth(Enumerable.Range(0,100).Select(i => (ulong)i * 100000).ToArray(),
                RushSkills([new(1,0)], []), RushProficiency([100000UL]));
            var catalog = BossRushRewardFixtureCatalog();
            var definition = new DungeonDefinition(337,"dungeon/bossrush/core.dgn",null,null,[],[]) { DungeonType="boss rush dungeon" };
            var clock = new BossRushRewardClock(new DateTimeOffset(2026,12,26,5,58,0,TimeSpan.FromHours(8)));
            int grantedAwards = 0;

            Clear(0, [], 0);
            That(repository.LoadBossRushClaimedRank(owner, role.Id, 20261225) == 0, "未领时段位投影为 0");

            // 官服口径：通关 S 一次性领取 S/A/B/C 四档，四个段位各记一次。
            Clear(4, [1,2,3,4], 4);
            That(repository.LoadBossRushClaimedRank(owner, role.Id, 20261225) == 4 &&
                Enumerable.Range(1,4).All(rank => repository.HasBossRushRankReward(owner, role.Id, 20261225, (byte)rank)),
                "通关 S 一次记满 C/B/A/S 四个段位并投影 4");
            Clear(4, [], 4);
            Clear(1, [], 4);
            That(repository.LoadBossRushClaimedRank(owner, role.Id, 20261225) == 4, "同日再打 S 或 C 不再发奖仍投影 4");

            clock.Now = clock.Now.AddMinutes(1);
            Clear(3, [], 4);

            clock.Now = clock.Now.AddMinutes(1);
            Clear(3, [1,2,3], 7, retryAcrossReset: true);
            That(repository.LoadBossRushClaimedRank(owner, role.Id, 20261226) == 3 &&
                repository.LoadBossRushClaimedRank(owner, role.Id, 20261225) == 4 &&
                Enumerable.Range(1,3).All(rank => repository.HasBossRushRankReward(owner, role.Id, 20261226, (byte)rank)) &&
                !repository.HasBossRushRankReward(owner, role.Id, 20261226, 4),
                "跨 6 点后新业务日按段位重新领满 1..3 并重新投影");
            Clear(4, [4], 8);
            That(repository.LoadBossRushClaimedRank(owner, role.Id, 20261226) == 4, "同日已领 A 后再打 S 只补发 S 并投影 4");
            Clear(2, [], 8);

            // GM「奖励次数重置」必须把当日灵魂之冢段位账本也迁出当前周期（保留历史行），否则选图面板仍按旧最高段位显示 0/1。
            var reset = repository.ResetRewardLimits(owner);
            That(reset.BossRushRankRows == 4 &&
                repository.LoadBossRushClaimedRank(owner, role.Id, 20261226) == 0 &&
                !repository.HasBossRushRankReward(owner, role.Id, 20261226, 4) &&
                Equals(Sql("SELECT count(*) FROM character_boss_rush_rank_rewards"), 8L),
                "奖励次数重置把当日段位账本移出当前周期并保留历史行");
            Clear(4, [1,2,3,4], 12);
            That(repository.LoadBossRushClaimedRank(owner, role.Id, 20261226) == 4, "重置后当日可重新领满 1..4");

            // 兼容旧账本：当日已有 A/B 两行、缺 C；再通关 A 只补发 C，之后账本连续。
            clock.Now = new DateTimeOffset(2026,12,27,6,0,0,TimeSpan.FromHours(8));
            Sql($"INSERT INTO character_boss_rush_rank_rewards(character_id,account,day_key,rank) VALUES({role.Id},'{owner.Account}',20261227,2),({role.Id},'{owner.Account}',20261227,3)");
            Clear(3, [1], 15);
            That(repository.LoadBossRushClaimedRank(owner, role.Id, 20261227) == 3 &&
                Enumerable.Range(1,3).All(rank => repository.HasBossRushRankReward(owner, role.Id, 20261227, (byte)rank)),
                "旧账本缺 C 时通关 A 只补发缺失的 C 并补齐 1..3");

            var other = repository.Create(owner, Fixture("RushOther"));
            That(!repository.HasBossRushRankReward(owner,other.Id,20261227,4), "同账号其他角色段位额度独立");
            repository.Delete(owner,repository.LoadDeletionTarget(owner,role.Slot));
            That(Equals(Sql("SELECT count(*) FROM character_boss_rush_rank_rewards"),0L), "删角清理领取事实");

            void Clear(byte rank, byte[] awards, int rows, bool retryAcrossReset = false)
            {
                var (run, authority) = CreateRun(role, entry => entry with
                {
                    DungeonId=337, QuestId=0, ActiveQuestSlot=byte.MaxValue, RouteQuestId=0, IsBossRush=true, TimeoutMilliseconds=120000
                });
                run.AcceptConfirmedDeath(authority.Death(run.Snapshot.Identity,20));
                var rush = new BossRushRunState(catalog,120000);
                foreach (int monster in catalog.Bosses)
                {
                    if (rush.Rank >= rank) break;
                    rush.TryScore(monster);
                }
                int draws = 0;
                int expectedDay = DungeonIncountPolicy.Period(clock.Now).Day;
                var reward = BossRushClearReward.Prepare(rush, role, items, pieces, _ => { draws++; return 0; }, clock.GetUtcNow(),
                    (day, tier) => repository.HasBossRushRankReward(owner, role.Id, day, tier));
                That(reward.Rank == rank && reward.Awards.Select(award => award.Rank).SequenceEqual(awards) && draws == awards.Length,
                    "通关段位一次抽齐 1..rank 内未领段位，只抽未领段位一次");
                That(reward.Rewarded == (awards.Length > 0) && reward.Item?.ItemId == (awards.Length > 0 ? 1001 : null) &&
                    reward.DayKey == expectedDay, "保留实际段位、最高已领奖励与六点业务日");
                var pending = run.PrepareSettlement(run.ClearFact!, [1,2,3], Reward, bossRush:reward).Pending!;
                pending.FreezeBattlePassBossRushReward(definition,run.Entry,rush,clock);
                That((pending.BattlePassBossRushReward?.Matches(run,pending) == true) == (awards.Length > 0) &&
                    (awards.Length > 0 || pending.BattlePassBossRushReward is null), "战令每日8仅接受实际段位交付");
                if (retryAcrossReset)
                {
                    Sql("CREATE TRIGGER fail_rush AFTER INSERT ON character_boss_rush_rank_rewards BEGIN SELECT RAISE(ABORT,'rollback'); END");
                    Reject<SqliteException>(() => repository.CommitDungeonSettlement(owner,role,run,pending,growth), "段位账本故障回滚");
                    Sql("DROP TRIGGER fail_rush");
                    clock.Now = clock.Now.AddMinutes(1);
                }
                var committed = repository.CommitDungeonSettlement(owner,role,run,pending,growth);
                var replay = repository.CommitDungeonSettlement(owner,role,run,pending,growth);
                That(!committed.Duplicate && replay.Duplicate && replay.BossRushReward == reward && committed.BossRushReward == reward,
                    "重放复用原段位结果");
                role = replay.Character;
                grantedAwards += awards.Length;
                That(Equals(Sql("SELECT count(*) FROM character_boss_rush_rank_rewards"), (long)rows) &&
                    awards.All(tier => repository.HasBossRushRankReward(owner,role.Id,reward.DayKey,tier)) &&
                    role.Inventory.Items.Where(i => i.Core.ItemId == 1001).Sum(i => i.Core.Count) == grantedAwards * 10,
                    "重试按冻结日记账，背包与账本只增加一次");
                var result = committed.BossRushReward!;
                var lines = result.ResultLines();
                var packet = BossRushPackets.Result(result.Rank, result.Score, lines);
                int expectedSlots = awards.Length == 0 ? 0 : awards[^1];
                That(packet[1] == rank && packet[6] == expectedSlots && packet.Length == 7 + 8 * expectedSlots &&
                    lines.Length == expectedSlots && Enumerable.Range(1, expectedSlots).All(tier =>
                        lines[tier - 1].IsEmpty ? !awards.Contains((byte)tier)
                            : awards.Contains((byte)tier) && lines[tier - 1] == new BossRushResultLine(1001, 10)) &&
                    (awards.Length == 0 || result.Item is { } top && top.ItemId == 1001 && top.Count == 10),
                    "1489 按段位 1..最高发放段逐行对齐，已领空缺槽 -1 占位，无奖零条目");
            }
        }
        finally { TestFiles.DeleteDirectory(root, true); }
        Console.WriteLine($"PASS BossRush daily limit ({Count-before} checks)");

        object? Sql(string text)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = text;
            return command.ExecuteScalar();
        }
    }

    // 核心组不加载 PVF；只构造本例需要的一级成长表，结算仍走正式仓库。
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    static extern CharacterGrowthCatalog RushGrowth(ulong[] experience, SkillCatalog skills, ProficiencyCatalog proficiency);
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    static extern SkillCatalog RushSkills(SkillPointTableEntry[] sp, SkillPointTableEntry[] tp);
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    static extern ProficiencyCatalog RushProficiency(ImmutableArray<ulong> requirements);
}
