using System.Collections.Immutable;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Characters;

// 共享只读目录；按冻结快照计算官方风格战斗力，不持有角色、不访问网络/数据库。
internal sealed class CombatPowerService(ItemCatalog items, CharacterInvestmentMetadataCatalog metadata,
    CharacterStatComputer? stats, CharacterCatalog characters, CollectBoxCatalog? boxes = null,
    CombatPowerRules? officialRules = null, EquipmentRefinementCatalog? refinement = null,
    AmplificationGrowthCatalog? amplificationGrowth = null,
    Func<int, ImmutableArray<CombatEffectRow>>? stackableEnchant = null)
{
    readonly CombatPowerRules officialRules = officialRules ?? CombatPowerRules.Default;

    public CombatPowerResult Calculate(CharacterInvestmentSnapshot snapshot) => Calculate(snapshot, false);

    public CombatPowerResult CalculateReworked(CharacterInvestmentSnapshot snapshot) => Calculate(snapshot, true);

    public CombatPowerResult CalculateOfficial(CharacterInvestmentSnapshot snapshot) => Calculate(snapshot, true, true);

    CombatPowerResult Calculate(CharacterInvestmentSnapshot snapshot, bool reworked, bool official = false)
    {
        CharacterStats? level = null;
        try { level = stats?.ComputeLevelBaseStats(snapshot.Job, snapshot.GrowType, snapshot.Level); }
        catch (Exception error) when (error is InvalidDataException or KeyNotFoundException or ArgumentOutOfRangeException or OverflowException)
        { level = null; }
        string profession = "";
        try { profession = characters.Get(snapshot.Job).GrowthOptions.DisplayName(snapshot.GrowType); }
        catch (InvalidDataException) { /* 角色职业暂不可用时仍返回已有战力。 */ }
        var sources = reworked ? new CombatPowerSources(items.Talisman, items.Rune, () => ReadCollectBox(snapshot)) : null;
        return CombatPowerScore.Calculate(snapshot, level, items.Get, metadata.ReadCombatEffects,
            metadata.ReadCombatEnchant, metadata.ReadCombatSetId, metadata.ReadCombatSetTiers, sources,
            official ? officialRules : null, refinement, amplificationGrowth, stackableEnchant)
            with { Profession = profession };
    }

    ImmutableArray<CombatEffectRow> ReadCollectBox(CharacterInvestmentSnapshot snapshot)
    {
        if (boxes is null) return [];
        var rows = ImmutableArray.CreateBuilder<CombatEffectRow>();
        byte index = snapshot.CollectBox.SelectedBox;
        if (index == 0) index = boxes.Entries[0].Index;
        var box = boxes.Get(index);
        if (box.ResolveExpiration(snapshot.CollectBox.Expiration(index)) <= snapshot.Equipment.ObservedAt)
            return [];
        foreach (var entry in snapshot.CollectBox.Items)
        {
            if (entry.Box != index) continue;
            if (!box.TrySlot(entry.ItemId, out var definition) || definition.PhysicalSlot != entry.PhysicalSlot)
                throw new InvalidDataException("战斗力收集箱格位与数据不符");
            rows.AddRange(metadata.ReadCombatCollectBox(definition.Metadata));
        }
        return rows.ToImmutable();
    }
}
