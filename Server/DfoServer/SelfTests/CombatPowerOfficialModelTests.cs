using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Net;
using System.Text;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Network;
using DfoServer.Network.Builders;
using DfoServer.Network.Projection;
using DfoServer.Network.Protocol;
using DfoServer.Persistence;
using PvfLib;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class CombatPowerOfficialModelTests
{
    public static void RunCore()
    {
        int before = Count;
        var rules = CombatPowerRules.Default with
        {
            // 纯公式金样固定使用最初的 COLG 系数；默认值(176/0.96)在上一断言单独校验，真实 JSON 校准在真实路由测试校验。
            BaseCalibration = 1.19556, EquipmentFixedWeight = 1.25,
            WulinThresholdOverrides = new(StringComparer.Ordinal)
            {
                ["0:1"] = 130000, ["2:2"] = 60000
            },
            JobGradeOverrides = new(StringComparer.Ordinal)
            {
                ["1:4"] = [0, 3100, 8100, 23000, 52000, 65000, 85000],
                ["1:2"] = [0, 3000, 7700, 21000, 40000, 65000, 85000]
            }
        };
        rules.Validate();
        var def = CombatPowerRules.Default;
        That(def.ElementDivisor == 220 && def.ElementOffset == 1 && def.BaseCalibration == 176 && def.EquipmentFixedWeight == 0.96,
            "官方属强乘区、校准常数与装备固定分权重默认值");
        That(rules.IncludeAvatarInEquipmentBonus && rules.IncludeGuildMedalInEquipmentBonus && rules.IncludeTalismanRuneFlatPoints &&
            rules.EnableRefinementPanelBonus && rules.EnableAmplificationGrowth && rules.IncludeEmblems && rules.IncludeGuardianGems &&
            rules.EnableUpgradePanelBonus && rules.MedalUpgradeStatPerLevel == 2 && rules.AmplificationGrowthScale == 1.0 &&
            rules.UpgradeWeaponAttackBonus.Length == 32 && rules.RefinementIndependentBonus.Length == 9,
            "P0/P1 补齐开关与可配近似表默认值");
        That(rules.GradeOfOfficial(84999, 2, 0) == 5 && rules.GradeOfOfficial(85000, 2, 0) == 6,
            "通用官方段位武炼边界");
        That(rules.GradeOfOfficial(60000, 2, 0) == 4,
            "无武炼覆盖时低于默认武炼门槛仍是战绝");
        That(rules.GradeOfOfficial(0, 0, 0) == 0 && rules.GradeOfOfficial(3500, 0, 0) == 1,
            "官方七段边界 grade0/grade1");
        That(rules.GradeOfOfficial(9000, 0, 0) == 2 && rules.GradeOfOfficial(23000, 0, 0) == 3,
            "官方七段边界 grade2/grade3");
        That(rules.GradeOfOfficial(40000, 0, 0) == 4 && rules.GradeOfOfficial(65000, 0, 0) == 5,
            "官方七段边界 grade4/grade5");
        That(rules.GradeOfOfficial(129999, 0, 1) == 5 && rules.GradeOfOfficial(130000, 0, 1) == 6,
            "剑魂 0:1 武炼覆盖");
        That(rules.GradeOfOfficial(59999, 2, 2) == 4 && rules.GradeOfOfficial(60000, 2, 2) == 6,
            "枪炮师 2:2 武炼覆盖");
        That(rules.JobGradeOverrides.ContainsKey("1:4") && rules.JobGradeOverrides.ContainsKey("1:2"),
            "柔道/散打精确门槛键存在");
        That(!rules.JobGradeOverrides.ContainsKey("1:3") && !rules.WulinThresholdOverrides.ContainsKey("2"),
            "旧错误裸键与街霸键已移除");
        That(rules.GradeOfOfficial(399999, 2, 0) == 6 && rules.GradeOfOfficial(400000, 2, 0) == 7 &&
            rules.GradeOfOfficial(599999, 2, 0) == 7 && rules.GradeOfOfficial(600000, 2, 0) == 8 &&
            rules.GradeOfOfficial(849999, 2, 0) == 8 && rules.GradeOfOfficial(850000, 2, 0) == 9 &&
            rules.GradeOfOfficial(int.MaxValue, 2, 0) == 9, "官方十段极尊/绝世/斗皇边界");
        That(rules.OfficialThresholds(1, 4).Length == 10 && rules.OfficialThresholds(1, 4)[6] == 85000 &&
            rules.OfficialThresholds(1, 4)[7] == 400000 && rules.OfficialThresholds(1, 4)[8] == 600000 &&
            rules.OfficialThresholds(1, 4)[9] == 850000, "7 项职业覆盖自动补默认高 3 档");
        var tenOverride = rules with
        {
            JobGradeOverrides = new(StringComparer.Ordinal)
            { ["2:0"] = [0, 3000, 8000, 20000, 38000, 62000, 80000, 900000, 1600000, 2500000] }
        };
        tenOverride.Validate();
        That(tenOverride.GradeOfOfficial(899999, 2, 0) == 6 && tenOverride.GradeOfOfficial(900000, 2, 0) == 7 &&
            tenOverride.GradeOfOfficial(2499999, 2, 0) == 8 && tenOverride.GradeOfOfficial(2500000, 2, 0) == 9,
            "10 项职业整档覆盖含高 3 档");
        var disabledRules = rules with { EnableRefinementPanelBonus = false, EnableAmplificationGrowth = false,
            EnableUpgradePanelBonus = false, IncludeEmblems = false, IncludeGuardianGems = false };
        disabledRules.Validate();
        That(!disabledRules.EnableRefinementPanelBonus && !disabledRules.EnableAmplificationGrowth && !disabledRules.EnableUpgradePanelBonus &&
            !disabledRules.IncludeEmblems && !disabledRules.IncludeGuardianGems, "补齐项开关均可显式关闭");
        var json = """{"DefaultGradeThresholds":[0,1,2,3,4,5,6,7,8,9],"JobKinds":{"2:1":{"Job":2,"GrowLow":1,"Kind":"Mixed","PercentWeight":0.7}}}""";
        using (var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json)))
        {
            var loaded = CombatPowerRules.Load(stream);
            That(loaded.JobKinds["2:1"].Kind == CombatPowerAttackKind.Mixed && loaded.JobKinds["2:1"].PercentWeight == 0.7 &&
                loaded.DefaultGradeThresholds.Length == 10, "官方规则 JSON 支持可配置混伤分类与十段门槛");
        }
        bool rejected = false;
        try { (rules with { DefaultGradeThresholds = [0, 2, 1, 3, 4, 5, 6, 7, 8, 9] }).Validate(); }
        catch (InvalidDataException) { rejected = true; }
        That(rejected, "非法非单调门槛被拒绝");
        bool sevenDefaultRejected = false;
        try { (rules with { DefaultGradeThresholds = [0, 3500, 9000, 23000, 40000, 65000, 85000] }).Validate(); }
        catch (InvalidDataException) { sevenDefaultRejected = true; }
        That(sevenDefaultRejected, "默认门槛必须为 10 项");
        using (var fixture = new CharacterScoreNoticeTests.Fixture())
        {
            var snapshot = fixture.Session.CaptureCharacterScoreNotice("notice", "NoticeHero").Snapshot with
            { Worn = [new(5, new(InventoryListType.Equipment, 12), new(1, ItemKind.Equipment, 1))], Job = 2, GrowType = 0 };
            var official = CombatPowerScore.Calculate(snapshot,
                new CharacterStats(0, 0, 1000, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
                _ => new ItemTemplate(1, ItemKind.Equipment, 12, 1, 1, 0, 0, 0, 0, "", ushort.MaxValue, 0, "weapon"),
                _ => [new("equipment physical attack", "+", "", 1000000)], (_, _) => [], _ => null, _ => [],
                new CombatPowerSources(_ => null, _ => null, () => []), rules);
            That(official.BaseScore == 1724 && official.Total == 1724 && official.Grade == 0,
                "官方百分比模型基础分含装备固定分权重(1699+1.25×20=1724)且主属只乘一次: " + official);
            That(official.EquipmentBp == 0 && official.Breakdown.EquipmentBp == 0,
                "官方 EquipmentBp 仅装备加分且不含技攻/所攻");
            That(official.Breakdown.SkillAttackBp == 0 && official.WhiteBp == 0 && official.YellowBp == 0,
                "无词条时白字黄字技攻增量均为零");
            That(official.Rework is { EquipmentPoints: >= 0, AvatarPoints: >= 0 },
                "官方 Rework 装备点数字段可用");
            That(official.Rework is null || official.Rework.ElementalWhiteBp <= official.WhiteBp,
                "属白分量不超过总白字");
            That(official.Rework is { } wire && wire.AvatarPoints <= wire.EquipmentPoints &&
                wire.PhysicalCritBp <= 10000 && wire.MagicalCritBp <= 10000 &&
                official.Total is >= 0 and <= int.MaxValue && official.BaseScore is >= 0 and <= int.MaxValue &&
                official.WhiteBp is >= 0 and <= int.MaxValue && official.YellowBp is >= 0 and <= int.MaxValue &&
                official.CritDamageBp is >= 0 and <= int.MaxValue && official.EquipmentBp is >= 0 and <= int.MaxValue &&
                official.Grade is >= 0 and <= 9 && wire.ElementalWhiteBp is >= 0 and <= int.MaxValue,
                "官方结果满足客户端整数范围、段位、Avatar/Equipment与暴击上限");
            var fixedRules = rules with
            {
                JobKinds = new(StringComparer.Ordinal)
                { ["0:3"] = new(0, 3, CombatPowerAttackKind.FixedPhysical) }
            };
            var fixedSnapshot = snapshot with { Job = 0, GrowType = 3 };
            var fixedScore = CombatPowerScore.Calculate(fixedSnapshot,
                new CharacterStats(0, 0, 1000, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
                _ => new ItemTemplate(1, ItemKind.Equipment, 12, 1, 1, 0, 0, 0, 0, "", ushort.MaxValue, 0, "weapon"),
                _ => [new("separate attack", "+", "", 1000000)], (_, _) => [], _ => null, _ => [],
                new CombatPowerSources(_ => null, _ => null, () => []), fixedRules);
            That(fixedScore.BaseScore == 1724, "物理固伤主属只乘一次且独立攻击单独进入固伤模型（含装备固定分）");
            var zeroFixed = CombatPowerScore.Calculate(snapshot,
                new CharacterStats(0, 0, 1000, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
                _ => new ItemTemplate(1, ItemKind.Equipment, 12, 1, 1, 0, 0, 0, 0, "", ushort.MaxValue, 0, "weapon"),
                _ => [new("equipment physical attack", "+", "", 1000000)], (_, _) => [], _ => null, _ => [],
                new CombatPowerSources(_ => null, _ => null, () => []), rules with { EquipmentFixedWeight = 0 });
            That(zeroFixed.BaseScore == 1699 && zeroFixed.Total == 1699, "EquipmentFixedWeight=0 时不计装备固定分基数");
            bool negativeWeightRejected = false;
            try { (rules with { EquipmentFixedWeight = -0.1 }).Validate(); }
            catch (InvalidDataException) { negativeWeightRejected = true; }
            That(negativeWeightRejected, "负装备固定分权重被拒绝");
            That(fixedScore.Rework is { Independent: > 0, Strength: > 0 },
                "固伤模型输出独立与有效主属");
            var mixedRules = rules with
            {
                JobKinds = new(StringComparer.Ordinal)
                { ["2:1"] = new(2, 1, CombatPowerAttackKind.Mixed, 0.7) }
            };
            var mixedScore = CombatPowerScore.Calculate(snapshot with { Job = 2, GrowType = 1 },
                new CharacterStats(0, 0, 1000, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
                _ => new ItemTemplate(1, ItemKind.Equipment, 12, 1, 1, 0, 0, 0, 0, "", ushort.MaxValue, 0, "weapon"),
                _ => [new("equipment physical attack", "+", "", 1000000), new("separate attack", "+", "", 1000000)], (_, _) => [], _ => null, _ => [],
                new CombatPowerSources(_ => null, _ => null, () => []), mixedRules);
            That(mixedScore.BaseScore > 0 && mixedScore.Total > 0, "混伤权重模型输出正分");
        }
        CheckRealCombatRouting().GetAwaiter().GetResult();
        That(Count - before >= 20, "官方规则测试断言计数");
    }

    static async Task CheckRealCombatRouting()
    {
        string? pvfPath = FindPvf();
        if (pvfPath is null)
        {
            Console.WriteLine("CombatPowerOfficialModelTests: 未找到真实 Script.pvf（可设 DFO_TEST_PVF 指定），跳过真实接线集成断言");
            return;
        }
        using var archive = PvfArchive.Open(pvfPath);
        var itemResources = new ItemResources(archive);
        var characters = CharacterCatalog.Load(archive, itemResources.Items);
        var stats = new CharacterStatComputer(characters);
        using var rulesStream = typeof(CombatPowerRules).Assembly.GetManifestResourceStream("DfoServer.Resources.combat-power-rules.json")
            ?? throw new InvalidDataException("缺少内置 combat-power-rules.json");
        // 与 ServerRuntime 完全一致的 CombatPowerService / SelfCharacterScoreProjection 装配。
        var rules = CombatPowerRules.Load(rulesStream);
        var combat = new CombatPowerService(itemResources.Items, itemResources.CharacterInvestmentMetadata,
            stats, characters, itemResources.CollectBoxes, rules, itemResources.Refinement,
            itemResources.AmplificationGrowth, itemResources.CharacterInvestmentMetadata.ReadEnchantEffects);
        var investment = new CharacterInvestmentService(itemResources.Items, itemResources.CharacterInvestmentMetadata,
            itemResources.CollectBoxes, itemResources.RandomOptions);

        using var f = new CharacterScoreNoticeTests.Fixture();
        string tempRoot = Path.Combine(Path.GetTempPath(), "cp-official-route-" + Guid.NewGuid().ToString("N"));
        GameSession session;
        try
        {
            var repository = new CharacterRepository(Path.Combine(tempRoot, "game.db"));
            var point = new Location(1, 0, 10, 10);
            var map = new TownMap("notice.map", [new(new(0, 0, 20, 20), [], [])], [], false, []);
            var towns = new TownCatalog(new() { [(1, 0)] = new(1, 0, 1, [], [], [], point, map, [], []) }, point, point, new(0, [], []), [], new Dictionary<uint, uint[]>());
            // 使用真实 PVF 中已验证槽位匹配的武器/装备实例构造 Session 快照。
            var worn = new List<InventoryItem>
            {
                new(0, new(InventoryListType.Equipment, 12), new(101040526, ItemKind.Equipment, 1)),
                new(0, new(InventoryListType.Equipment, 14), new(400070094, ItemKind.Equipment, 1)),
                new(0, new(InventoryListType.Equipment, 19), new(400300135, ItemKind.Equipment, 1))
            };
            repository.Create(f.Owner, new NewCharacter("RouteHero", point, point) { Level = 95, Job = 0, GrowType = 0x21, Inventory = new([.. worn]) });
            session = new GameSession(repository, towns, f.Owner, timeProvider: f.Clock);
            session.Select(0);
            session.MarkReady();
        }
        catch
        {
            try { Directory.Delete(tempRoot, true); } catch { }
            throw;
        }

        var begin = session.TryBeginSelfCharacterScore(machine: true);
        var liveV1 = combat.Calculate(begin.Capture!.Snapshot);
        var liveOfficial = combat.CalculateOfficial(begin.Capture.Snapshot);
        session.EndSelfCharacterScore(begin.Capture);
        f.Clock.Advance(1);
        That(!liveOfficial.Partial && liveV1.Total != liveOfficial.Total,
            $"真实穿戴快照 V1 与官方结果可区分且官方完整: v1={liveV1.Total} off={liveOfficial.Total} partial={liveOfficial.Partial}");

        // 补齐项：守护珠/徽章 [enchant] 数值读取，以及强化/增幅成长/锻造对总分的正向贡献。
        var gemCritRows = itemResources.CharacterInvestmentMetadata.ReadEnchantEffects(90053);
        That(gemCritRows.Any(r => r.Stat == "physical critical hit" && r.Mode == "+" && Math.Abs(r.Value - 1.5) < 1e-6),
            "守护珠 [enchant] 解析出物理暴击 1.5");
        var gemHasteRows = itemResources.CharacterInvestmentMetadata.ReadEnchantEffects(90023);
        That(gemHasteRows.Length == 0, "守护珠非增伤词条(攻速)被忽略");
        var baseSnap = begin.Capture.Snapshot with { Job = 0, GrowType = 0x21 };
        var weaponTemplate = new ItemTemplate(101040526, ItemKind.Equipment, 12, 90, 1, 0, 0, 4, 4, "", ushort.MaxValue, 0, "weapon");
        var medalTemplate = new ItemTemplate(100380020, ItemKind.GuildMedal, 32, 90, 1, 0, 0, 4, 4, "", ushort.MaxValue, 0, "medal");
        CombatPowerResult Synth(InventoryItem item, CombatPowerRules r, byte job = 0, byte grow = 1, ItemTemplate? tmpl = null) =>
            CombatPowerScore.Calculate(
                baseSnap with { Worn = [item], Job = job, GrowType = grow },
                new CharacterStats(0, 0, 1000, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
                _ => tmpl ?? weaponTemplate,
                _ => [new("equipment physical attack", "+", "", 1000000), new("separate attack", "+", "", 1000000)],
                (_, _) => [], _ => null, _ => [], new CombatPowerSources(_ => null, _ => null, () => []),
                r, itemResources.Refinement, itemResources.AmplificationGrowth, itemResources.CharacterInvestmentMetadata.ReadEnchantEffects);
        InventoryItem Weapon(byte attr = 0, byte amplifyType = 0, ushort amplifyValue = 0, byte genuine = 0) =>
            new(100, new(InventoryListType.Equipment, 12),
                new(101040526, ItemKind.Equipment, 1) { Attr = attr, AmplifyType = amplifyType, AmplifyValue = amplifyValue, GenuineUpgrade = genuine });
        var plain = Synth(Weapon(), rules);
        var upgraded = Synth(Weapon(attr: 31), rules);
        That(upgraded.BaseScore > plain.BaseScore, $"武器强化+31 计入物攻面板: {plain.BaseScore} -> {upgraded.BaseScore}");
        var amplified = Synth(Weapon(attr: 13, amplifyType: 3, amplifyValue: 13), rules);
        That(amplified.BaseScore > plain.BaseScore, $"增幅+13 成长计入主属性: {plain.BaseScore} -> {amplified.BaseScore}");
        var amplifiedNoGrowth = Synth(Weapon(attr: 13, amplifyType: 3, amplifyValue: 13), rules with { EnableAmplificationGrowth = false });
        That(amplifiedNoGrowth.BaseScore < amplified.BaseScore, "增幅成长开关可关闭");
        var upgradedOff = Synth(Weapon(attr: 31), rules with { EnableUpgradePanelBonus = false });
        That(upgradedOff.BaseScore == plain.BaseScore, "强化面板开关可关闭回到基准");
        var fixed0 = Synth(Weapon(), rules, 0, 3);
        var fixed8 = Synth(Weapon(genuine: 8), rules, 0, 3);
        That(fixed8.Total > fixed0.Total, $"武器锻造+8 独立计入固伤: {fixed0.Total} -> {fixed8.Total}");
        var medalPlain = Synth(new InventoryItem(101, new(InventoryListType.Equipment, 32), new(100380020, ItemKind.GuildMedal, 1)),
            rules, 0, 1, medalTemplate);
        var medalGem = Synth(new InventoryItem(102, new(InventoryListType.Equipment, 32),
                new(100380020, ItemKind.GuildMedal, 1) { GuardianGemKeys = 54UL | (54UL << 16) | (54UL << 32) | (54UL << 48) }),
            rules, 0, 1, medalTemplate);
        That(medalGem.BaseScore > medalPlain.BaseScore, $"勋章守护珠四孔暴击计入基础分: {medalPlain.BaseScore} -> {medalGem.BaseScore}");

        using var stop = new CancellationTokenSource();
        using var stream = new MemoryStream();
        var frames = new List<byte[]>();
        await using var sender = new GameConnectionSender(f.Owner, stream, stop, 0,
            (_, opcode, _, payload, _) => { That(opcode == 1709, "真实战力路由仅投递 AAS_TIPS"); frames.Add(payload.ToArray()); });
        var context = new GameConnectionContext(new(1, IPAddress.Loopback, stream, stop), f.Owner, session, sender);
        var query = new SelfCharacterScoreProjection(investment, combat);
        const string tail = "0123456789abcdef0123456789abcdef";
        string Body(byte[] body)
        {
            int titleLength = BinaryPrimitives.ReadInt32LittleEndian(body);
            int bodyLength = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(4 + titleLength));
            That(Encoding.ASCII.GetString(body, 4, titleLength) == "CP_SCORE/2" &&
                body.Length == 9 + titleLength + bodyLength && body[^1] == 0, "真实路由帧保持 CP_SCORE/2 外层合同");
            return Encoding.ASCII.GetString(body, 8 + titleLength, bodyLength);
        }

        string ordinaryNonce = tail;
        frames.Clear();
        string ordinaryStatus = query.Query(context, ordinaryNonce, 2);
        That(ordinaryStatus == "queued", $"普通 /2 查询入队: status={ordinaryStatus}");
        await sender.DrainAsync();
        var ordinary = Body(frames.Single()).Split('|');
        That(frames.Count == 1 && ordinary.Length == 15 && ordinary[0] == "2" && ordinary[7] == liveOfficial.Total.ToString() &&
            ordinary[13] == liveOfficial.Grade.ToString() && liveOfficial.Grade <= 9, "普通 /2 走 CalculateOfficial 并回 15 段正文");

        f.Clock.Advance(1);
        string reworkNonce = MachineCharacterScorePackets.CombatReworkNoncePrefix + tail[8..];
        frames.Clear();
        That(query.Query(context, reworkNonce, 2) == "queued", "2r 查询入队");
        await sender.DrainAsync();
        That(frames.Count == 2, "2r 回明细与兼容正文两帧");
        var reworkDetails = Body(frames[0]).Split('|');
        var reworkCompatible = Body(frames[1]).Split('|');
        That(reworkDetails.Length == 39 && reworkDetails[0] == "2r" && reworkCompatible.Length == 15 &&
            reworkCompatible[0] == "2" && reworkDetails[7] == liveOfficial.Total.ToString() &&
            reworkCompatible[7] == liveOfficial.Total.ToString() && reworkDetails[13] == reworkCompatible[13] &&
            int.Parse(reworkDetails[13]) <= 9, "2r 明细与兼容正文共享 CalculateOfficial 的 Total/Grade");

        f.Clock.Advance(1);
        frames.Clear();
        That(query.Push(context) == "queued", "Push 查询入队");
        await sender.DrainAsync();
        That(frames.Count == 2, "Push 回明细与兼容正文两帧");
        var pushed = Body(frames[0]).Split('|');
        var pushedCompatible = Body(frames[1]).Split('|');
        That(pushed.Length == 39 && pushed[0] == "2r" && pushedCompatible.Length == 15 &&
            pushed[7] == liveOfficial.Total.ToString() && pushedCompatible[7] == liveOfficial.Total.ToString() &&
            pushed[13] == pushedCompatible[13] && int.Parse(pushed[13]) <= 9, "Push 复用 2r CalculateOfficial 管线");

        f.Clock.Advance(1);
        string detailsNonce = MachineCharacterScorePackets.CombatDetailsNoncePrefix + tail[8..];
        frames.Clear();
        That(query.Query(context, detailsNonce, 2) == "queued", "2d 查询入队");
        await sender.DrainAsync();
        That(frames.Count == 2, "2d 回明细与兼容正文两帧");
        var details = Body(frames[0]).Split('|');
        var detailsCompatible = Body(frames[1]).Split('|');
        That(details.Length == 20 && details[0] == "2d" && detailsCompatible.Length == 15 &&
            details[7] == liveV1.Total.ToString() && detailsCompatible[7] == liveV1.Total.ToString() &&
            (liveV1.Total != liveOfficial.Total ? details[7] != liveOfficial.Total.ToString() : true),
            "2d 走 V1 Calculate 且兼容正文保持 V1 Total");
    }

    static string? FindPvf()
    {
        string? env = Environment.GetEnvironmentVariable("DFO_TEST_PVF");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return Path.GetFullPath(env);
        string bundled = new ServerOptions().PvfPath;
        if (File.Exists(bundled)) return bundled;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "Data", "Pvf", "Script.pvf");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        return null;
    }
}
