using System.Collections.Generic;

namespace MitPlanner;

/// <summary>
/// One tank job's mitigation toolkit, by slot. Action IDs are base IDs; upgrades
/// (Sentinel -> Guardian, Raw Intuition -> Bloodwhetting, ...) resolve in game automatically.
/// IDs, levels, recasts and charges checked against the game's Action sheet for patch 7.55
/// (xivapi ffxiv-datamining csv, 2026-12-20). The plan generator skips any ID the current job
/// doesn't have at the planned level and reports it.
/// Reviewed with the owner: Aurora is not a secondary; invulns are never auto-planned.
/// </summary>
public sealed record TankKit(
    string Job,
    uint Big,          // 30% (40% from 92), 120s: first choice on a buster when it's back in time
    uint Rampart,      // role 20%, 90s: when Big isn't available...
    uint Secondary,    // ...paired with this
    uint Short,        // stacked on every buster
    uint Sent,         // the Short-style mit cast on the other tank (OT Sent Mits)
    uint Invuln,       // never auto-planned
    uint PartyMit,     // raid-wide party mitigation (with Reprisal, on this tank's raid-wide turn)
    bool ShortUsesResource, // Sheltron/Intervention: Oath; TBN: MP
    uint[] Fillers);   // extra personal mits for a buster when neither Big nor Rampart is back (DRK: Dark Mind)

public static class TankKits
{
    public const uint RampartId = 7531;
    public const uint ReprisalId = 7535; // role action, every tank

    // ClassJob row ids: GLA 1 / PLD 19, MRD 3 / WAR 21, DRK 32, GNB 37.
    private static readonly TankKit Paladin = new("Paladin",
        Big: 17,          // Sentinel -> Guardian (92)
        Rampart: RampartId,
        Secondary: 22,    // Bulwark
        Short: 3542,      // Sheltron -> Holy Sheltron (82)
        Sent: 7382,       // Intervention
        Invuln: 30,       // Hallowed Ground
        PartyMit: 3540,   // Divine Veil
        ShortUsesResource: true,
        Fillers: System.Array.Empty<uint>());

    private static readonly TankKit Warrior = new("Warrior",
        Big: 44,          // Vengeance -> Damnation (92)
        Rampart: RampartId,
        Secondary: 40,    // Thrill of Battle
        Short: 3551,      // Raw Intuition -> Bloodwhetting (82)
        Sent: 16464,      // Nascent Flash (shares Bloodwhetting's recast)
        Invuln: 43,       // Holmgang
        PartyMit: 7388,   // Shake It Off
        ShortUsesResource: false,
        Fillers: System.Array.Empty<uint>());

    private static readonly TankKit DarkKnight = new("Dark Knight",
        Big: 3636,        // Shadow Wall -> Shadowed Vigil (92)
        Rampart: RampartId,
        Secondary: 25754, // Oblation (2 charges; physical and magic)
        Short: 7393,      // The Blackest Night
        Sent: 7393,       // The Blackest Night, cast on the MT
        Invuln: 3638,     // Living Dead
        PartyMit: 16471,  // Dark Missionary
        ShortUsesResource: true,
        Fillers: new uint[] { 3634 }); // Dark Mind: 10% physical / 20% magic, 60s

    private static readonly TankKit Gunbreaker = new("Gunbreaker",
        Big: 16148,       // Nebula -> Great Nebula (92)
        Rampart: RampartId,
        Secondary: 16140, // Camouflage
        Short: 16161,     // Heart of Stone -> Heart of Corundum (82)
        Sent: 16161,      // Heart of Corundum, cast on the MT
        Invuln: 16152,    // Superbolide
        PartyMit: 16160,  // Heart of Light
        ShortUsesResource: false,
        Fillers: System.Array.Empty<uint>());

    private static readonly Dictionary<uint, TankKit> ByJob = new()
    {
        [1] = Paladin, [19] = Paladin,
        [3] = Warrior, [21] = Warrior,
        [32] = DarkKnight,
        [37] = Gunbreaker,
    };

    public static TankKit? For(uint classJobId) => ByJob.GetValueOrDefault(classJobId);

