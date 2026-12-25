namespace MaterialStash;

/// <summary>
/// What counts as a relic. Relics are never sold, discarded or desynthesized: every step that can do one of
/// those asks Items.IsRelic first (MaterialStash.Check fails the Build if one doesn't). No game references
/// here, so the check can compile this file on its own.
/// </summary>
public static class RelicRule
{
    /// <summary>The game's purple item rarity.</summary>
    public const byte Purple = 4;

    /// <summary>
    /// Relic weapons and tools (and relic armour): purple rarity on equipment. Every relic line (Zodiac,
    /// Anima, Eureka, Bozja, Manderville, Phantom, Skysteel/Splendorous/Cosmic tools) is purple.
    /// </summary>
    public static bool IsRelic(byte rarity, uint equipSlotCategory) => rarity == Purple && equipSlotCategory != 0;
}
