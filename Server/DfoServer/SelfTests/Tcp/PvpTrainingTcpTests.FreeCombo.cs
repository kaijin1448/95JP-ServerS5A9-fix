using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Skills;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static partial class PvpTrainingTcpTests
{
    internal static async Task FreeComboAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        PvpPracticeComboCatalogTests.RunResources(resources.Archive);
        await using var f = new TcpTestFixture(source, Path.Combine(root, "pvp-training-free-combo"), resources: resources);
        const string account = "training-free-combo";
        var repo = new CharacterRepository(f.Database, resources.Quests);
        var town = resources.Towns.Areas[(10, 4)];
        var gate = town.Gate ?? new Location(10, 4, (ushort)town.Default.Bounds[0].Bounds.X, (ushort)town.Default.Bounds[0].Bounds.Y);
        var growth = SelfTestCatalogs.Growth(resources.Archive, resources.Learning);
        ushort id;
        using (var owner = new AccountOwners().Acquire(account, () => { }))
        {
            const byte job = 0, growType = 33, level = 95;
            var seed = CharacterCreation.Prepare("FreeCombo", resources.Characters.Get(job), new Location(10, 0, 474, 234),
                resources.Towns.InitialReturn, resources.Learning.Get);
            var free = resources.Learning.FreeSkills(job, growType);
            id = repo.Create(owner, seed with
            {
                GrowType = growType,
                Level = level,
                AcceptedStoryLevel = level,
                CompletedQuests = [2670, 2671, 2672, 2673, 2674, 2675, 2676, 2677, 2678, 2679],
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
            peer.Send(36, Area(10, 1, 450, 234, 10, 0));
            peer.Expect(0, 23); peer.Expect(0, 24);
            peer.Send(36, Area(10, 4, gate.X, gate.Y, 10, 1));
            peer.Expect(0, 23); peer.Expect(0, 24);
            string before = f.Snapshot();
            byte[] combo = [0, 2, 0, 0, 0, 0xD1, 0xB5, 0, 0, 0, 1, 0];
            peer.Send(50, combo); peer.Expect(1, 50, [1]);
            var room = ExpectTrainingRoom(peer);
            That(room.Length == 43 && U16(room, 2) == id && room[13] == 6,
                "觉醒剑魂完成全部风云训练任务后，道场连招入口按自由练习进入mode6房间");
            peer.Send(52, [0, 254]);
            peer.Expect(0, 43, [(byte)id, (byte)(id >> 8), 6, 1, 0, 0, 255, 255]);
            PvpArenaTcpTests.TownReturn(peer, gate); peer.Barrier();
            That(before == f.Snapshot(), "无活跃风云任务的自由连招练习退出不写任务或角色资产");
        }
        await f.StopAsync();
    }
}
