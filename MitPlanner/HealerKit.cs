using System;
using System.Collections.Generic;
using System.Linq;

namespace MitPlanner;

/// <summary>What a healer tool is for: party mit/shield/regen before a hit, tank shield, party heal after a hit, tank heal after a buster.</summary>
public enum HealerUse { Party, Tank, PartyHeal, TankHeal }

/// <summary>One ability a healer plan can use. IDs are base IDs, upgrades resolve in game (Succor -> Concitation).</summary>
/// <param name="Names">What the log table calls it, upgrades included (healerpresses.json).</param>
/// <param name="Duration">Seconds it stays up; a lasting one also covers later hits until then.</param>
/// <param name="Lasting">False: a barrier, which only counts for the hit it was planned for.</param>
/// <param name="Gcd">Costs a GCD.</param>
/// <param name="Parent">Only usable after this one (Divine Caress after Temperance), within <paramref name="ParentSeconds"/>.</param>
/// <param name="Regen">Also worth pressing after the hit, when that's what top healers do with it.</param>
public sealed record HealerTool(uint Id, string[] Names, HealerUse Use, float Duration = 0, bool Lasting = true, bool Gcd = false,
    uint Parent = 0, float ParentSeconds = 0, bool Regen = false);

/// <summary>One healer job's tools for planned mechanics, best first within each use.</summary>
public sealed record HealerKit(string Job, string Abbr, HealerTool[] Tools)
{
    public IEnumerable<HealerTool> Of(HealerUse use, bool gcd) => Tools.Where(t => t.Use == use && t.Gcd == gcd);

    /// <summary>Off-GCD tank shields and mits, best first (also what an unplanned buster marker gets).</summary>
    public uint[] Buster { get; } = Tools.Where(t => t.Use == HealerUse.Tank && !t.Gcd).Select(t => t.Id).ToArray();

    public HealerTool? Named(string name) => Tools.FirstOrDefault(t => t.Names.Contains(name));
    public HealerTool? ById(uint id) => Tools.FirstOrDefault(t => t.Id == id);
}

/// <summary>A healing gauge that planned abilities spend.</summary>
/// <param name="Every">Seconds per stack, or for a full refill (<paramref name="RefillAll"/>).</param>
/// <param name="Start">Stacks at the pull.</param>
/// <param name="Reserve">Stacks a generated plan leaves for healing it didn't foresee.</param>
public sealed record HealerGauge(string Name, int Max, float Every, bool RefillAll, int Start, int Reserve);

public static class HealerKits
{
    private static HealerTool T(uint id, string names, HealerUse use, float duration = 0, bool lasting = true, bool gcd = false,
        uint parent = 0, float within = 0, bool regen = false) => new(id, names.Split('|'), use, duration, lasting, gcd, parent, within, regen);

    // IDs, recasts and costs from the game's Action sheet (xivapi ffxiv-datamining, checked 2026-12-26). The order follows
    // what top healers press on big hits (healerpresses.json) and is an [Estimate] where that table is thin.
    private static readonly HealerKit WhiteMage = new("White Mage", "WHM", new[]
    {
        T(16536, "Temperance", HealerUse.Party, 20),
        T(7433, "Plenary Indulgence", HealerUse.Party, 10),
        T(37011, "Divine Caress", HealerUse.Party, 10, lasting: false, parent: 16536, within: 28),
        T(25862, "Liturgy of the Bell", HealerUse.Party, 20),
        T(3569, "Asylum", HealerUse.Party, 24, regen: true),
        T(7432, "Divine Benison", HealerUse.Tank, 15, lasting: false),
        T(25861, "Aquaveil", HealerUse.Tank, 8),
        T(16534, "Afflatus Rapture", HealerUse.PartyHeal, gcd: true),
        T(133, "Medica II|Medica III", HealerUse.PartyHeal, gcd: true),
        T(3570, "Tetragrammaton", HealerUse.TankHeal),
    });

