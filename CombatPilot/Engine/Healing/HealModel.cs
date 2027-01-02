using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Text.Json;
using Shared;

namespace CombatPilot.Engine.Healing;

// Healing: a planner that says what it WOULD heal (shadow mode). Pure code, no game access, so the plugin
// (live party) and the simulator (replaying Combat Recorder logs) run the same decisions.
// Defaults started as RotationSolverReborn's (claude/combat-pilot-healing-design.md in the project), tuned
// against the owner's listen-mode dungeon runs with heal-replay (CombatPilot.Sim). HealLive.cs decides which slot a
// heal takes from damage; HealShadow.cs reads the game, logs and (Live) presses.

public enum HealRole { Tank, Healer, Dps }

public sealed class HealMember
{
    public string Key = "";          // "me", "p1".. (recorder) or the object id (live)
    public ulong ObjectId;
    public string Job = "";
    public HealRole Role;
    public bool IsMe;
    public double Hp, MaxHp, Shield;
    public bool Dead;
    /// <summary>Seconds since this member died (0 when alive or unknown).</summary>
    public double DeadFor;
    /// <summary>Has a debuff Esuna can remove, with enough time left to be worth it.</summary>
    public bool Cleansable;
    /// <summary>Distance from the healer (y).</summary>
    public double Distance;
    /// <summary>Position (ground-targeted heals go to the party's centre).</summary>
    public double X, Z;
    /// <summary>Statuses on this member: name -> seconds left (0 = permanent).</summary>
    public Dictionary<string, double> Statuses = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Regens and barriers already cast on this member, not showing yet (HealCredits).</summary>
    public HashSet<string> OnTheWay = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Health with shields, as a fraction of max (what RSR compares; capped at 1).</summary>
    public double Frac => MaxHp <= 0 ? 1 : Math.Min(1, (Hp + Shield) / MaxHp);
    public double HpFrac => MaxHp <= 0 ? 1 : Hp / MaxHp;
    public bool Has(string status) => Statuses.ContainsKey(status);
    public override string ToString() => $"{(IsMe ? "you" : Job)} {Frac * 100:0}%";
}

/// <summary>A hit the fight's timeline says is coming (Mit Planner), weighed by how hard it lands.</summary>
public sealed class IncomingHit
{
    /// <summary>Seconds until it lands.</summary>
    public double In;
    public bool Buster;
    /// <summary>Share of max HP it takes off (before mitigation unless <see cref="Taken"/>).</summary>
    public double Weight;
    /// <summary>Weight is what actually comes off HP (a replay's look-ahead), not the raw hit.</summary>
    public bool Taken;
    /// <summary>Raw timeline hit has a measured sample in its hit table (rather than a generic type/neighbor estimate).</summary>
    public bool WeightFromTable;
    /// <summary>Who it hits (member keys); empty: the whole party (a raid-wide) or the tanks (a buster).</summary>
    public List<string> Targets = new();
    public string Name = "";
    /// <summary>Legacy plan hint, never observed mitigation proof. Genuine V1 provenance may weakly reserve duplicate prevention only.</summary>
    public bool Planned;
    /// <summary>Only the genuine legacy wire plan-intent bit carries this provenance; V2 never fabricates intent.</summary>
    public bool LegacyPlanIntent;
    /// <summary>Versioned evidence: actor key -> observed mitigation status. Legacy flags alone are unknown.</summary>
    public Dictionary<string, string> ConfirmedEffects = new();
    public string EventKey = "";
    public string CastActor = "";
    public uint CastAction;
    public List<PendingMitigation> Pending = new();
    /// <summary>Seen on an enemy cast bar (Combat Pilot's HitWatch), weighed by how hard that action hit before.</summary>
    public bool FromCast;
    /// <summary>
    /// A heal for right after this hit is already called (<see cref="HealDecision.ForHit"/>; the caller keeps
    /// track): one answer per hit, then the reactive rules once its damage shows. Seen in replay without it:
    /// Temperance, Liturgy, Rapture and Asylum all queued for one raid-wide, since the party's HP before the hit
    /// can't show a heal that goes out after it.
    /// </summary>
    public bool Answered;
    /// <summary>When it lands, on the caller's clock (to know it again next tick); set by the caller.</summary>
    public double LandsAt;
    /// <summary>First time this cast is seen: its size isn't known yet (<see cref="HealState.Aimed"/> only).</summary>
    public bool Unseen;
    /// <summary>A mit or shield for it went out from here already; set by the caller.</summary>
    public bool Guarded;
    /// <summary>Share each member takes (Taken), when known per member (a raid-wide seen before); else Weight for all.</summary>
    public Dictionary<string, double>? Each;
}

/// <summary>IPC decoding is pure so the simulator verifies the exact live consumer. An unversioned flag
/// never supplies observed evidence, regardless of which MitPlanner version sent it.</summary>
public static class TimelineHitWire
{
    public static List<IncomingHit> Version3(string[] rows)
    {
        var list = new List<IncomingHit>();
        foreach (var row in rows)
        {
            var w = JsonSerializer.Deserialize<TimelineHitV3>(row) ?? throw new FormatException("Missing V3 hit");
            if (string.IsNullOrWhiteSpace(w.EventKey) || !double.IsFinite(w.In) || w.In < 0 || !double.IsFinite(w.Weight) || w.Weight <= 0 || w.Kind is not (1 or 2)) continue;
            var h = new IncomingHit { EventKey = w.EventKey, In = w.In, Buster = w.Kind == 1, Weight = w.Weight,
                WeightFromTable = w.Samples > 0 && double.IsFinite(w.Samples), CastActor = w.CastActor ?? "", CastAction = w.CastAction };
            h.ConfirmedEffects = (w.ConfirmedEffects ?? new()).Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value);
            h.Targets = (w.Targets ?? Array.Empty<string>()).Where(k => !string.IsNullOrWhiteSpace(k)).Distinct().ToList();
            h.Pending = (w.Pending ?? Array.Empty<PendingMitigation>()).Where(p => p != null && p.EventKey == h.EventKey && p.Eligible &&
                (h.Buster || !p.SingleTarget) && p.ActionId != 0 && PendingMitigation.Owns(p.Phase,p.DueIn,h.In,p.Room) &&
                p.Recipients != null && p.Recipients.Length > 0 && (!p.SingleTarget || p.Recipients.Length == 1)).ToList();
            list.Add(h);
        }
        return list;
    }

    public static bool ExactCast(IncomingHit timeline, IncomingHit cast) =>
        timeline.EventKey.Length > 0 && timeline.CastActor.Length > 0 && timeline.CastAction != 0 &&
        timeline.CastActor == cast.CastActor && timeline.CastAction == cast.CastAction &&
        timeline.Buster == cast.Buster && Math.Abs(timeline.In - cast.In) <= 1 &&
        (!cast.Buster || timeline.Targets.Count == 1 && cast.Targets.Count == 1 && timeline.Targets[0] == cast.Targets[0]);

    public static List<IncomingHit> Legacy(float[] rows)
    {
        var list = new List<IncomingHit>();
        for (var i = 0; i + 4 < rows.Length; i += 5)
            if (float.IsFinite(rows[i]) && rows[i] >= 0 && float.IsFinite(rows[i + 2]) && rows[i + 2] > 0 && rows[i + 1] is 1 or 2)
                list.Add(new IncomingHit { In = rows[i], Buster = rows[i + 1] == 1, Weight = rows[i + 2], WeightFromTable = float.IsFinite(rows[i + 3]) && rows[i + 3] > 0, Planned = rows[i + 4] > 0, LegacyPlanIntent = rows[i + 4] > 0 });
        return list;
    }

    public static List<IncomingHit> Versioned(string[] rows)
    {
        if (rows.Length % 5 != 0) throw new FormatException("Incomplete UpcomingHitsV2 data");
        var list = new List<IncomingHit>();
        for (var i = 0; i + 4 < rows.Length; i += 5)
        {
            if (!double.TryParse(rows[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var at) || !double.IsFinite(at) || at < 0 ||
                rows[i + 1] is not ("1" or "2") || !double.TryParse(rows[i + 2], NumberStyles.Float, CultureInfo.InvariantCulture, out var weight) ||
                !double.IsFinite(weight) || weight <= 0) continue;
            var hit = new IncomingHit { In = at, Buster = rows[i + 1] == "1", Weight = weight,
                WeightFromTable = double.TryParse(rows[i + 3], NumberStyles.Float, CultureInfo.InvariantCulture, out var samples) && double.IsFinite(samples) && samples > 0 };
            try
            {
                var effects = JsonSerializer.Deserialize<Dictionary<string, string>>(rows[i + 4]);
                if (effects != null) hit.ConfirmedEffects = effects.Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    .ToDictionary(kv => kv.Key, kv => kv.Value);
            }
            catch (JsonException) { } // damaged evidence cannot suppress otherwise valid hit timing
            if (hit.Buster && hit.ConfirmedEffects.Count == 1) hit.Targets.Add(hit.ConfirmedEffects.Keys.First());
            list.Add(hit);
        }
        return list;
    }
}

