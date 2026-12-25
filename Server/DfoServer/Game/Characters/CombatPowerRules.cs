using System.Text.Json;
using System.Text.Json.Serialization;

namespace DfoServer.Game.Characters;

internal enum CombatPowerAttackKind { Percent, FixedPhysical, FixedMagical, Mixed }
internal enum CombatPowerSetPieceMode { SumThresholds, HighestThreshold }

internal sealed record CombatPowerRules
{
    public sealed record JobRule(byte Job, byte GrowLow, CombatPowerAttackKind Kind, double PercentWeight = 0.5);
    public double ElementDivisor { get; init; } = 220;
    public double ElementOffset { get; init; } = 1;
    // 校准后基础分系数：单用 1.19556 时 baseExact 仅 ~68（面板类提升几乎不影响总分）；校准到 176 使 95 级剑魂基础分 ~1 万，与官方 8764 样例同量级。
    public double BaseCalibration { get; init; } = 176;
    // 装备自身固定分权重：官方第5括号包含每件装备固定分（9upk/17173），按 (基础分 + 权重×装备固定积分) 计入括号外基数；
    // 与 BaseCalibration=176 配套下调到 0.96，使未计新增来源前基准总分与旧 36.7 万基本一致。
    public double EquipmentFixedWeight { get; init; } = 0.96;
    public double WhiteElementDivisor { get; init; } = 220;
    public double SetPieceBp { get; init; } = 100;
    public int[] RarityBonusBp { get; init; } = [0, 50, 100, 150, 250, 150, 200];
    public bool IncludeAvatarInEquipmentBonus { get; init; } = true;
    public bool IncludeGuildMedalInEquipmentBonus { get; init; } = true;
    public bool IncludeTalismanRuneFlatPoints { get; init; } = true;
    public bool EnableRefinementPanelBonus { get; init; } = true;
    public bool EnableAmplificationGrowth { get; init; } = true;
    public double AmplificationGrowthScale { get; init; } = 1.0;
    public bool IncludeEmblems { get; init; } = true;
    public bool IncludeGuardianGems { get; init; } = true;
    public bool EnableUpgradePanelBonus { get; init; } = true;
    // 武器强化每级累计物攻/魔攻近似表（下标=强化等级，0..31）。PVF upgrade.etc 列语义未公开，做成可配本服近似表。
    public int[] UpgradeWeaponAttackBonus { get; init; } = DefaultUpgradeWeaponAttackBonus();
    // 公会勋章每级强化增加的力量/智力（其余四维不影响伤害）。
    public int MedalUpgradeStatPerLevel { get; init; } = 2;
    // 武器锻造每级累计独立攻击表（下标=锻造等级，0..8；默认取 PVF upgrade_separate.etc activestatus upgrade dungeon 8 值）。
    public int[] RefinementIndependentBonus { get; init; } = [0, 42, 94, 156, 228, 310, 402, 504, 616];
    public CombatPowerSetPieceMode SetPieceMode { get; init; } = CombatPowerSetPieceMode.SumThresholds;
    // 官方 10 段：探索…武炼(0..6) + 极尊/绝世/斗皇(7..9)；后 3 档待按补齐后实测 S_full 比例校准。
    public int[] DefaultGradeThresholds { get; init; } = [0, 3500, 9000, 23000, 40000, 65000, 85000, 400000, 600000, 850000];
    public Dictionary<string, int[]> JobGradeOverrides { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> WulinThresholdOverrides { get; init; } = new(StringComparer.Ordinal);

    public static int[] DefaultUpgradeWeaponAttackBonus() =>
        [.. Enumerable.Range(0, 32).Select(level => (int)Math.Round(15 * Math.Pow(level, 1.75), MidpointRounding.AwayFromZero))];
    public Dictionary<string, JobRule> JobKinds { get; init; } = new(StringComparer.Ordinal)
    {
        ["0:3"] = new(0, 3, CombatPowerAttackKind.FixedPhysical),
        ["1:4"] = new(1, 4, CombatPowerAttackKind.FixedPhysical),
        ["12:4"] = new(12, 4, CombatPowerAttackKind.FixedPhysical),
        ["0:4"] = new(0, 4, CombatPowerAttackKind.FixedMagical),
        ["3:4"] = new(3, 4, CombatPowerAttackKind.FixedMagical),
        ["3:5"] = new(3, 5, CombatPowerAttackKind.FixedMagical),
        ["4:1"] = new(4, 1, CombatPowerAttackKind.FixedMagical),
        ["5:4"] = new(5, 4, CombatPowerAttackKind.FixedMagical),
        ["8:5"] = new(8, 5, CombatPowerAttackKind.FixedMagical),
        ["10:0"] = new(10, 0, CombatPowerAttackKind.FixedMagical),
        ["12:2"] = new(12, 2, CombatPowerAttackKind.FixedMagical),
        ["14:1"] = new(14, 1, CombatPowerAttackKind.FixedMagical),
        // 念帝：job/growLow 应通过已装载 CharacterCatalog 核实后按具体键覆盖；默认70%仅作为命名注释的候选。
    };

    public static CombatPowerRules Default { get; } = new();

    public static CombatPowerRules Load(Stream json)
    {
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        options.Converters.Add(new JsonStringEnumConverter());
        var rules = JsonSerializer.Deserialize<CombatPowerRules>(json, options)
            ?? throw new InvalidDataException("战力规则为空");
        rules.Validate();
        return rules;
    }

    public void Validate()
    {
        if (!double.IsFinite(ElementDivisor) || ElementDivisor <= 0 || !double.IsFinite(ElementOffset) ||
            !double.IsFinite(BaseCalibration) || BaseCalibration <= 0 ||
            !double.IsFinite(EquipmentFixedWeight) || EquipmentFixedWeight < 0 || !double.IsFinite(WhiteElementDivisor) || WhiteElementDivisor <= 0 ||
            RarityBonusBp.Length != 7 || RarityBonusBp.Any(x => x < 0) || !double.IsFinite(SetPieceBp) || SetPieceBp < 0 ||
            !double.IsFinite(AmplificationGrowthScale) || AmplificationGrowthScale < 0 || MedalUpgradeStatPerLevel < 0 ||
            UpgradeWeaponAttackBonus.Length is < 1 or > 64 || UpgradeWeaponAttackBonus.Any(x => x < 0) ||
            RefinementIndependentBonus.Length is < 1 or > 64 || RefinementIndependentBonus.Any(x => x < 0))
            throw new InvalidDataException("战力规则数值无效");
        ValidateThresholds(DefaultGradeThresholds, 10);
        foreach (var (key, thresholds) in JobGradeOverrides)
        {
            if (!IsJobKey(key)) throw new InvalidDataException("职业门槛键无效: " + key);
            if (thresholds.Length is not (7 or 10))
                throw new InvalidDataException("职业门槛覆盖必须为7或10个");
            ValidateThresholds(thresholds, thresholds.Length);
        }
        foreach (var (key, value) in WulinThresholdOverrides)
        {
            string[] parts = key.Split(':');
            int[] thresholds = parts.Length == 2 && JobGradeOverrides.TryGetValue(key, out var exact)
                ? exact : DefaultGradeThresholds;
            if (!IsJobKey(key) || value < thresholds[4])
                throw new InvalidDataException("武炼门槛覆盖无效: " + key);
        }
        foreach (var (key, rule) in JobKinds)
            if (!IsJobKey(key) || !double.IsFinite(rule.PercentWeight) || rule.PercentWeight is < 0 or > 1)
                throw new InvalidDataException("职业分类规则无效: " + key);
    }

    public int[] OfficialThresholds(byte job, byte growType)
    {
        string exact = $"{job}:{growType & 0x0f}";
        int[]? overrideArr = JobGradeOverrides.TryGetValue(exact, out var byGrow) ? byGrow :
            JobGradeOverrides.TryGetValue(job.ToString(), out var byJob) ? byJob : null;
        int[] thresholds = new int[10];
        for (int i = 0; i < 10; i++) thresholds[i] = DefaultGradeThresholds[i];
        if (overrideArr is not null)
            for (int i = 0; i < Math.Min(10, overrideArr.Length); i++) thresholds[i] = overrideArr[i];
        int wulin = WulinThresholdOverrides.GetValueOrDefault(exact,
            WulinThresholdOverrides.GetValueOrDefault(job.ToString(), thresholds[6]));
        // 武炼单线覆盖只影响第 6 档（允许按官方个案低于英杰档：命中即武炼）；补齐后的高 3 档保持非降。
        thresholds[6] = wulin;
        for (int i = 7; i < 10; i++) thresholds[i] = Math.Max(thresholds[i], thresholds[i - 1]);
        return thresholds;
    }

    public int GradeOfOfficial(long total, byte job, byte growType)
    {
        int[] thresholds = OfficialThresholds(job, growType);
        int grade = 0;
        for (int i = 1; i < 10; i++) if (total >= thresholds[i]) grade = i;
        return grade;
    }

    static bool IsJobKey(string key)
    {
        string[] parts = key.Split(':');
        return parts.Length is 1 or 2 && byte.TryParse(parts[0], out byte job) && job <= 15 &&
            (parts.Length == 1 || byte.TryParse(parts[1], out byte grow) && grow <= 15);
    }

    static void ValidateThresholds(int[] values, int expectedLength)
    {
        if (values.Length != expectedLength || values[0] != 0 || values.Any(x => x < 0) ||
            values.Zip(values.Skip(1)).Any(pair => pair.First > pair.Second))
            throw new InvalidDataException($"官方段位门槛必须为{expectedLength}个以0开头的单调非降整数");
    }
}
