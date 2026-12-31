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
    static async Task GunBladerAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        await using var f = new TcpTestFixture(source, Path.Combine(root, "pvp-training-gun"), resources: resources);
        const string gunAccount = "training-gun";
        var repo = new CharacterRepository(f.Database, resources.Quests);
        var town = resources.Towns.Areas[(10, 4)];
        var gate = town.Gate ?? new Location(10, 4, (ushort)town.Default.Bounds[0].Bounds.X, (ushort)town.Default.Bounds[0].Bounds.Y);
        var growth = SelfTestCatalogs.Growth(resources.Archive, resources.Learning);
        ushort gunId;
        using (var owner = new AccountOwners().Acquire(gunAccount, () => { }))
        {
            const byte job = 15, growType = 34, level = 85;
            var seed = CharacterCreation.Prepare("GunTrainer", resources.Characters.Get(job), new Location(10, 0, 474, 234),
                resources.Towns.InitialReturn, resources.Learning.Get);
            var free = resources.Learning.FreeSkills(job, growType);
            gunId = repo.Create(owner, seed with
            {
                GrowType = growType,
                Level = level,
                AcceptedStoryLevel = level,
                ActiveMainQuests = [new(0, 2672, 262656) { AcceptanceId = Guid.NewGuid() }, new(1, 2679, 1) { AcceptanceId = Guid.NewGuid() }],
                Skills = free.ToArray(),
                InitialLearning = SkillPointLedger.Synchronize(job, growType, level,
                    SkillLearning.Initialize(job, free, resources.Learning).State! with
                    { Experience = growth.GetLevelStartExperience(level) }, resources.Learning)
            }).Id;
        }
        await f.StartAsync();
        var endpoints = ChannelTcpTests.Endpoints(f);
        byte pvp = ChannelTcpTests.PvpChannelNumber(f);
        using (var gun = Open(f, gunAccount, gamePort: endpoints[pvp], channelNumber: pvp))
        {
            gun.Select(prepared: true); gun.Barrier();
            // PvP频道内普通地区移动按preserve只回23/24，不套普通城镇Travel对3/22的期望。
            gun.Send(36, Area(10, 1, 450, 234, 10, 0));
            gun.Expect(0, 23); gun.Expect(0, 24);
            gun.Send(36, Area(10, 4, gate.X, gate.Y, 10, 1));
            gun.Expect(0, 1233); gun.Expect(0, 1234); gun.Expect(0, 23); gun.Expect(0, 24);
            byte[] gunCombo = [0, 2, 0, 0, 0, 0xD1, 0xB5, 0, 0, 0, 1, 0];
            gun.Send(50, gunCombo); gun.Expect(1, 50, [1]);
            var room = ExpectTrainingRoom(gun);
            That(room.Length == 43 && U16(room, 2) == gunId && room[13] == 6,
                "枪剑士觉醒角色同时接取2672/2679时，连招训练仍按请求选中2672成功进入，不因多候选被拒");
            gun.Send(52, [0, 254]);
            gun.Expect(0, 43, [(byte)gunId, (byte)(gunId >> 8), 6, 1, 0, 0, 255, 255]);
            PvpArenaTcpTests.TownReturn(gun, gate); gun.Barrier();
        }
        await f.StopAsync();
    }
}