public sealed class HealState
{
    public List<HealMember> Members = new();
    public HealMember? Me => Members.FirstOrDefault(m => m.IsMe);
    public bool InCombat;
    /// <summary>In a duty (dungeon, trial, raid): between-pull upkeep only applies there.</summary>
    public bool InDuty;
    /// <summary>
    /// Seconds until the last enemy fighting dies: the longest time-to-kill among them (999: unknown, or one
    /// isn't losing HP). Was the shortest until 0.39: one trash mob about to die stopped every heal for the
    /// whole pack (the owner's Dec 23 WHM run: a melee left at 48-58% through the end of a pull).
    /// </summary>
    public double FightEndsIn = 999;
    public double Mp = 10000;
    /// <summary>Every enemy in combat is targeting a tank (aggro set). False when unknown (replays).</summary>
    public bool TankHoldsAggro;
    /// <summary>Can this action be used right now on this member (cooldown, gauge, level, range, line of sight)?</summary>
    public Func<string, HealMember?, bool> Ready = (_, _) => true;
    public Func<HealDecision,bool>? NativeViaUp;
    public Func<string, string?, bool, double> PreventionLead = (_, via, gcd) => gcd ? (via != null ? 1.65 : 0.65) : 0.65;
    /// <summary>
    /// <see cref="Ready"/> without the hold for Mit Planner's plan, when the plan holds something; null: nothing held.
    /// Only for <see cref="HealEntry.Saves"/> heals on someone about to die.
    /// </summary>
    public Func<string, HealMember?, bool>? ReadyUnheld;
    public bool Moving;
    /// <summary>A healing gauge's count now (Addersgall, Lily, Aetherflow); unknown: 99.</summary>
    public Func<string, double> Gauge = _ => 99;
    /// <summary>Scholar's faerie is healing someone now (Fey Union); null: unknown, then the status on the members decides.</summary>
    public bool? Linked;
    /// <summary>Seconds until this action's recast is back (0: ready); unknown: 999.</summary>
    public Func<string, double> ReadyIn = _ => 999;
    /// <summary>Your pet (Scholar's faerie) is out; null: unknown (then nothing is summoned).</summary>
    public bool? PetOut;
    /// <summary>HP an action's direct cure restores [Estimate]; 0: unknown (the fit rule is then off).</summary>
    public Func<string, double> HealHp = _ => 0;
    /// <summary>Hits coming on the fight's timeline (empty when no timeline runs).</summary>
    public List<IncomingHit> Incoming = new();
    /// <summary>Enemy casts at a tank worth a mit or shield (HitWatch.Aimed), first-time ones included.
    /// Also prevents premature co-healer HP credits when a targeted buster has no learned hit size.</summary>
    public List<IncomingHit> Aimed = new();
}

/// <summary>Global thresholds (fractions of max HP, shields counted). Defaults: RSR's, then tuned per job.</summary>
public sealed class HealRules
{
    public double SingleOgcd { get; set; } = 0.70;
    public double SingleGcd { get; set; } = 0.65;
    public double SingleOgcdHot { get; set; } = 0.65;
    public double SingleGcdHot { get; set; } = 0.55;
    public double AoeOgcd { get; set; } = 0.75;
    public double AoeGcd { get; set; } = 0.65;
    public double AoeHot { get; set; } = 0.55;
    /// <summary>AoE only if the party's HP spread (standard deviation) is under this, or 3+ need a heal.</summary>
    public double AoeSpread { get; set; } = 0.25;
    public double TankFirst { get; set; } = 0.45;
    public double HealerFirst { get; set; } = 0.40;
    public double SelfFirst { get; set; } = 0.40;
    /// <summary>No heals when every enemy dies within this many seconds (unless someone is in danger).</summary>
    public double StopWhenTtk { get; set; } = 8;
    /// <summary>"In danger": below this, the stop rules don't apply and a co-healer's cast isn't waited for.</summary>
    public double Emergency { get; set; } = 0.30;
    public double Range { get; set; } = 30;
    /// <summary>
    /// Fit rule for off-GCD single heals: also heal a member above the threshold once the HP they're missing
    /// is at least this share of the heal (1 = the whole heal lands; 0 = off). Seen in replay: the real
    /// healer's Lustrate and Druochole went out at 70-88% with 0-4% overheal, i.e. when the heal fit.
    /// </summary>
    public double Fit { get; set; }
    /// <summary>The fit rule stops above this (fraction, shields counted).</summary>
    public double FitCeiling { get; set; } = 0.9;
    /// <summary>Lucid Dreaming below this MP, in combat (RSR: 6000).</summary>
    public double LucidBelow { get; set; } = 6000;
    /// <summary>Raise a member this long after they died (RSR: 3 s), so a co-healer's raise can land first.</summary>
    public double RaiseDelay { get; set; } = 3;
    /// <summary>Look this far ahead for timeline hits (s): heals and barriers go out before the hit, not after.</summary>
    public double PreWindow { get; set; } = 6;
    /// <summary>
    /// A hit this close (s), or one that just landed with the HP not showing it yet, takes the next slot for
    /// the heal it calls for (on the numbers after the hit): heal before damage after a raid-wide or buster.
    /// About one GCD's worth of reaction: the damage packet comes ~1 s before the HP (the owner's Dec 23 WHM run).
    /// </summary>
    public double LandSoon { get; set; } = 1.5;
    /// <summary>A cast bar's hit further off than LandSoon: heals ahead of it only when it would leave someone under this.</summary>
    public double CastPreBelow { get; set; } = 0.5;
    /// <summary>Raw hit -> HP taken, by kind [Estimate]: medians of "Mit. x" in the FFLogs top-healer pull (AAC Heavyweight).</summary>
    public double RaidwideTaken { get; set; } = 0.65;
    public double BusterTaken { get; set; } = 0.40;
}

/// <summary>One heal in a job's priority list (job file "heals.entries", in order).</summary>
public sealed class HealEntry
{
    public string Action { get; set; } = "";
    /// <summary>single | aoe | tank (single, tank only) | buff (pressed before a GCD heal, see Before) | gauge (refill).</summary>
    public string Kind { get; set; } = "single";
    public bool Gcd { get; set; }
    /// <summary>Override of the global threshold for this heal.</summary>
    public double? Below { get; set; }
    /// <summary>Threshold when the target is a tank.</summary>
    public double? TankBelow { get; set; }
    /// <summary>AoE: party members within this of you count.</summary>
    public double Radius { get; set; } = 15;
    /// <summary>
    /// A single-target heal or barrier that keeps someone up right away: may be used even though Mit Planner's plan
    /// needs it, on a member in danger with no other off-GCD heal for them (the owner, Dec 24). Never a group tool.
    /// </summary>
    public bool Saves { get; set; }
    /// <summary>Pressed first (Sage: Eukrasia before Eukrasian Diagnosis/Prognosis).</summary>
    public string? Via { get; set; }
    /// <summary>Skip a target that already has one of these ("A|B").</summary>
    public string? SkipIfStatus { get; set; }
    /// <summary>Only when you have one of these ("A|B": Pepsis needs a Eukrasian barrier out; Divine Caress, Divine Grace).</summary>
    public string? NeedsStatus { get; set; }
    /// <summary>A cast that can't go while moving.</summary>
    public bool Cast { get; set; }
    /// <summary>...except while you have one of these, which make it instant ("Seraphism").</summary>
    public string? InstantWhile { get; set; }
    /// <summary>The healing gauge this spends one of (Addersgall, Lily, Aetherflow); the live game checks it
    /// itself, the replay keeps a count (kit "gauges").</summary>
    public string? Gauge { get; set; }
    /// <summary>kind "buff": pressed in a weave slot when the next GCD heal is one of these ("Pneuma|Eukrasian Prognosis").</summary>
    public string? Before { get; set; }
    /// <summary>kind "gauge": pressed when that gauge is at or under this (Rhizomata: Addersgall 1).</summary>
    public double GaugeBelow { get; set; }
    /// <summary>May go out ahead of a timeline hit (barriers and top-ups), not only after damage.</summary>
    public bool Pre { get; set; }
    /// <summary>Ahead of a hit: only for hits taking at least this share of max HP (big tools for big hits).</summary>
    public double PreMin { get; set; }
    /// <summary>Placed on the ground (Asylum, Sacred Soil, Liturgy of the Bell): at the party's centre.</summary>
    public bool Ground { get; set; }
    /// <summary>Needs the faerie out (Scholar's orders: Whispering Dawn, Fey Blessing).</summary>
    public bool NeedsPet { get; set; }
    /// <summary>The fit rule for this heal only (overrides the kit's Fit; Scholar's Lustrate, the owner Dec 20: "same rule" as Sage).</summary>
    public double? Fit { get; set; }
    /// <summary>Only ahead of a timeline hit (Macrocosmos), never as a reactive heal.</summary>
    public bool PreOnly { get; set; }
    /// <summary>Not while you have one of these ("Dissipation": Seraphism doesn't stack with it).</summary>
    public string? NotWhile { get; set; }
    /// <summary>
    /// The next use of this action throws the heal away (Astral Draw replaces unplayed cards). With that
    /// <see cref="LostWithin"/> s away, kind "aoe" goes out on a party that's only lightly hurt; "single" and "tank"
    /// go on whoever is hurt, else on the tank.
    /// </summary>
    public string? LostWith { get; set; }
    public double LostWithin { get; set; } = 5;
    public const double LostBelow = 0.95;
    /// <summary>kind "buff": goes on the lowest member of this role, not on whoever the GCD heal is for (Synastry: the
    /// tank, the owner Dec 24). Below is then that member's line.</summary>
    public string? On { get; set; }
    /// <summary>The target needs one of these ("Kardion" for Soteria); AoE: half the party it reaches (Pepsis: your barriers).</summary>
    public string? TargetHas { get; set; }
}

