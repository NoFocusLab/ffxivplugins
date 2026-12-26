using System.Collections.Generic;

namespace MitPlanner;

/// <summary>
/// One DPS job's party mitigation for raid-wides, in press order (the first is pressed earliest).
/// Role actions: Feint (melee), Addle (casters); physical ranged: Troubadour / Tactician / Shield Samba.
/// Job extras that protect or heal the party (or the DPS itself) on a raid-wide: Mantra, Arcane Crest,
/// Dismantle, Magick Barrier, Radiant Aegis, Tempera Coat. IDs, levels, recasts checked against the game's
/// Action sheet for patch 7.55 (xivapi ffxiv-datamining, 2026-12-20). Base IDs, as for tanks.
/// Left out: channelled or movement-locked buttons (Improvisation), follow-ups (Tempera Grassa), personal
/// dodges (Third Eye, Shade Shift, Riddle of Earth, Manaward) and self-heals (Second Wind, Bloodbath).
/// </summary>
public sealed record DpsKit(string Job, uint[] Raidwide);

public static class DpsKits
{
    public const uint Feint = 7549, Addle = 7560;
    public const uint Troubadour = 7405, Tactician = 16889, ShieldSamba = 16012;
    public const uint Mantra = 65, ArcaneCrest = 24404, Dismantle = 2887, MagickBarrier = 25857, RadiantAegis = 25799, TemperaCoat = 34685;

    private static DpsKit Melee(string job, params uint[] extra) => new(job, Concat(Feint, extra));
    private static DpsKit Caster(string job, params uint[] extra) => new(job, Concat(Addle, extra));

    private static uint[] Concat(uint first, uint[] rest)
    {
        var a = new uint[rest.Length + 1];
        a[0] = first;
        rest.CopyTo(a, 1);
        return a;
    }

    // ClassJob row ids. Base classes share their job's kit (what they have at their level is filtered by the catalog).
    private static readonly Dictionary<uint, DpsKit> ByJob = new()
    {
        [2] = Melee("Monk", Mantra), [20] = Melee("Monk", Mantra),
        [4] = Melee("Dragoon"), [22] = Melee("Dragoon"),
        [29] = Melee("Ninja"), [30] = Melee("Ninja"),
        [34] = Melee("Samurai"),
        [39] = Melee("Reaper", ArcaneCrest),
        [41] = Melee("Viper"),
        [5] = new("Bard", new[] { Troubadour }), [23] = new("Bard", new[] { Troubadour }),
        [31] = new("Machinist", new[] { Tactician, Dismantle }),
        [38] = new("Dancer", new[] { ShieldSamba }),
        [7] = Caster("Black Mage"), [25] = Caster("Black Mage"),
        [26] = Caster("Summoner", RadiantAegis), [27] = Caster("Summoner", RadiantAegis),
        [35] = Caster("Red Mage", MagickBarrier),
        [42] = Caster("Pictomancer", TemperaCoat),
    };

    public static DpsKit? For(uint classJobId) => ByJob.GetValueOrDefault(classJobId);

    /// <summary>The DPS jobs (job ids, no base classes), for the offline checker.</summary>
    public static readonly uint[] Jobs = { 20, 22, 30, 34, 39, 41, 23, 31, 38, 25, 27, 35, 42 };

    /// <summary>Durations and values from the 7.55 tooltips and traits (Enhanced Feint/Addle at 98: 10 s -> 15 s).</summary>
    public static MitInfo? Info(uint actionId, int level) => actionId switch
    {
        Feint or Addle => new(level >= 98 ? 15 : 10, 0.07f),          // 10% one damage type, 5% the other
        Troubadour or Tactician or ShieldSamba => new(15, level >= 98 ? 0.15f : 0.10f),
        Dismantle => new(10, 0.10f),
        MagickBarrier => new(10, 0.07f),                              // 10% magic
        Mantra => new(15, 0.05f),                                     // +10% healing received. [Estimate] as mit
        ArcaneCrest => new(5, 0.05f, Lasting: false),                 // barrier 10% max HP, then a party regen when broken
        RadiantAegis => new(30, 0.10f, Lasting: false),               // barrier 20% max HP, on the Summoner
        TemperaCoat => new(10, 0.10f, Lasting: false),                // barrier 20% max HP, on the Pictomancer
        _ => null,
    };
}

/// <summary>
/// Trait changes the Action sheet doesn't show (7.55 Trait sheet, 2026-12-20): recast and charges at a level.
/// Used by the catalog in game and offline, so plans don't reserve a cooldown longer than it really is.
/// </summary>
public static class Traits
{
    public static float Recast(uint actionId, int level, float sheetRecast) => actionId switch
    {
        DpsKits.Troubadour or DpsKits.Tactician or DpsKits.ShieldSamba when level >= 88 => 90f, // Enhanced Troubadour/Tactician/Shield Samba
        _ => sheetRecast,
    };

    public static int Charges(uint actionId, int level, int sheetCharges) => actionId switch
    {
        DpsKits.RadiantAegis when level >= 88 => 2, // Enhanced Radiant Aegis
        25754 when level >= 82 => 2,                // Oblation (the sheet already says 2)
        7432 or 16556 when level >= 88 => 2,        // Enhanced Divine Benison, Enhanced Celestial Intersection
        3570 when level >= 98 => 2,                 // Enhanced Tetragrammaton
        3614 => level >= 98 ? 3 : level >= 78 ? 2 : 1, // Enhanced Essential Dignity (I, II)
        _ => sheetCharges,
    };
}