    /// <summary>The four tank jobs (job ids), for the offline checker.</summary>
    public static readonly uint[] Jobs = { 19, 21, 32, 37 };
}

/// <summary>How long a tank mit lasts and how much it's worth, for coverage and look-ahead.</summary>
/// <param name="Reduction">Damage reduction as a fraction (0.2 = 20%). Shields and block/parry are
/// converted to an equivalent [Estimate] so they can be compared; only used to rank choices.</param>
/// <param name="Lasting">Still helps a second hit inside its duration (false for one-shot barriers).</param>
public sealed record MitInfo(float Duration, float Reduction, bool Lasting = true);

/// <summary>
/// Durations and values from the Action tooltips, patch 7.55 (xivapi ffxiv-datamining ActionTransient,
/// 2026-12-20), with the level-based upgrades the tooltips describe.
/// </summary>
public static class TankMits
{
    public const int TbnMp = 3000;
    public const int OathCost = 50;
    public static bool SpendsOath(uint actionId) => actionId is 3542 or 7382;
    public const uint ShakeItOff = 7388;

    /// <summary>
    /// Shake It Off takes Thrill of Battle, Vengeance / Damnation and Raw Intuition / Bloodwhetting off the
    /// Warrior who presses it (its tooltip, 7.55): pressed between one of those and the hit, that mit is gone.
    /// </summary>
    public static bool ShakenOff(uint actionId) => actionId is 40 or 44 or 3551;

    /// <summary>Actions on one shared recast count as one in the cooldown check: Nascent Flash and Raw Intuition / Bloodwhetting.</summary>
    public static uint RecastKey(uint actionId) => actionId == 16464 ? 3551 : actionId;

    public static MitInfo? For(uint actionId, int level) => actionId switch
    {
        // Big: 30% for 15s; 40% from level 92 (Guardian, Damnation, Shadowed Vigil, Great Nebula).
        17 or 44 or 3636 or 16148 => new(15, level >= 92 ? 0.40f : 0.30f),
        TankKits.RampartId => new(20, 0.20f),
        // Reprisal: enemies deal 10% less; 10s, 15s from level 98 (Enhanced Reprisal).
        TankKits.ReprisalId => new(level >= 98 ? 15 : 10, 0.10f),
        22 => new(10, 0.20f),            // Bulwark: 100% block. [Estimate] a block takes ~20% off
        40 => new(10, 0.10f),            // Thrill of Battle: +20% max HP. [Estimate] worth ~10% mit
        25754 => new(10, 0.10f),         // Oblation
        16140 => new(20, 0.15f),         // Camouflage: 10% + 50% parry. [Estimate] ~15% overall
        3634 => new(10, 0.15f),          // Dark Mind: 10% physical / 20% magic. [Estimate] ~15% on a buster of unknown type
        // Shorts (and the same buttons sent to the other tank).
        3542 => level >= 82 ? new(8, 0.15f) : new(level >= 74 ? 6 : 4, 0.15f), // Sheltron (4s, 6s from 74) / Holy Sheltron (+15% for its first 4s)
        3551 => level >= 82 ? new(8, 0.10f) : new(6, 0.10f),   // Raw Intuition / Bloodwhetting (+10% for its first 4s)
        16161 => level >= 82 ? new(8, 0.15f) : new(7, 0.15f),  // Heart of Stone / Corundum (+15% for its first 4s)
        7393 => new(7, 0.25f, Lasting: false),                 // The Blackest Night: barrier of 25% max HP
        7382 => new(level >= 82 ? 8 : 6, 0.10f),  // Intervention (+10% with Rampart/Guardian up on the PLD)
        16464 => new(level >= 82 ? 8 : 6, 0.10f), // Nascent Flash on the target: 10% (+10% for its first 4s from 82)
        // Party mits.
        3540 => new(30, 0.10f, Lasting: false),  // Divine Veil: barrier of 10% of the PLD's max HP
        7388 => new(30, 0.15f, Lasting: false),  // Shake It Off: barrier of 15% max HP (+2% per buff it removes)
        16471 or 16160 => new(15, 0.07f),        // Dark Missionary / Heart of Light: 5% physical, 10% magic
        _ => null,
    };
}