/// <summary>A healing resource the replay has to keep count of (the game does it live).</summary>
public sealed class HealGauge
{
    public string Name { get; set; } = "";
    public int Max { get; set; } = 3;
    /// <summary>One comes back every this many seconds.</summary>
    public double Every { get; set; } = 20;
    /// <summary>All come back at once every Every seconds (Scholar's Aetherflow), not one at a time.</summary>
    public bool RefillAll { get; set; }
    public int Start { get; set; } = 3;
}

/// <summary>Keep a status on a member of a role (Sage: Kardia on the tank).</summary>
public sealed class HealUpkeep
{
    public string Action { get; set; } = "";
    /// <summary>The status on the member ("Kardion").</summary>
    public string Status { get; set; } = "";
    public string Role { get; set; } = "Tank";
    public string? Via { get; set; }
    /// <summary>A GCD (goes in a GCD slot; Eukrasian Diagnosis) or an oGCD (a weave slot; Kardia).</summary>
    public bool Gcd { get; set; }
    /// <summary>Only out of combat in a duty (between pulls), not mid-fight.</summary>
    public bool BetweenPulls { get; set; }
    /// <summary>
    /// Only mid-pull once the tank holds every enemy (the owner: a HoT on the tank ticking while it gathers puts
    /// enmity on the healer; fine once they're running to the next pack with the mobs on them, never on
    /// the approach to the first one). Never out of combat.
    /// </summary>
    public bool WhenTankHolds { get; set; }
    /// <summary>Only when the member is under this (fraction, shields counted); 0 = always.</summary>
    public double Below { get; set; }
    /// <summary>Only one member can have it (Kardia/Kardion): on anyone of the role counts.</summary>
    public bool OnlyOne { get; set; }
    /// <summary>Re-apply when the status has less than this left (s).</summary>
    public double Refresh { get; set; } = 3;
}

/// <summary>
/// A heal switched on and off that drains a gauge while it runs (Scholar's Aetherpact: Fey Union, 300 potency and 10
/// gauge a tick). The owner, Dec 24: watch the gauge and treat it like White Mage's Regen, on the tank, so the Scholar
/// keeps doing damage. It's off the GCD: a weave slot to start, one to stop.
/// </summary>
public sealed class HealLink
{
    public string Action { get; set; } = "";
    /// <summary>Stops it ("Dissolve Union").</summary>
    public string End { get; set; } = "";
    /// <summary>On the member while it runs ("Fey Union").</summary>
    public string Status { get; set; } = "";
    public string Gauge { get; set; } = "";
    public string Role { get; set; } = "Tank";
    /// <summary>Starts under this (fraction, shields counted).</summary>
    public double Below { get; set; } = 0.9;
    /// <summary>Stops at this much HP (shields not counted): the rest of the gauge is for later.</summary>
    public double Until { get; set; } = 0.97;
    /// <summary>[Estimate] Starts with this much gauge or more: three ticks, worth the two weave slots.</summary>
    public double GaugeMin { get; set; } = 30;
}

/// <summary>
/// One mit or shield on a tank before a tank buster lands that Mit Planner's plan doesn't cover (the owner, Dec 24:
/// "if a tank is using mit for a tankbuster, we should be throwing a pre-shield or mitigation"). Off-GCD only.
/// </summary>
public sealed class HealGuard
{
    /// <summary>In order (Mit Planner's own order for busters); the first one ready goes out, one per hit.</summary>
    public List<string> Actions { get; set; } = new();
    /// <summary>On the tank already ("A|B"): covered, by you or the other healer.</summary>
    public string Covered { get; set; } = "";
    /// <summary>This long before the hit at most (s): the shortest of the tools lasts 8 s.</summary>
    public double Window { get; set; } = 5;
    /// <summary>Later than this (s) it wouldn't be up in time [Estimate].</summary>
    public double Latest { get; set; } = 0.5;

    /// <summary>The tank takes nothing (or can't die) while one of these is up.</summary>
    public const string Invulnerable = "Hallowed Ground|Holmgang|Living Dead|Walking Dead|Undead Rebirth|Superbolide";
    /// <summary>A tank's own personal mitigation: pressed during an enemy's cast at them, it says a buster is coming.</summary>
    public static readonly HashSet<string> TankMits = new(StringComparer.OrdinalIgnoreCase)
    {
        "Rampart", "Sentinel", "Guardian", "Bulwark", "Sheltron", "Holy Sheltron",
        "Vengeance", "Damnation", "Thrill of Battle", "Raw Intuition", "Bloodwhetting",
        "Shadow Wall", "Shadowed Vigil", "Dark Mind", "Oblation", "Blackest Night",
        "Nebula", "Great Nebula", "Camouflage", "Heart of Stone", "Heart of Corundum",
    };
}

/// <summary>
/// Party mitigation another cooldown hands out (Sun Sign, from Neutral Sect): 10% for 15 s, free, gone when its status
/// runs out. For the next raid-wide, else just before it's lost.
/// </summary>
public sealed class HealMit
{
    public string Action { get; set; } = "";
    public string NeedsStatus { get; set; } = "";
    /// <summary>Up to this long (s) before a raid-wide: it lasts 15 s.</summary>
    public double Window { get; set; } = 8;
    /// <summary>With less than this (s) left of the status it goes out anyway.</summary>
    public double LostWithin { get; set; } = 4;
}

/// <summary>Raising the dead (RSR's defaults: party only, after 3 s, Swiftcast first, else hard-cast standing still).</summary>
public sealed class HealRaise
{
    public string Action { get; set; } = "";
    public string Swiftcast { get; set; } = "Swiftcast";
    /// <summary>Statuses on a dead member that mean a raise is already on its way.</summary>
    public string Pending { get; set; } = "Raise|Resurrection|Revive";
    /// <summary>Makes the next spell free (White Mage's Thin Air), or null; its status has the same name.</summary>
    public string? Free { get; set; }
    public double Mp { get; set; } = 2400;
}

/// <summary>Keep the pet out (Scholar's faerie), unless one of your statuses sent it away on purpose.</summary>
public sealed class HealPet
{
    public string Action { get; set; } = "";
    /// <summary>Your statuses that mean the pet is away on purpose ("Dissipation|Seraphism").</summary>
    public string? AwayWhen { get; set; }
}

/// <summary>A damage-planner action held back for healing (Scholar's Energy Drain), unless its gauge would go to waste.</summary>
public sealed class HealKeep
{
    public string Action { get; set; } = "";
    public string? Gauge { get; set; }
    /// <summary>Free to use at this many of the gauge or more (full: the next one would be lost). 0: never.</summary>
    public double UnlessAt { get; set; }
    /// <summary>Free to use when this action is about to refill the gauge (Aetherflow).</summary>
    public string? UnlessRefill { get; set; }
}

public sealed class HealKitDef
{
    public List<HealEntry> Entries { get; set; } = new();
    public List<HealUpkeep> Upkeep { get; set; } = new();
    /// <summary>HoTs and shields that slide a member's threshold down (RSR: by time left, 15 s = full).</summary>
    public List<string> HotStatuses { get; set; } = new();
    public List<HealGauge> Gauges { get; set; } = new();
    public HealRaise? Raise { get; set; }
    public HealLink? Link { get; set; }
    public HealGuard? Guard { get; set; }
    public HealMit? Mit { get; set; }
    public HealPet? Pet { get; set; }
    /// <summary>Removes a debuff (Esuna), when no one is in danger.</summary>
    public string? Cleanse { get; set; }
    /// <summary>Live with others: what the damage planner may not spend, since healing needs it.</summary>
    public List<HealKeep> Keep { get; set; } = new();
    /// <summary>MP: Lucid Dreaming (or none).</summary>
    public string? Lucid { get; set; }
    /// <summary>Where the kit came from (notes only).</summary>
    public string? Source { get; set; }
    public HealRules Rules { get; set; } = new();
    /// <summary>How the thresholds were set (notes only).</summary>
    public string? RulesNote { get; set; }
}

public sealed record HealDecision(string Action, string? Via, HealMember? Target, string Reason, bool Gcd, bool Aoe)
{
    /// <summary>Ground-targeted heals: where (the party's centre).</summary>
    public (double X, double Z)? Where { get; init; }
    /// <summary>Hold the slot this long, then press: the hit it answers lands first (0: now).</summary>
    public double After { get; init; }
    /// <summary>Answers a hit landing now or within LandSoon, on the numbers after it.</summary>
    public bool AfterHit { get; init; }
    /// <summary>The hit it answers (AfterHit): the caller marks it Answered from then on.</summary>
    public IncomingHit? ForHit { get; init; }
    /// <summary>A mit or shield ahead of this hit (HealGuard): the caller marks it Guarded from then on.</summary>
    public IncomingHit? Guards { get; init; }
}