    private static readonly HealerKit Scholar = new("Scholar", "SCH", new[]
    {
        T(25868, "Expedient", HealerUse.Party, 20),
        T(188, "Sacred Soil", HealerUse.Party, 15),
        T(16546, "Consolation", HealerUse.Party, 30, lasting: false, parent: 16545, within: 20),
        T(16538, "Fey Illumination", HealerUse.Party, 20),
        T(16537, "Whispering Dawn", HealerUse.Party, 21, regen: true),
        T(186, "Succor|Concitation|Accession", HealerUse.Party, 30, lasting: false, gcd: true),
        T(25867, "Protraction", HealerUse.Tank, 10),
        T(7434, "Excogitation", HealerUse.Tank, 45, lasting: false),
        T(185, "Adloquium", HealerUse.Tank, 30, lasting: false, gcd: true),
        T(FeyBlessing, "Fey Blessing", HealerUse.PartyHeal),
        T(3583, "Indomitability", HealerUse.PartyHeal),
        T(189, "Lustrate", HealerUse.TankHeal),
    });

    private static readonly HealerKit Astrologian = new("Astrologian", "AST", new[]
    {
        T(3613, "Collective Unconscious", HealerUse.Party, 5),
        T(37031, "Sun Sign", HealerUse.Party, 15, parent: 16559, within: 28),
        T(Macrocosmos, "Macrocosmos", HealerUse.Party, 15, gcd: true),
        T(3601, "Aspected Helios|Helios Conjunction", HealerUse.Party, 15, gcd: true),
        T(25873, "Exaltation", HealerUse.Tank, 8),
        T(16556, "Celestial Intersection", HealerUse.Tank, 30, lasting: false),
        T(3595, "Aspected Benefic", HealerUse.Tank, 15, gcd: true),
        T(16553, "Celestial Opposition", HealerUse.PartyHeal),
        T(EarthlyStar, "Earthly Star|Stellar Detonation", HealerUse.PartyHeal),
        T(3614, "Essential Dignity", HealerUse.TankHeal),
    });

    private static readonly HealerKit Sage = new("Sage", "SGE", new[]
    {
        T(24298, "Kerachole", HealerUse.Party, 15),
        T(24310, "Holos", HealerUse.Party, 20),
        T(24311, "Panhaima", HealerUse.Party, 15),
        T(24288, "Physis|Physis II", HealerUse.Party, 15, regen: true),
        T(24292, "Eukrasian Prognosis|Eukrasian Prognosis II", HealerUse.Party, 30, lasting: false, gcd: true),
        T(24305, "Haima", HealerUse.Tank, 15),
        T(24303, "Taurochole", HealerUse.Tank, 15),
        T(24291, "Eukrasian Diagnosis", HealerUse.Tank, 30, lasting: false, gcd: true),
        T(24299, "Ixochole", HealerUse.PartyHeal),
        T(Pneuma, "Pneuma", HealerUse.PartyHeal, gcd: true),   // hits as hard as the damage spell it replaces
        T(24296, "Druochole", HealerUse.TankHeal),
    });

    // ClassJob row ids: CNJ 6 / WHM 24, (ACN 26 ->) SCH 28, AST 33, SGE 40.
    private static readonly Dictionary<uint, HealerKit> ByJob = new()
    {
        [6] = WhiteMage, [24] = WhiteMage,
        [28] = Scholar,
        [33] = Astrologian,
        [40] = Sage,
    };

    public static HealerKit? For(uint classJobId) => ByJob.GetValueOrDefault(classJobId);
    public static bool IsHealer(uint classJobId) => ByJob.ContainsKey(classJobId);

    /// <summary>The healer jobs (no base class), for the offline checker.</summary>
    public static readonly uint[] Jobs = { 24, 28, 33, 40 };

    /// <summary>Template shared with the generator: actual target condition, placement and AutoUse defaults.</summary>
    public static PlanEntry Template(CatalogEntry ability, TimelineEvent ev, float lead, bool tank, MechanicType type)
    {
        var entry = new PlanEntry { EventKey = ev.Key, ActionId = ability.ActionId, LeadSeconds = lead,
            Condition = tank && type.IsBuster() ? TargetCondition.IfTankTargeted : TargetCondition.Always, AutoUse = true };
        if (ability.IsGround) entry.Placement = EntryPlacement.ArenaCenter;
        else if (tank && ability.CanTargetAlly) entry.Placement = EntryPlacement.OnTank;
        return entry;
    }

