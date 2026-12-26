namespace MaterialStash;

/// <summary>What the Gear tab does with one piece of gear.</summary>
public enum GearAction { Keep, TurnIn, Retainer, Armoury, Desynth, Sell, Market }

/// <summary>What the rule needs to know about a piece. InGearset is null while the gearset list can't be read.</summary>
public readonly record struct GearFacts(byte Rarity, uint EquipSlotCategory, int Level, int ItemLevel, bool? InGearset, bool KeepOnMe, int Materia)
{
    public bool Relic => RelicRule.IsRelic(Rarity, EquipSlotCategory);
}

/// <summary>
/// What the Gear tab may touch. Asked when the list is made, and again for the exact slot right before each
/// step of a run. No game references here, so MaterialStash.Check can compile and test it on its own.
/// </summary>
public static class GearRule
{
    public const uint SoulCrystalSlot = 17;

    /// <summary>The item is gone afterwards.</summary>
    public static bool Destroys(GearAction a) => a is GearAction.Desynth or GearAction.Sell or GearAction.Market;

    /// <summary>Green and blue gear can be turned in at the Grand Company (Turn-In Manager's rule).</summary>
    public static bool CanTurnIn(byte rarity) => rarity is 2 or 3;

    /// <summary>Why this piece is left out altogether, or null if the Gear tab may list it. A limit of 0 is off.</summary>
    public static string? LeftOut(GearFacts f, int maxLevel, int maxItemLevel)
    {
        if (f.EquipSlotCategory == 0) return "not gear";
        if (f.EquipSlotCategory == SoulCrystalSlot) return "soul crystal";
        if (f.InGearset == null) return "gearsets not read yet";
        if (f.InGearset.Value) return "in a gearset";
        if (f.Level <= 1) return "level 1";
        if (f.KeepOnMe) return "on your keep-on-me list";
        if (maxLevel > 0 && f.Level > maxLevel) return $"above level {maxLevel}";
        if (maxItemLevel > 0 && f.ItemLevel > maxItemLevel) return $"above item level {maxItemLevel}";
        return null;
    }

    /// <summary>Why this may not be done to the piece right now, or null if it may.</summary>
    public static string? Blocked(GearAction action, GearFacts f, int maxLevel, int maxItemLevel)
    {
        if (LeftOut(f, maxLevel, maxItemLevel) is { } why) return why;
        if (!Destroys(action)) return null;
        if (f.Relic) return "relic: never sold or desynthesized";
        return f.Materia > 0 ? "still has materia in it" : null;
    }

    /// <summary>Materia comes out of everything that is moved, sold or desynthesized. Relics keep theirs.</summary>
    public static bool TakeMateriaOut(GearAction action, GearFacts f) =>
        f.Materia > 0 && !f.Relic && action is not (GearAction.Keep or GearAction.TurnIn);
}