/// <summary>Your stats that size a heal, as they count now (synced).</summary>
public sealed record HealStats(double Mind, double Determination, double WeaponDamage);

/// <summary>A cooldown Mit Planner's plan has to press, and in how many seconds.</summary>
public sealed record PlannedUse(uint Id, double In);

public readonly record struct NativeHealRecast(double Recast, int Max, int Charges, bool Active, double Elapsed);

public static class HealPlanReservation
{
    public static double? HeldFor(string action, HealKitDef? kit, List<PlannedUse> plan, Func<string,uint?> idOf,
        Func<string,double> gauge, Func<uint,uint> adjusted, Func<uint,NativeHealRecast> native)
    {
        if (plan.Count == 0 || idOf(action) is not { } raw) return null;
        var id = adjusted(raw);
        var own = plan.Where(p => p.Id == raw || adjusted(p.Id) == id).Select(p => p.In).ToList();
        if (own.Count > 0)
        {
            var status = native(id);
            if (status.Recast > 3 &&
                CooldownReserve.Short(status.Max,status.Charges,status.Recast,status.Active ? status.Recast-status.Elapsed%status.Recast : status.Recast,false,own) is { } s) return s;
        }
        if (kit?.Entries.FirstOrDefault(e => e.Action == action)?.Gauge is not { } g || kit.Gauges.FirstOrDefault(x => x.Name == g) is not { } def) return null;
        var spenders = kit.Entries.Where(e => e.Gauge == g).Select(e => idOf(e.Action)).OfType<uint>().Select(adjusted).ToHashSet();
        var uses = plan.Where(p => spenders.Contains(adjusted(p.Id))).Select(p => p.In).ToList();
        return uses.Count == 0 ? null : CooldownReserve.Short(def.Max,(int)gauge(g),def.Every,def.Every,def.RefillAll,uses);
    }
    public static void Apply(HealState s, Func<string,double?> held)
    {
        var free=s.Ready;
        s.Ready=(name,who)=>free(name,who) && held(name)==null;
        s.ReadyUnheld=free;
    }
}



/// <summary>
/// Cooldowns belong to the mitigation plan first (the owner, Dec 24: "if Mit Planner needs a 2-minute cooldown in the
/// next 45 seconds, our auto heal shouldn't use it"). Not a fixed window: a heal is held when pressing it now means
/// it isn't back for a planned use, so a 30 s cooldown needed in 45 s stays free and a 3-minute one needed in 100 s
/// doesn't. One way out: a single-target heal for someone about to die (HealEntry.Saves). Group tools stay held.
/// </summary>
public static class CooldownReserve
{
    /// <summary>A planned use counts this much earlier (s), so the cooldown is back with room to press it.</summary>
    public const double Margin = 2;

    /// <summary>The refill is a press of its own (Aetherflow): it goes out about a GCD after it's ready.</summary>
    public const double RefillPress = 2.5;

    /// <summary>Spending one of this gauge now leaves a planned use without. <paramref name="refillIn"/>: its refill action's cooldown (null: it fills by itself).</summary>
    public static bool ShortGauge(HealGauge def, int have, double? refillIn, List<double> uses) =>
        uses.Count > 0 && Short(def.Max, have, def.Every, refillIn is { } r ? r + RefillPress : def.Every, def.RefillAll, uses) != null;

    /// <summary>
    /// The first planned use that would go without if one is spent now (seconds from now), or null. A use that
    /// comes up short either way isn't a reason to hold.
    /// </summary>
    /// <param name="nextIn">Seconds until the next charge comes back.</param>
    /// <param name="all">All charges come back at once (Aetherflow).</param>
    public static double? Short(int max, int charges, double recast, double nextIn, bool all, IEnumerable<double> uses)
    {
        if (charges < 1) return null;
        var list = uses.OrderBy(u => u).ToList();
        var kept = Served(charges, false);
        var spent = Served(charges - 1, true);
        for (var i = 0; i < list.Count; i++) if (kept[i] && !spent[i]) return list[i];
        return null;

        bool[] Served(int c, bool pressed)
        {
            var ok = new bool[list.Count];
            // At full charges nothing is coming back until one is spent.
            var next = c < max ? (pressed && charges == max ? recast : nextIn) : double.PositiveInfinity;
            for (var i = 0; i < list.Count; i++)
            {
                var t = Math.Max(0, list[i] - Margin);
                while (c < max && next <= t) { c = all ? max : c + 1; next = c < max ? next + recast : double.PositiveInfinity; }
                if (c < 1) continue;
                ok[i] = true;
                if (c == max) next = t + recast;
                c--;
            }
            return ok;
        }
    }
}

/// <summary>
/// "Can this heal go in its next slot?", from the game's own check. One rule for Combat Pilot's shadow log,
/// Cooldown Grid's Heal Board and the replay, so a fault in it shows offline too.
/// The game's check answers "no" for every GCD action while the GCD rolls. Asked that way (until 0.40), GCD heals
/// existed for the planner only in the moment between two GCDs: in the owner's Dec 23 White Mage run it matched 1
/// of 29 real GCD heals. The rolling GCD is when the next one is chosen, so it isn't "not ready".
/// </summary>
public static class HealReady
{
    /// <summary>An action's own recast (Pneuma's 120 s) may have this long left (s): it's up by the next slot.</summary>
    public const double Soon = 0.6;

    /// <param name="onGcd">The action rolls the GCD (cooldown group 58, its own or its additional one).</param>
    /// <param name="ownRecastLeft">Seconds left on a recast of its own besides the GCD (0: none).</param>
    /// <param name="status">The game's status code (0: fine), given whether to count a running recast. Never counts casting.</param>
    public static bool Check(bool onGcd, double ownRecastLeft, Func<bool, uint> status) =>
        onGcd ? ownRecastLeft <= Soon && status(false) == 0 : status(true) == 0;
}

public static class HealPlanner
{
    /// <summary>Hits smaller than this (share of max HP taken) don't move heals around (chip damage is the reactive rules' job).</summary>
    public const double HitMinWeight = 0.15;
    /// <summary>A hit that just landed counts as still coming for this long (s), until its HP drop shows.</summary>
    public const double LandedHold = 1.5;

    /// <summary>What to heal in this slot (gcd: a GCD slot is up; else a weave slot), or null.</summary>
    public static HealDecision? Decide(HealState s, HealKitDef kit, bool gcd)
    {
        var r = kit.Rules;
        var me = s.Me;
        var all = s.Members.Where(m => !m.Dead && m.MaxHp > 0 && m.Distance <= r.Range).ToList();
        if (me == null || all.Count == 0) return null;

        // The faerie out (between pulls too); not while Dissipation or Seraphism sent her away.
        if (kit.Pet is { } pet && gcd && s.PetOut == false && !me.Dead && !s.Moving &&
            (pet.AwayWhen == null || !HasAny(me, pet.AwayWhen)) && s.Ready(pet.Action, me))
            return new HealDecision(pet.Action, null, me, "pet: faerie not out", true, false);

        // The faerie's heal has filled them up: stop it, in or out of combat, so the gauge isn't spent on nothing.
        if (!gcd && kit.Link is { } on && LinkedTo(s, on) is { } full && full.HpFrac >= on.Until && s.Ready(on.End, me))
            return new HealDecision(on.End, null, me, $"{full.Job} at {full.HpFrac * 100:0}% HP: {on.Gauge} gauge kept ({s.Gauge(on.Gauge):0})", false, false);

        // Upkeep off the GCD or between pulls first (Kardia on the tank; Sage's tank shield between trash pulls).
        if (Upkeep(s, kit, all, me, gcd, u => !u.Gcd || !s.InCombat) is { } keep) return keep;
        // Between pulls: whoever died in the fight gets up (healers still raise, other jobs often can't).
        if (!s.InCombat) return s.InDuty ? Raise(s, kit, gcd) : null;

        var lowest = all.Min(m => m.Frac);
        var danger = lowest <= r.Emergency;

        // A raise, unless someone alive is in danger first (healing them comes before).
        if (!danger && Raise(s, kit, gcd) is { } raise) return raise;

        // A tank buster nothing covers yet: one mit or shield on the tank before it lands.
        if (!danger && Guard(s, kit, all, gcd) is { } cover) return cover;

        if (!gcd && !danger && kit.Mit is { } pm && me.Statuses.TryGetValue(pm.NeedsStatus, out var mitLeft) && s.Ready(pm.Action, me))
        {
            var raid = s.Incoming.Where(h => !h.Buster && h.In > 0.5 && h.In <= pm.Window && h.Weight >= HitMinWeight).OrderBy(h => h.In).FirstOrDefault();
            if(raid!=null&&!PendingWait(raid,all,r,true)) return new HealDecision(pm.Action,null,null,$"before {(raid.Name.Length>0?raid.Name:"a raid-wide")} in {raid.In:0.0}s",false,true);
            if(mitLeft>0&&mitLeft<pm.LostWithin) return new HealDecision(pm.Action,null,null,$"{pm.NeedsStatus} runs out in {mitLeft:0.0}s",false,true);
        }

        // Ahead of a timeline hit: barriers and top-ups for whoever it would leave low, weighed by its size.
        // Not while someone is in danger now: healing them comes first (seen in heal-check: a top-up on a tank
        // "for the next hit" while the whole party sat at 26%).
        if (!danger && Pre(s, kit, all, gcd) is { } pre) return pre;

        // Every enemy about to die: let the fight end instead of healing it (not with a hit still coming first).
        if (s.FightEndsIn < r.StopWhenTtk && !danger && !s.Incoming.Any(h => h.In < s.FightEndsIn && h.Weight >= HealPlanner.HitMinWeight))
            return Upkeep2(s, kit, me, gcd);
        if (gcd && !danger && kit.Cleanse is { } cleanse &&
            all.Where(m => m.Cleansable).OrderBy(m => m.Frac).FirstOrDefault(m => s.Ready(cleanse, m)) is { } ill)
            return new HealDecision(cleanse, null, ill, $"{ill}: a debuff that can be removed", true, false);
        // The faerie's heal on the tank, ahead of heals that cost Aetherflow. Like Regen, only once the tank holds aggro.
        if (!gcd && !danger && kit.Link is { } link && LinkStart(s, link, all) is { } start) return start;

        var d = Reactive(s, kit, all, gcd, null, false);
        // Someone about to die and nothing of ours for this weave but a buff or nothing: the plan's own single heal.
        if (danger && !gcd && (d == null || kit.Entries.Any(e => e.Kind == "buff" && e.Action == d.Action)) && Release(s, kit, all) is { } save) return save;
        // Regen on the tank takes a GCD, so it comes after everyone who needs that GCD more: in the owner's Dec 24 run it went on a
        // tank at 81% with the other healer at 2%. Nor does it spend the MP a raise will need.
        return d ?? Guard(s, kit, all, gcd) ?? (s.Mp >= UpkeepMp ? Upkeep(s, kit, all, me, gcd, u => u.Gcd) : null) ?? Upkeep2(s, kit, me, gcd);
    }