    // ---- Gauges.
    // Aetherflow: 3 back at once, once a minute (pressed on cooldown [Assumption]). Lilies: none at the pull, and
    // they have no other use than healing, so nothing is kept back.
    private static readonly HealerGauge Aetherflow = new("Aetherflow", 3, 60, true, 3, 1);
    private static readonly HealerGauge Addersgall = new("Addersgall", 3, 20, false, 3, 1);
    private static readonly HealerGauge Lily = new("Lily", 3, 20, false, 0, 0);

    /// <summary>The gauge an action takes one stack from, or null.</summary>
    public static HealerGauge? Gauge(uint actionId) => actionId switch
    {
        188 or 189 or 3583 or 7434 => Aetherflow,          // Sacred Soil, Lustrate, Indomitability, Excogitation
        24296 or 24298 or 24299 or 24303 => Addersgall,    // Druochole, Kerachole, Ixochole, Taurochole
        16531 or 16534 => Lily,                            // Afflatus Solace, Afflatus Rapture
        _ => null,
    };

    // ---- Abilities that need another button first, or whose button turns into something else.
    public const uint Eukrasia = 24290;
    public const uint EarthlyStar = 7439;
    public const uint Macrocosmos = 25874;
    public const uint Pneuma = 24318;
    public const uint SummonSeraph = 16545;
    public const uint FeyBlessing = 16543;

    /// <summary>Seraph stands in for the faerie this long: no Fey Blessing meanwhile.</summary>
    public const float SeraphSeconds = 22;

    /// <summary>
    /// The button that casts it. Eukrasian spells aren't on a hotbar of their own: after Eukrasia,
    /// Diagnosis turns into Eukrasian Diagnosis and Prognosis into Eukrasian Prognosis (II).
    /// </summary>
    public static uint PressId(uint actionId) => actionId switch
    {
        24291 => 24284, // Eukrasian Diagnosis  <- Diagnosis
        24292 => 24286, // Eukrasian Prognosis  <- Prognosis
        37034 => 24286, // Eukrasian Prognosis II <- Prognosis
        _ => actionId,
    };

    /// <summary>A GCD that must go first (Eukrasia), or 0.</summary>
    public static uint Prereq(uint actionId) => PressId(actionId) != actionId ? Eukrasia : 0;

    /// <summary>
    /// A button that a used ability turns into, which does something else (Liturgy of the Bell's sets the bell off early,
    /// Macrocosmos' ends it). Not an upgrade: the ability's own cooldown is read from its own ID, and it isn't pressed.
    /// </summary>
    public static bool IsFollowUp(uint adjustedId) =>
        adjustedId is 37011 or 37031 or 28509 or 25875 or 16558; // Divine Caress, Sun Sign, Bell, Microcosmos, Horoscope

    /// <summary>Has a cooldown of its own and rolls the GCD too.</summary>
    public static bool AlsoRollsGcd(uint actionId) => actionId is Macrocosmos or Pneuma;

    /// <summary>
    /// Earthly Star: placed this long before it's detonated so it has matured into Giant
    /// Dominance (stronger heal). Pressing Earthly Star again detonates it.
    /// </summary>
    public static float MatureSeconds(uint actionId) => actionId == EarthlyStar ? 10f : 0f;

    /// <summary>
    /// Seconds before the hit to start pressing (negative: after it). The lead is when it should be done. On top: the cast,
    /// a GCD that goes first, and Earthly Star's maturing. A GCD before a hit also gets one GCD of room, since the GCD may
    /// still be rolling; one after a hit doesn't, or it would go out before the damage it's meant to heal.
    /// </summary>
    public static float PressBefore(uint actionId, float lead, float cast, float prereqRecast, bool costsGcd, float gcd) =>
        lead + cast + prereqRecast + MatureSeconds(actionId) + GcdRoom(lead, costsGcd, gcd);

    /// <summary>The part of <see cref="PressBefore"/> that only waits for a rolling GCD: a press isn't late until it has passed.</summary>
    public static float GcdRoom(float lead, bool costsGcd, float gcd) => costsGcd && lead >= 0 ? gcd : 0;

    /// <summary>GCD spells the catalog adds for healers (it normally lists cooldowns only).</summary>
    public static IEnumerable<uint> CatalogGcds(uint classJobId) =>
        For(classJobId) is { } k ? k.Tools.Where(t => t.Gcd).Select(t => t.Id) : Enumerable.Empty<uint>();
}
