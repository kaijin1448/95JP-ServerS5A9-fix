using System.Collections.Immutable;
using DfoServer.Game.Characters;
using DfoServer.Game.Pvp;
using DfoServer.GameWorld.Pvp;
using DfoServer.GameWorld.Quests;
using DfoServer.Infrastructure;
using DfoServer.Network.Builders;
using DfoServer.Network.Parsers;
using DfoServer.Network.Protocol;
using DfoServer.GameWorld.Items;
using DfoServer.Game.Inventory.Models;
using DfoServer.Network.Builders.Inventory;
using DfoServer.Network.Projection;

namespace DfoServer.Network.Handlers;

// 普通练习与任务连招、街机各有独立实例，不把普通练习或裸33进度当任务训练胜利。
internal sealed class PvpTrainingHandler(PvpArcadeCatalog arcade,PvpPracticeComboCatalog combos,QuestCatalog quests,ServerLog log,
    CharacterStatComputer stats, ItemCatalog items,GoldLimitCatalog goldLimits,EpicPieceCatalog pieces,DfoServer.GameWorld.Characters.SkillLearningCatalog skills,
    PvpMissionBook? missionBook = null, PvpMissionProjection? missions = null) : IGameCommandModule
{
    public void Register(GameCommandRegistry commands)
    {
        commands.Register(CmdPacketType.ARCADEMODE_PVP_ROUND_INFO,RoundAsync,nameof(PvpTrainingHandler));
        commands.Register(CmdPacketType.PONGUNTOOKUK_REWARD,ManualAsync,nameof(PvpTrainingHandler));
        commands.Register(CmdPacketType.ARCADE_PVP_DATA_COPY,CopyAsync,nameof(PvpTrainingHandler));
        commands.Register(CmdPacketType.PVP_MISSION_COMBO, ComboAsync, nameof(PvpTrainingHandler));
        commands.Register(CmdPacketType.PVP_MISSION_ARCADE_MODE, ArcadeAsync, nameof(PvpTrainingHandler));
    }

    Task<CommandResult> ComboAsync(GameConnectionContext context, Packet packet)
    {
        int index = PvpTrainingRequests.Combo(packet.Body);
        var reward = missionBook is null ? null : context.Session.CompletePvpMissionCombo(index, missionBook);
        bool queued = missions?.QueueRewards(context, reward) != false;
        if (queued && reward is not null) missions?.Queue(context, update: true);
        log.Write("pvp_mission_combo", new { Connection = context.Id, Index = index,
            Committed = reward is not null, Queued = queued });
        return Task.FromResult(CommandResult.Handled);
    }

    Task<CommandResult> ArcadeAsync(GameConnectionContext context, Packet packet)
    {
        byte mode = PvpTrainingRequests.ArcadeMode(packet.Body);
        // 015D7EE3在末轮获胜时发送881，随后才发1287；此信号本身不能证明通关。
        log.Write("pvp_mission_arcade_signal", new { Connection = context.Id, Mode = mode });
        return Task.FromResult(CommandResult.Handled);
    }

    async Task<CommandResult> CopyAsync(GameConnectionContext context,Packet packet)
    {
        byte choice=PvpTrainingRequests.CopyChoice(packet.Body);
        var receipt=context.Session.ChooseTrainingSkills(choice,skills);
        log.Write("pvp_training_copy",new {Connection=context.Id,choice,Committed=receipt is not null});
        if(receipt is not null && context.Session.UsesArenaSkills)
            await SkillProjection.PublishAsync(context,receipt.Character,"pvp_training_copy_skills","pvp_training_copy_combos",
                ()=>context.Session.CanPublishLearning(receipt));
        // 本版未证实1268独立ACK；仅在事务后回放实际正式决斗技能，不造成功正文。
        return CommandResult.Handled;
    }

    async Task<CommandResult> ManualAsync(GameConnectionContext context,Packet packet)
    {
        if(packet.Body.Length!=0) return CommandResult.Unhandled;
        var receipt=context.Session.ObservePvpTrainingTrigger(2674,new(0x40,0,0),quests,true,items,goldLimits,pieces);
        log.Write("pvp_training_manual",new {Connection=context.Id,Accepted=receipt?.Commit is not null});
        if(receipt?.Commit is {ProjectionCurrent:false}) return CommandResult.CloseConnection;
        if(receipt?.Commit is { } commit)
            await context.Notify(NotiPacketType.UPDATE_ITEM_LIST,
                InventoryPackets.Delta(commit.Character.Inventory,InventoryListType.Main,[..commit.Plan.Inventory.ChangedSlots]),
                "pvp_training_manual",()=>context.Session.CanPublishQuestLifecycle(receipt));
        // 015C1DFC只发空1269；物品变动后由0202C140调用015C23A0发33，不虚构独立成功ACK。
        return CommandResult.Handled;
    }

    internal async Task<CommandResult> CreateAsync(GameConnectionContext context,Packet packet)
    {
        var request=PvpTrainingRequests.Create(packet.Body);
        // 普通练习覆盖决斗城镇各地区；10/4仍先匹配原接取及训练条件，无活跃训练任务时按自由练习回退。
        if (request is { Kind: 1, MapIndex: 0, Setting: 0, Mode: 0 } &&
            context.Session.Selected is { Position.Town: 10, Position.Area: <= 7 and not 4 })
        {
            var character = context.Session.Selected;
            var practice = context.Session.BeginPvpPractice(context.BlocksTownActions, combos.Resolve(character.Job, (byte)(character.GrowType & 15)), expected: character);
            log.Write("pvp_practice", new { Connection = context.Id, Accepted = practice is not null, Instance = practice?.Instance,
                character.Position.Town, character.Position.Area });
            if (practice is null)
                await context.Reply(CmdPacketType.MAKE_PVP_ROOM, PvpTrainingPackets.Rejected(), "pvp_practice_rejected");
            else
            {
                bool Current() => context.Session.CanPublishPvpPractice(practice);
                await PublishEntryAsync(context, practice.Actor.Character, PracticeRoom(practice.Actor.Character), "pvp_practice", Current);
            }
            return CommandResult.Handled;
        }
        var receipt=request is {Kind:3,MapIndex:0,Setting:0,Mode:>=1 and <=3} or {Kind:1,MapIndex:0,Setting:0,Mode:0}
            ? context.Session.BeginPvpTraining(Prepare,context.BlocksTownActions) : null;
        var standalone = context.Session.Selected;
        var arcadePlan = request.Kind == 3 && request.Mode is >=1 and <=3 && standalone is not null
            ? arcade.Resolve(standalone.Job, (byte)(standalone.GrowType & 15), request.Mode - 1) : null;
        if (receipt is null && request is { Kind: 3, MapIndex: 0, Setting: 0, Mode: > 0 } && arcadePlan is not null &&
            standalone is { Position.Town: 10, Position.Area: <= 7 })
        {
            var practice = context.Session.BeginPvpPractice(context.BlocksTownActions, arcade: arcadePlan, expected: standalone);
            if (practice is not null)
            {
                bool Current() => context.Session.CanPublishPvpPractice(practice);
                await PublishEntryAsync(context, practice.Actor.Character, Room(practice.Actor.Character.Id, false, 10), "pvp_arcade", Current);
                log.Write("pvp_arcade", new { Connection = context.Id, Instance = practice.Instance, Mode = arcadePlan.Mode.Index,
                    Town = standalone.Position.Town, Area = standalone.Position.Area });
                return CommandResult.Handled;
            }
        }
        // 连招/决斗练习入口在所有活跃任务均构造不出连招训练实例（如只剩2679或任务条件已清零）时回退自由练习，不绑定任务或推进进度。
        if (receipt is null && request is { Kind: 1, MapIndex: 0, Setting: 0, Mode: 0 } &&
            standalone is { Position.Town: 10, Position.Area: <= 7 } &&
            !HasComboTrainingCandidate(standalone, quests, combos))
        {
            var practice = context.Session.BeginPvpPractice(context.BlocksTownActions, combos.Resolve(standalone.Job, (byte)(standalone.GrowType & 15)), expected: standalone);
            if (practice is not null)
            {
                bool Current() => context.Session.CanPublishPvpPractice(practice);
                await PublishEntryAsync(context, practice.Actor.Character, PracticeRoom(practice.Actor.Character), "pvp_practice", Current);
                log.Write("pvp_practice", new { Connection = context.Id, Accepted = true, Instance = practice.Instance,
                    Town = standalone.Position.Town, Area = standalone.Position.Area });
                return CommandResult.Handled;
            }
        }
        log.Write("pvp_training",new {Connection=context.Id,packet.Opcode,Accepted=receipt is not null,
            request.Kind,MapIndex=request.MapIndex,Setting=request.Setting,Mode=request.Mode,ResourceMode=receipt?.Run.Entry.Mode?.Index,Rounds=receipt?.Run.Entry.Rounds.Length,
            Instance=receipt?.Run.InstanceId,Town=standalone?.Position.Town,Area=standalone?.Position.Area});
        if(receipt is null) await context.Reply(CmdPacketType.MAKE_PVP_ROOM,PvpTrainingPackets.Rejected(),"pvp_training_rejected");
        else
        {
            bool Current()=>context.Session.CanPublishPvpTraining(receipt);
            await PublishEntryAsync(context, receipt.Run.Entry.Expected, Room(receipt.Run, false), "pvp_training", Current);
        }
        return CommandResult.Handled;

        PvpTrainingEntry? Prepare(Character character)
        {
            byte grow=(byte)(character.GrowType & 15);
            return SelectTrainingCandidate(character,quests,quest =>
            {
                if(request.Kind==1)
                    return PvpTrainingEntry.PrepareCombo(character,quest,combos.Resolve(character.Job,grow));
                var plan=arcade.Resolve(character.Job,grow,PvpTrainingProgress.ArcadeIndex(quest,request.Mode));
                if(plan is null || plan.Mode.Difficulty!=request.Mode-1) return null;
                // 已解析模式池同时用于正式回合校验；不借其它角色或职业提供候选。觉醒高位不参与目录键（&15取转职值，与QuestProfessionReward.Target一致）。
                var source=arcade.Opponents.GetValueOrDefault((character.Job,grow,plan.Mode.Index));
                source ??=new(System.Collections.Frozen.FrozenDictionary<int,ImmutableArray<int>>.Empty,plan.Mode.RandomOpponents);
                return PvpTrainingEntry.Prepare(character,quest,plan.Mode,source) is { } entry
                    ? entry with {Rounds=plan.Allowed,RandomRounds=plan.RandomRounds} : null;
            });
        }
    }

    async Task PublishEntryAsync(GameConnectionContext context, Character character, PvpRoomSnapshot room, string action, Func<bool> guard)
    {
        using var publication = context.Sender.QueuePublication(guard);
        await context.Reply(CmdPacketType.MAKE_PVP_ROOM, PvpTrainingPackets.Created(), $"{action}_created", guard);
        await PublishIdentityAsync(context, character.Id, action, guard);
        await context.Notify(NotiPacketType.PVP_ROOM_INFO, PvpTrainingPackets.Room(room), $"{action}_room", guard);
        // 50036 酒馆 V2 [pvp practice start area] 左区 (497,170,140,50) 中心；只投影本人，不改回城点。
        var spawn = character with { Position = character.Position with { X = 567, Y = 195, Direction = 0 } };
        await context.Notify(NotiPacketType.USER_POSITION, TownPackets.Position(spawn, area: false), $"{action}_position", guard);
    }

    async Task PublishIdentityAsync(GameConnectionContext context, ushort characterId, string action, Func<bool> guard)
    {
        var identity = context.Session.PublicCharacter(characterId);
        if (identity is null) return;
        await context.Notify(NotiPacketType.USERINFO,
            TownPackets.Actor(identity.SkillCharacter, identity.PvpGrade, identity.Channel, adventureName: identity.AdventureName,
                premiumPcRoom: identity.PremiumPcRoom, returningAdventurerType: identity.ReturningAdventurerType, marriage: context.MarriageAppearance),
            $"{action}_actor", guard);
        await context.Notify(NotiPacketType.USERINFO,
            TownPackets.Player(identity.SkillCharacter, stats.Compute(identity.SkillCharacter), identity.AdventureLevel, identity.Channel),
            $"{action}_player", guard);
    }

    // 与 Prepare 的 Kind=1 分支同一 PrepareCombo 合同：存在任一可入场连招训练候选时不回退自由练习。
    internal static bool HasComboTrainingCandidate(Character character, QuestCatalog quests, PvpPracticeComboCatalog combos)
    {
        byte grow = (byte)(character.GrowType & 15);
        foreach (var active in character.ActiveMainQuests)
        {
            if (active.ConditionState == 0 || !quests.TryGet(active.QuestId, out var quest) ||
                !PvpTrainingProgress.Valid(quest, active.ConditionState)) continue;
            if (PvpTrainingEntry.PrepareCombo(character, quest, combos.Resolve(character.Job, grow)) is not null) return true;
        }
        return false;
    }

    // 同一角色可能同时接取多条风云任务（例如多步训练链和2679并行）；按原活动任务顺序尝试，
    // 选出与本次请求匹配且能真正入场的一条。全部不合格才拒绝。
    internal static PvpTrainingEntry? SelectTrainingCandidate(Character character,QuestCatalog quests,
        Func<StoryQuest,PvpTrainingEntry?> prepare)
    {
        foreach(var active in character.ActiveMainQuests)
        {
            if(active.ConditionState==0 || !quests.TryGet(active.QuestId,out var quest) ||
                !PvpTrainingProgress.Valid(quest,active.ConditionState)) continue;
            if(prepare(quest) is { } entry) return entry;
        }
        return null;
    }

    internal async Task<CommandResult> SeatAsync(GameConnectionContext context,Packet packet)
    {
        var request=PvpTrainingRequests.Seat(packet.Body);
        if (context.Session.ReadPvpPractice() is { } practice)
        {
            var left = request is { Seat: 0, State: 254 } ? context.Session.EndPvpPractice(practice) : null;
            if (left is not null)
            {
                await context.Notify(NotiPacketType.PVP_SEAT_STATE, PvpTrainingPackets.LeaveSeat(left.Actor.Character.Id, left.Mode is null ? (byte)6 : (byte)10),
                    "pvp_practice_exit", () => context.Session.CanPublishPvpPractice(left, removed: true));
                TownProjection.QueuePvpReturn(context, left.Actor.Character,
                    () => context.Session.CanPublishPvpPractice(left, removed: true));
            }
            return CommandResult.Handled;
        }
        var run=context.Session.ReadPvpTraining();
        // 原生公共退出发seat/FE；只结束本人私有训练，不泛化普通换座、观战或其它玩家房间。
        var receipt=request is {Seat:0,State:254} && run is not null
            ? context.Session.EndPvpTraining(run.InstanceId) : null;
        log.Write("pvp_training",new {Connection=context.Id,packet.Opcode,Accepted=receipt is not null,request.Seat,request.State});
        if(receipt is not null)
        {
            await context.Notify(NotiPacketType.PVP_SEAT_STATE,PvpTrainingPackets.LeaveSeat(receipt.Run.Entry.Expected.Id,receipt.Run.Entry.IsCombo ? (byte)6 : (byte)10),
                "pvp_training_exit",()=>context.Session.CanPublishPvpTraining(receipt));
            TownProjection.QueuePvpReturn(context, receipt.Run.Entry.Expected,
                () => context.Session.CanPublishPvpTraining(receipt));
        }
        // CMD52没有独立成功ACK合同；清席后显式完成城镇场景投影。
        return CommandResult.Handled;
    }

    Task<CommandResult> RoundAsync(GameConnectionContext context,Packet packet)
    {
        var report=PvpTrainingRequests.Round(packet.Body);
        var current=context.Session.ReadPvpTraining();
        var receipt=current is null ? null : context.Session.ReportPvpTraining(current,report);
        bool accepted = receipt is not null || context.Session.ReportPvpPractice(report);
        if (accepted && missionBook is not null)
        {
            var reward = context.Session.CompletePvpMissionArcade(missionBook);
            if (reward is not null && missions?.QueueRewards(context, reward) != false) missions?.Queue(context, update: true);
        }
        log.Write("pvp_training",new {Connection=context.Id,packet.Opcode,Accepted=accepted,
            report.Event,report.Round,report.TotalRounds,report.Opponent,Instance=current?.InstanceId,
            ResourceMode=current?.Entry.Mode?.Index,ExpectedRounds=current?.Entry.Rounds.Length,ExpectedRound=current?.Round.Round,
            WonAllRounds=receipt?.WonAllRounds==true});
        // 1287没有已证实的ACK消费者；不伪造成功包。任务事务另行消费正式事实。
        return Task.FromResult(CommandResult.Handled);
    }

    internal static PvpRoomSnapshot PracticeRoom(Character character) => Room(character.Id, false, 6);

    internal static PvpRoomSnapshot Room(PvpTrainingRun run,bool removed) => Room(run.Entry.Expected.Id, removed, run.Entry.IsCombo ? (byte)6 : (byte)10);

    static PvpRoomSnapshot Room(ushort id, bool removed, byte mode)
    {
        var seats=Enumerable.Range(0,8).Select(index=>new PvpRoomSeat(0,!removed && index==0 ? id : ushort.MaxValue)).ToImmutableArray();
        // MapIndex 为客户端地图选择序号而非 MAP ID；房间状态对齐手动房等待态，连招 mode=6，街机为 10。
        return new(id,0,1,removed ? (sbyte)-1 : (sbyte)0,0,mode,seats,0,0);
    }
}