    /// <summary>Upkeep on the GCD in a fight stops under this much MP: a raise is 2400.</summary>
    public const double UpkeepMp = 3000;

    private static HealDecision? Upkeep(HealState s, HealKitDef kit, List<HealMember> all, HealMember me, bool gcd, Func<HealUpkeep, bool> which)
    {
        foreach (var u in kit.Upkeep.Where(which))
        {
            // Between trash pulls, so dungeons only: not while an 8-player group waits for its pull.
            if (u.BetweenPulls && (s.InCombat || !s.InDuty || s.Members.Count > 4)) continue;
            if (u.WhenTankHolds && (!s.InCombat || !s.TankHoldsAggro)) continue;
            if (!u.BetweenPulls && !s.InCombat && !s.InDuty) continue;
            if (u.Gcd != gcd) continue;
            // One at a time (Kardia): already on someone of that role is done. Seen in replay of an 8-man
            // fight: Kardia flipped between the two tanks every 5 s, each time to the nearer one.
            if (u.OnlyOne && all.Any(m => RoleIs(m, u.Role) && (m.Has(u.Status) || m.OnTheWay.Contains(u.Status)))) continue;
            var who = all.Where(m => RoleIs(m, u.Role)).OrderBy(m => m.Distance).FirstOrDefault();
            if (who == null || who.OnTheWay.Contains(u.Status)) continue;
            if (who.Statuses.TryGetValue(u.Status, out var left) && (left <= 0 || left > u.Refresh)) continue;
            if (u.Below > 0 && who.Frac >= u.Below) continue;
            if (!s.Ready(u.Action, who) || (u.Via != null && !s.Ready(u.Via, me))) continue;
            return new HealDecision(u.Action, u.Via, who, $"upkeep: {u.Status} on {who.Job}", gcd, false);
        }
        return null;
    }

    /// <summary>
    /// The tank buster coming that nothing covers: an enemy cast at a tank (HitWatch.Aimed), or one on the timeline that
    /// your plan has nothing for. One off-GCD tool, before it lands. Cooldowns the plan needs are out already (Ready).
    /// </summary>
    private static HealDecision? Guard(HealState s, HealKitDef kit, List<HealMember> all, bool gcd)
    {
        if (gcd || kit.Guard is not { } g) return null;
        var tanks = all.Where(m => m.Role == HealRole.Tank).ToList();
        foreach (var hit in s.Aimed.Concat(s.Incoming.Where(h => h.Buster && !h.FromCast)).OrderBy(h => h.In))
        {
            if (hit.Guarded || hit.In < g.Latest || hit.In > g.Window || s.FightEndsIn <= hit.In) continue;
            if (!hit.Unseen && (hit.Taken ? hit.Weight : hit.Weight * kit.Rules.BusterTaken) < HitMinWeight) continue;
            // The timeline's coverage flag is advisory. Only observed protection on the actual tank counts.
            // The timeline doesn't say which tank: with two, the cast bar has to.
            var who = hit.Targets.Count > 0 ? tanks.FirstOrDefault(m => hit.Targets.Contains(m.Key)) : tanks.Count == 1 ? tanks[0] : null;
            if (who == null || HasThrough(who, HealGuard.Invulnerable, hit.In)) continue;
            // Evidence must be on this tank, survive until the actual hit, and leave a conservative HP reserve.
            // A cast bar can supply the real recipient when the upcoming timeline gives matching evidence.
            var matched = s.Incoming.FirstOrDefault(h => h.Buster && Math.Abs(h.In - hit.In) <= 1.0 && ConfirmedOn(h, who, hit.In));
            var confirmed = ConfirmedOn(hit, who, hit.In) || matched != null || HasThrough(who, g.Covered, hit.In);
            var estimate = hit.Unseen && matched != null ? matched : hit;
            if (confirmed && SafeAfter(who, estimate, kit.Rules)) continue;
            if (HasThrough(who,g.Covered,hit.In) && !KnownWeight(estimate) && who.HpFrac>kit.Rules.Emergency) continue;
            if (OwnerForBuster(s,hit,who.Key) is { } owner && PendingWait(owner,new[]{who},kit.Rules,false)) continue;
            // Low projected HP: a different mitigation may still help, but do not overwrite the same lasting effect.
            if (g.Actions.FirstOrDefault(a => s.Ready(a, who) && !HasThrough(who, kit.Entries.FirstOrDefault(e => e.Action == a)?.SkipIfStatus ?? a, hit.In)) is not { } tool) continue;
            // The selected fallback remains available if no exact scheduled owner covers this impact.
            var size = hit.Unseen ? "not seen before" : $"{hit.Weight * 100:0}% of max HP{(hit.Taken ? "" : " raw")}";
            return new HealDecision(tool, null, who, $"{who}, before {(hit.Name.Length > 0 ? hit.Name : "a tank buster")} in {hit.In:0.0}s ({size})", false, false) { Guards = hit };
        }
        return null;
    }

    private static bool ConfirmedOn(IncomingHit h, HealMember m, double through) =>
        h.ConfirmedEffects.TryGetValue(m.Key, out var status) && m.Statuses.TryGetValue(status, out var left) && left > Math.Max(through, h.In);

    // [Conservative estimate] Only suppress extra prevention when expected HP is still at least 10 points
    // above the emergency line. No assumptions about mitigation percentages; use the existing taken estimate.
    private static double PreventionSafe(HealRules r) => Math.Min(1, Math.Max(0.40, r.Emergency + 0.10));
    // Prefer exact native actor/action/recipient evidence. A single close same-tank timeline
    // event can own a differently tagged/missing-ID cast; ambiguous neighboring hits may not.
    // The one resolver for the merge of cast bars (HitWatch.Merge), Guard and Pre.
    public static IncomingHit? OwnerForBuster(HealState s,IncomingHit hit,string who)
    {
        if(!hit.FromCast)return hit;
        var candidates=s.Incoming.Where(h=>!h.FromCast&&h.Buster&&h.In>0&&Math.Abs(h.In-hit.In)<2&&
            (h.Targets.Count==0||h.Targets.Contains(who))).ToList();
        var exact=candidates.Where(h=>TimelineHitWire.ExactCast(h,hit)).ToList();
        if(exact.Count==1)return exact[0];
        if(exact.Count>1||candidates.Count!=1)return null;
        var c=candidates[0];
        if(c.LegacyPlanIntent)return c; // V1 has no recipient or signed-deadline data
        if(!SharedOn(c,who)&&(c.Targets.Count!=1||c.Targets[0]!=who))return null;
        if(c.CastActor.Length>0&&(c.CastActor!=hit.CastActor||c.CastAction!=hit.CastAction))return null;
        return c;
    }

    /// <summary>A shared buster names no single tank; its plan entry lists the tanks it covers.</summary>
    private static bool SharedOn(IncomingHit h,string who)=>h.Pending.Any(p=>!p.SingleTarget&&p.Recipients.Contains(who));

    private static bool HasOwnedBuster(HealState s,HealMember who,HealRules r,double window)
    {
        if(who.HpFrac<=r.Emergency)return false;
        var aimed=s.Aimed.Where(h=>h.In>0&&h.In<=window&&h.Targets.Contains(who.Key)).ToList();
        if(aimed.Count>0)return aimed.Any(h=>OwnerForBuster(s,h,who.Key) is { } owner&&PendingWait(owner,new[]{who},r,false));
        return s.Incoming.Any(h=>!h.FromCast&&h.Buster&&h.In>0&&h.In<=window&&
            (h.Targets.Count==1&&h.Targets[0]==who.Key||SharedOn(h,who.Key)||h.LegacyPlanIntent&&s.Members.Count(m=>!m.Dead&&m.Role==HealRole.Tank)==1)&&
            PendingWait(h,new[]{who},r,false));
    }

    private static bool PendingWait(IncomingHit h,IReadOnlyCollection<HealMember> recipients,HealRules r,bool group)
    {
        if(h.In<=0||recipients.Count==0||recipients.Any(m=>m.HpFrac<=r.Emergency))return false;
        if(h.LegacyPlanIntent)return true; // baseline anti-duplicate only; V1 can't promise exact timing
        if(string.IsNullOrEmpty(h.EventKey))return false;
        var required=group&&recipients.Count>=4?recipients.Count-1:recipients.Count;
        return h.Pending.Any(p=>p.Eligible&&p.EventKey==h.EventKey&&(h.Buster||!p.SingleTarget)&&p.Recipients!=null&&
            PendingMitigation.Owns(p.Phase,p.DueIn,h.In,p.Room)&&recipients.Count(m=>p.Recipients.Contains(m.Key))>=required);
    }
    private static bool KnownWeight(IncomingHit h) => !h.Unseen && h.Weight > 0 && (h.Taken || h.WeightFromTable);
    private static double TakenFor(HealMember m, IncomingHit h, HealRules r) => h.Each != null && h.Each.TryGetValue(m.Key, out var mine) ? mine :
        h.Taken ? h.Weight : h.Weight * (h.Buster ? r.BusterTaken : r.RaidwideTaken);
    private static bool SafeAfter(HealMember m, IncomingHit h, HealRules r) => KnownWeight(h) && m.Frac - TakenFor(m, h, r) >= PreventionSafe(r);

    private static HealMember? LinkedTo(HealState s, HealLink l) =>
        s.Linked == false ? null : s.Members.FirstOrDefault(m => !m.Dead && m.Has(l.Status));

    private static HealDecision? LinkStart(HealState s, HealLink l, List<HealMember> all)
    {
        if (s.PetOut == false || !s.TankHoldsAggro || s.Linked == true || (s.Linked == null && LinkedTo(s, l) != null)) return null;
        var gauge = s.Gauge(l.Gauge);
        if (gauge < l.GaugeMin) return null;
        var who = all.Where(m => RoleIs(m, l.Role) && m.Frac < l.Below && m.HpFrac < l.Until).OrderBy(m => m.Frac).FirstOrDefault();
        return who != null && s.Ready(l.Action, who)
            ? new HealDecision(l.Action, null, who, $"{who} (under {l.Below * 100:0}%), {l.Gauge} gauge {gauge:0}", false, false) : null;
    }

    /// <summary>
    /// A heal Mit Planner's plan is holding, for a member under the danger line when no other off-GCD heal can go: a
    /// death costs more than a missed mitigation. Single-target heals only (Saves), on the kit's own rules.
    /// </summary>
    private static HealDecision? Release(HealState s, HealKitDef kit, List<HealMember> all)
    {
        if (s.ReadyUnheld is not { } unheld) return null;
        var dying = all.Where(m => m.Frac <= kit.Rules.Emergency).ToList();
        var saves = new HealKitDef { Entries = kit.Entries.Where(e => e.Saves && e.Kind is ("single" or "tank")).ToList(), HotStatuses = kit.HotStatuses, Rules = kit.Rules };
        if (dying.Count == 0 || saves.Entries.Count == 0) return null;
        var rule = s.Ready;
        s.Ready = unheld;
        // Reactive reads who's hurt from the list it's given, and yourself (for statuses) from the state.
        var d = Reactive(s, saves, dying, false, null, false);
        s.Ready = rule;
        return d == null ? null : d with { Reason = d.Reason + "; Mit Planner's plan needs it later, but nothing else off the GCD can save them" };
    }

    /// <summary>MP and gauge upkeep in a weave slot (Lucid Dreaming under 6000 MP, Rhizomata at 1 Addersgall).</summary>
    private static HealDecision? Upkeep2(HealState s, HealKitDef kit, HealMember me, bool gcd)
    {
        if (gcd) return null;
        foreach (var e in kit.Entries.Where(e => e.Kind == "gauge" && e.Gauge != null))
            if (s.Gauge(e.Gauge!) <= e.GaugeBelow && s.Ready(e.Action, me))
                return new HealDecision(e.Action, null, me, $"{e.Gauge} at {s.Gauge(e.Gauge!):0}", false, false);
        if (kit.Lucid != null && s.Mp < kit.Rules.LucidBelow && s.Ready(kit.Lucid, me))
            return new HealDecision(kit.Lucid, null, me, $"MP {s.Mp:0} (under {kit.Rules.LucidBelow:0})", false, false);
        return null;
    }

    /// <summary>
    /// The reactive heals (the kit's priority list). <paramref name="projected"/>: members' fractions after a
    /// coming hit (the Pre layer); then only entries marked Pre count, and the reason names the hit.
    /// </summary>
    /// <paramref name="landing"/>: the hit lands within <see cref="HealRules.LandSoon"/> (or just did): every
    /// entry counts on the numbers after it, as if it had landed (the heal goes out right after the hit).
    private static HealDecision? Reactive(HealState s, HealKitDef kit, List<HealMember> all, bool gcd, (IncomingHit Hit, Dictionary<string, double> Frac)? projected, bool landing)
    {
        var r = kit.Rules;
        var me = s.Me!;
        double F(HealMember m) => projected is { } p && p.Frac.TryGetValue(m.Key, out var f) ? f : m.Frac;
        string HitName(IncomingHit h) => h.Name.Length > 0 ? h.Name : h.Buster ? "a tank buster" : "a raid-wide";
        var why = projected is not { } pj ? ""
            : landing ? (pj.Hit.In > 0 ? $" right after {HitName(pj.Hit)} lands in {pj.Hit.In:0.0}s" : $" as {HitName(pj.Hit)} lands") + $" ({pj.Hit.Weight * 100:0}% of max HP{(pj.Hit.Taken ? "" : " raw")})"
            : $" before {HitName(pj.Hit)} in {pj.Hit.In:0.0}s ({pj.Hit.Weight * 100:0}% of max HP{(pj.Hit.Taken ? "" : " raw")})";
        var after = landing && projected is { } pa ? Math.Max(0, pa.Hit.In) : 0;
        var target = PickTarget(all, r, F);
        // A cast bar that is the plan's own buster under another ID or timing: the plan's entry answers it.
        var planned = projected?.Hit;
        if (planned is { Buster: true, FromCast: true, Targets.Count: 1 }) planned = OwnerForBuster(s, planned, planned.Targets[0]) ?? planned;
        foreach (var e in kit.Entries.Where(e => e.Gcd == gcd && e.Kind is "single" or "aoe" or "tank" or "buff"))
        {
            if (projected is { } pp && !landing && (!e.Pre || pp.Hit.Weight < e.PreMin)) continue;
            // Cross-tool coverage suppresses only additional preventative effects, and only when each
            // affected recipient still has its verified status and is projected safely above emergency.
            // Plain top-ups and all post-hit/reactive heals keep their existing decisions.
            if (projected is { } proof && !landing && KnownWeight(proof.Hit) && (e.SkipIfStatus != null || e.PreOnly) &&
                proof.Frac.Count > 0 && all.Where(m => proof.Frac.ContainsKey(m.Key)).All(m =>
                    ConfirmedOn(proof.Hit, m, proof.Hit.In) && proof.Frac[m.Key] >= PreventionSafe(r) &&
                    m.Frac >= Threshold(m, null, gcd, kit))) continue;
            // Planned mitigation owns projected duplicate prevention, not ordinary restoration of current HP.
            if(projected is { } pending && !landing && (e.SkipIfStatus!=null||e.Kind=="aoe"||e.PreOnly))
            {
                var affected=e.Kind=="aoe"?all.Where(m=>pending.Frac.ContainsKey(m.Key)&&(m.IsMe||m.Distance<=e.Radius)).ToList(): // out of this tool's reach: no reason to cast it
                    target!=null&&pending.Frac.ContainsKey(target.Key)?new List<HealMember>{target}:new List<HealMember>();
                if(PendingWait(planned!,affected,r,e.Kind=="aoe"))continue;
            }
            if ((projected == null || landing) && e.PreOnly) continue;
            if (e.Cast && s.Moving && !(e.InstantWhile != null && HasAny(me, e.InstantWhile))) continue;
            if (e.NeedsPet && s.PetOut == false) continue;
            if (e.NeedsStatus != null && !HasAny(me, e.NeedsStatus)) continue;
            if (e.NotWhile != null && HasAny(me, e.NotWhile)) continue;
            if (e.Kind == "buff")
            {
                // A buff (Zoe, Krasis, Philosophia, Plenary Indulgence) only right before the GCD heal it boosts.
                if (gcd || e.Before == null || (projected != null && !landing)) continue;
                if (me.Has(e.Action)) continue; // still up (Emergency Tactics is back every second under Seraphism)
                var next = Reactive(s, kit, all, true, landing ? projected : null, landing);
                if (next == null || !e.Before.Split('|').Contains(next.Action)) continue;
                if (e.On != null)
                {
                    var bond = all.Where(m => !m.IsMe && RoleIs(m, e.On)).OrderBy(F).FirstOrDefault();
                    if (bond == null || (e.Below is { } ob && F(bond) >= ob) || !s.Ready(e.Action, bond)) continue;
                    return new HealDecision(e.Action, null, bond, $"{bond}, before {next.Action}: {next.Reason}", false, false) { After = next.After, AfterHit = next.AfterHit, ForHit = next.ForHit };
                }
                if (e.Below is { } bb && (next.Target != null ? F(next.Target) : all.Min(F)) >= bb) continue;
                if (!s.Ready(e.Action, next.Target ?? me)) continue;
                return new HealDecision(e.Action, null, next.Target, $"before {next.Action}: {next.Reason}", false, next.Aoe) { After = next.After, AfterHit = next.AfterHit, ForHit = next.ForHit };
            }
            if (e.Kind == "aoe")
            {
                var near = all.Where(m => m.IsMe || m.Distance <= e.Radius).ToList();
                if (near.Count < Math.Min(3, all.Count)) continue;
                // A light party: the 4 lowest stand for it in a full party (RSR).
                var pool = near.Count > 4 ? near.OrderBy(F).Take(4).ToList() : near;
                var avg = pool.Average(F);
                var sd = Math.Sqrt(pool.Average(m => (F(m) - avg) * (F(m) - avg)));
                var thr = e.Below ?? (gcd ? r.AoeGcd : r.AoeOgcd);
                // Lost at the next draw anyway: any use beats none.
                var lost = projected == null && e.LostWith != null && avg < HealEntry.LostBelow && s.ReadyIn(e.LostWith) <= e.LostWithin;
                if (lost) thr = HealEntry.LostBelow;
                else if (pool.Count(m => HasHot(m, kit)) * 2 >= pool.Count) thr = Math.Min(thr, r.AoeHot);
                var needing = near.Count(m => F(m) < Threshold(m, null, gcd, kit));
                // RSR: AoE when the party is evenly hurt, or when 3+ need a heal. A heal with its own line
                // (Holos 50%) keeps it: seen in replay, Holos at 55% average because 3 were low.
                if (e.Below != null ? avg >= thr : !(avg < thr && sd < r.AoeSpread) && needing < 3) continue;
                // A group tool is for a group: at least half of them (2 of 4) under its line, not one person near death
                // dragging the average down (one at 5% and three at 75% average 57%, under Liturgy's 60%).
                if (pool.Count(m => F(m) < thr) * 2 < pool.Count) continue;
                if (e.SkipIfStatus != null && pool.Count(m => HasOrGets(m, e.SkipIfStatus, projected is { } p && !landing ? p.Hit.In : 0)) * 2 >= pool.Count) continue;
                if (e.TargetHas != null && pool.Count(m => HasAny(m, e.TargetHas)) * 2 < pool.Count) continue;
                // Ahead of a hit, a plain AoE heal only tops up what's missing; a barrier or HoT can go on a full party.
                // (nor does Macrocosmos need anyone hurt: it heals back part of what the hit takes).
                if (projected != null && !landing && e.SkipIfStatus == null && !e.PreOnly)
                {
                    var hp = s.HealHp(e.Action);
                    var missing = pool.Average(m => m.MaxHp - m.Hp);
                    if (hp > 0 ? missing < 0.5 * hp : pool.Average(m => m.HpFrac) > 0.9) continue;
                }
                if (!s.Ready(e.Action, me) || (e.Via != null && !s.Ready(e.Via, me))) continue;
                var where = e.Ground ? ((double, double)?)(pool.Average(m => m.X), pool.Average(m => m.Z)) : null;
                return new HealDecision(e.Action, e.Via, null,
                    $"party {avg * 100:0}% avg (line {thr * 100:0}%), spread {sd * 100:0}%, {needing} under their single-heal line{why}", gcd, true) { Where = where, After = after, AfterHit = landing, ForHit = landing ? projected?.Hit : null };
            }
            // A card the next draw replaces: any use beats none. On whoever is hurt, else the tank.
            if (projected == null && e.LostWith != null && s.ReadyIn(e.LostWith) <= e.LostWithin)
            {
                var on = all.OrderBy(m => m.Frac < r.SingleOgcd ? 0 : m.Role == HealRole.Tank ? 1 : 2).ThenBy(F).First();
                if (s.Ready(e.Action, on)) return new HealDecision(e.Action, null, on, $"{on}: the next {e.LostWith} replaces it in {s.ReadyIn(e.LostWith):0}s", gcd, false);
            }
            if (target == null) continue;
            if(e.Kind=="tank"&&target.Role!=HealRole.Tank)continue;
            // A separate direct HP restore is still allowed; do not spend an extra pure guard tool
            // on the same scheduled buster merely because HP is below its ordinary reactive line.
            if(projected==null&&target.Role==HealRole.Tank&&kit.Guard is { } guard&&guard.Actions.Contains(e.Action)&&
                s.HealHp(e.Action)<=0&&HasOwnedBuster(s,target,kit.Rules,guard.Window))continue;
            var t=Threshold(target,e,gcd,kit);
            var f = F(target);
            var fits = false;
            if (f >= t)
            {
                // The fit rule (off-GCD single heals, not ahead of a hit): the HP missing takes the whole heal.
                var fit = e.Fit ?? r.Fit;
                if (gcd || (projected != null && !landing) || fit <= 0 || f >= r.FitCeiling) continue;
                var hp = s.HealHp(e.Action);
                var gone = landing ? (1 - f) * target.MaxHp : target.MaxHp - target.Hp - target.Shield;
                if (hp <= 0 || gone < fit * hp) continue;
                fits = true;
            }
            if (e.SkipIfStatus != null && HasOrGets(target, e.SkipIfStatus, projected is { } pre && !landing ? pre.Hit.In : 0)) continue;
            if (e.TargetHas != null && !HasAny(target, e.TargetHas)) continue;
            // Ahead of a hit, a plain heal only tops up what's already missing (HP can't go over max); a
            // lasting effect (a barrier or HoT: the entries with SkipIfStatus) can go on a full-HP member.
            if (projected != null && !landing && e.SkipIfStatus == null)
            {
                var hp = s.HealHp(e.Action);
                var missing = target.MaxHp - target.Hp;
                if (hp > 0 ? missing < 0.5 * hp : target.HpFrac > 0.9) continue;
            }
            if (!s.Ready(e.Action, target) || (e.Via != null && !s.Ready(e.Via, me))) continue;
            return new HealDecision(e.Action, e.Via, target, fits ? $"{target}: the heal fits what they're missing{why}"
                : projected != null ? $"{target}, {f * 100:0}% after the hit (under {t * 100:0}%){why}" : $"{target} (under {t * 100:0}%)", gcd, false) { After = after, AfterHit = landing, ForHit = landing ? projected?.Hit : null };
        }
        return null;
    }

    /// <summary>
    /// Ahead of a hit on the timeline or a cast bar (inside PreWindow): what each member would be left with
    /// (fraction - weight x taken share), then the kit's Pre entries on those numbers. The heavier the hit,
    /// the more it moves the numbers and the bigger the tools allowed (PreMin).
    /// A hit landing within LandSoon (or landed, the HP not showing it yet) takes this slot for the heal it
    /// calls for, on the numbers after it, with the press held until it lands (heal before damage).
    /// </summary>
    private static HealDecision? Pre(HealState s, HealKitDef kit, List<HealMember> all, bool gcd)
    {
        var r = kit.Rules;
        foreach (var hit in s.Incoming.Where(h => h.In <= r.PreWindow && (h.In > 0 || (h.FromCast && h.In > -HealPlanner.LandedHold))).OrderBy(h => h.In))
        {
            var taken = hit.Taken ? hit.Weight : hit.Weight * (hit.Buster ? r.BusterTaken : r.RaidwideTaken);
            var hitWho = hit.Targets.Count > 0 ? all.Where(m => hit.Targets.Contains(m.Key)).ToList()
                : hit.Buster ? all.Where(m => m.Role == HealRole.Tank).Take(1).ToList() : all;
            if (hitWho.Count == 0) continue;
            var frac = hitWho.ToDictionary(m => m.Key, m => m.Frac - TakenFor(m, hit, r));
            var landing = hit.In <= r.LandSoon && taken >= HealPlanner.HitMinWeight;
            // Already answered: nothing more for it until its damage shows (then the reactive rules).
            if (landing && hit.Answered) continue;
            // Further off, a cast bar's hit (its size learned, an [Estimate]) only moves heals ahead of it when it
            // would leave someone low: in replay, top-ups for hits that left them at 70% were mostly overheal.
            if (!landing && hit.FromCast && frac.Values.Min() >= r.CastPreBelow) continue;
            var d = Reactive(s, kit, all, gcd, (hit, frac), landing);
            if (d != null) return d;
        }
        return null;
    }

    /// <summary>Swiftcast then the raise (healer first, then tank, then a raiser, then anyone); hard-cast standing still when Swiftcast is down.</summary>
    private static HealDecision? Raise(HealState s, HealKitDef kit, bool gcd)
    {
        if (kit.Raise is not { } rz) return null;
        var me = s.Me!;
        var dead = s.Members.Where(m => m.Dead && !m.IsMe && m.MaxHp > 0 && m.DeadFor >= kit.Rules.RaiseDelay && m.Distance <= kit.Rules.Range &&
                                        !HasAny(m, rz.Pending))
            .OrderBy(m => m.Role == HealRole.Healer ? 0 : m.Role == HealRole.Tank ? 1 : m.Job is "RDM" or "SMN" ? 2 : 3).ThenBy(m => m.Distance).FirstOrDefault();
        if (dead == null) return null;
        var swift = me.Has(rz.Swiftcast);
        // White Mage's Thin Air makes the raise free: with Swiftcast up, or when the MP for it isn't there.
        var free = !gcd && rz.Free is { } fr && !me.Has(fr) && s.Ready(fr, me) ? fr : null;
        if (!s.Ready(rz.Action, dead))
            return free != null && s.Mp < rz.Mp && (swift || s.Ready(rz.Swiftcast, me) || !s.Moving)
                ? new HealDecision(free, null, me, $"MP {s.Mp:0}, for a raise on {dead.Job}", false, false) : null;
        if (!gcd)
        {
            // Saving MP that isn't short: only in a weave no heal wants (a replay of that run had it ahead of Liturgy of the Bell).
            if (swift) return free != null && Reactive(s, kit, s.Members.Where(m => !m.Dead && m.MaxHp > 0 && m.Distance <= kit.Rules.Range).ToList(), false, null, false) == null
                ? new HealDecision(free, null, me, $"for a raise on {dead.Job}", false, false) : null;
            // Walking off with the body near the edge of reach: Swiftcast would run out first (the owner's Dec 24 run).
            if (s.Moving && dead.Distance > kit.Rules.Range - 7) return null;
            return s.Ready(rz.Swiftcast, me) ? new HealDecision(rz.Swiftcast, null, me, $"for a raise on {dead.Job}", false, false) : null;
        }
        if (swift) return new HealDecision(rz.Action, null, dead, $"raise {dead.Job} (Swiftcast)", true, false);
        // Swiftcast still up: wait for the weave slot to use it. Down: hard-cast, standing still.
        if (s.Ready(rz.Swiftcast, me) || s.Moving) return null;
        return new HealDecision(rz.Action, null, dead, $"raise {dead.Job} (hard cast, Swiftcast on cooldown)", true, false);
    }

    /// <summary>
    /// Lowest member, with RSR's overrides: tank under 45%, another healer under 40%, you under 40%. With someone in
    /// danger the overrides only choose among those in danger (the owner's Dec 24 run: a healer at 34% before a DPS at 19%).
    /// </summary>
    public static HealMember? PickTarget(List<HealMember> all, HealRules r) => PickTarget(all, r, m => m.Frac);

    private static HealMember? PickTarget(List<HealMember> all, HealRules r, Func<HealMember, double> f)
    {
        if (all.Any(m => f(m) < r.Emergency)) all = all.Where(m => f(m) < r.Emergency).ToList();
        var tank = all.Where(m => m.Role == HealRole.Tank && f(m) < r.TankFirst).OrderBy(f).FirstOrDefault();
        if (tank != null) return tank;
        var healer = all.Where(m => m.Role == HealRole.Healer && !m.IsMe && f(m) < r.HealerFirst).OrderBy(f).FirstOrDefault();
        if (healer != null) return healer;
        var me = all.FirstOrDefault(m => m.IsMe && f(m) < r.SelfFirst);
        if (me != null) return me;
        return all.OrderBy(f).FirstOrDefault(m => f(m) < 1);
    }

    /// <summary>A member's threshold for this heal (or the global one), slid toward the HoT value by time left.</summary>
    public static double Threshold(HealMember m, HealEntry? e, bool gcd, HealKitDef kit)
    {
        var r = kit.Rules;
        var baseT = gcd ? r.SingleGcd : r.SingleOgcd;
        if (e?.Below is { } b) baseT = b;
        if (m.Role == HealRole.Tank && e?.TankBelow is { } tb) baseT = tb;
        var hot = gcd ? r.SingleGcdHot : r.SingleOgcdHot;
        var left = kit.HotStatuses.Select(h => m.Statuses.TryGetValue(h, out var x) ? (x <= 0 ? 15 : x) : m.OnTheWay.Contains(h) ? 15 : 0).DefaultIfEmpty(0).Max();
        if (left <= 0 || hot >= baseT) return baseT;
        return baseT - (baseT - hot) * Math.Min(left, 15) / 15;
    }

    /// <summary>
    /// HP one cure potency restores: from your stats when they're known at your level (FromStats), else as a share
    /// of your own max HP [Estimate]: from the owner's Dec 8-9 healer runs
    /// (heal-replay "HP per potency"): about 0.00061 at levels 50-60, 0.00042 at 90-100; in between, a line.
    /// </summary>
    public static double HpPerPotency(int level, double myMaxHp, HealStats? stats = null)
    {
        if (stats != null && FromStats(level, stats) is { } exact) return exact;
        var share = level <= 60 ? 0.00061 : level >= 90 ? 0.00042 : 0.00061 + (0.00042 - 0.00061) * (level - 60) / 30.0;
        return share * myMaxHp;
    }

    /// <summary>
    /// HP one cure potency restores without a crit, from your stats: a crit is a bonus, never counted on (what a heal
    /// is sized at, whether it's enough, and when someone dies). Healing buffs aren't in it either.
    /// f(Mind) x f(Determination) x f(weapon damage) x 1.3 (Maim and Mend), then a +-3% roll. The form is Allagan
    /// Studies'; the Mind factor is measured from the owner's Dec 8-9 runs: 0.408 at level 100 (the same from two runs
    /// with 4388 and 6486 Mind); 0.454 at 60 and 0.416 at 50 [Estimate: one run each]; 0.373 at 90 [Estimate: one run,
    /// synced weapon damage assumed]. 70 and 80 are Allagan Studies' published 100/264 and 100/304 (Shadowbringers)
    /// [Estimate: not checked against a run at those levels yet]. A line between the levels [Estimate]. Null under 50.
    /// </summary>
    public static double? FromStats(int level, HealStats s)
    {
        (int L, double Main, double Div, double K)[] at =
            { (50, 202, 341, 0.416), (60, 218, 600, 0.454), (70, 292, 900, 0.379), (80, 340, 1300, 0.329), (90, 390, 1900, 0.373), (100, 440, 2780, 0.408) };
        var i = level is >= 50 and <= 100 ? Math.Min((level - 50) / 10, at.Length - 2) : -1;
        if (i < 0 || s.Mind <= 0 || s.WeaponDamage <= 0) return null;
        var x = (level - at[i].L) / 10.0;
        double Mix(double a, double b) => a + (b - a) * x;
        var main = Mix(at[i].Main, at[i + 1].Main);
        var mind = 1 + Mix(at[i].K, at[i + 1].K) * Math.Max(0, s.Mind - main) / 100;
        var det = 1 + Math.Floor(140 * Math.Max(0, s.Determination - main) / Mix(at[i].Div, at[i + 1].Div)) / 1000;
        var wd = (Math.Floor(main * 0.115) + s.WeaponDamage) / 100;
        return mind * det * wd * 1.3;
    }

    private static bool HasHot(HealMember m, HealKitDef kit) => kit.HotStatuses.Any(h => m.Has(h) || m.OnTheWay.Contains(h));
    private static bool HasThrough(HealMember m, string list, double seconds) => list.Split('|')
        .Any(n => m.Statuses.TryGetValue(n, out var left) && (left <= 0 || left > seconds));
    private static bool HasOrGets(HealMember m, string list, double seconds = 0) => HasThrough(m, list, seconds) || list.Split('|').Any(m.OnTheWay.Contains);
    private static bool HasAny(HealMember m, string list) => list.Split('|').Any(m.Has);
    private static bool RoleIs(HealMember m, string role) =>
        role.Equals("Tank", StringComparison.OrdinalIgnoreCase) ? m.Role == HealRole.Tank :
        role.Equals("Healer", StringComparison.OrdinalIgnoreCase) ? m.Role == HealRole.Healer :
        role.Equals("Self", StringComparison.OrdinalIgnoreCase) ? m.IsMe : m.Role == HealRole.Dps;
}
