using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CombatPilot.Jobs;

// The job files (Jobs/*.json, embedded) describe each job as data, so the engine holds nothing
// job-specific. A new patch or expansion means editing a job file, not the engine.

public sealed class JobDef
{
    public string Job { get; set; } = "";
    /// <summary>Class/job abbreviations this file covers (WAR and its base class MRD).</summary>
    public List<string> ClassJobs { get; set; } = new();
    public string Patch { get; set; } = "";
    /// <summary>Where the numbers come from and how they're kept current (free text).</summary>
    public string DataPolicy { get; set; } = "";
    public string Source { get; set; } = "";
    public GaugeDef? Gauge { get; set; }
    /// <summary>[Estimate] average potency per second, used to value buffs that outlast the look-ahead.</summary>
    public double PotencyPerSecond { get; set; } = 220;

    /// <summary>
    /// The job's potency per second at a level, for the planner's equal-time plans (the time left before the
    /// look-ahead ends is worth this much a second; only jobs with horizonSecondsAt use them: Black Mage
    /// below 80). Job files give level 100's; at 50 that made short casts look so much better that Black
    /// Mage spammed Freeze in Umbral Ice. (Buff and cooldown values keep level 100's: scaling them too
    /// cost tanks and melee 1-3% on some packs.) [Estimate] Generic curve from the
    /// simulator's level sweep (tanks and melee, Dec 2026, average ratio to level 100): 50 52%, 60 58%,
    /// 70 69%, 80 77%, 90 84%. A job file can give its own (potencyPerSecondAt: level -> potency/s).
    /// </summary>
    public double PotencyPerSecondFor(int level)
    {
        if (level >= 100) return PotencyPerSecond;
        if (PotencyPerSecondAt.Count > 0 && PotencyPerSecondAt.Keys.Any(k => k <= level))
            return PotencyPerSecondAt[PotencyPerSecondAt.Keys.Where(k => k <= level).Max()];
        var pts = LevelCurve;
        for (var i = 1; i < pts.Length; i++)
            if (level <= pts[i].Level)
            {
                var (l0, r0) = pts[i - 1]; var (l1, r1) = pts[i];
                return PotencyPerSecond * (r0 + (r1 - r0) * (level - l0) / (double)(l1 - l0));
            }
        return PotencyPerSecond;
    }

    public Dictionary<int, double> PotencyPerSecondAt { get; set; } = new();

    private static readonly (int Level, double Ratio)[] LevelCurve =
        { (1, 0.20), (30, 0.40), (50, 0.52), (60, 0.58), (70, 0.69), (80, 0.77), (90, 0.84), (100, 1.0) };
    /// <summary>
    /// Look at least this many GCDs ahead (Settings can go higher). Jobs whose combos or DoTs cycle
    /// slower than the default look-ahead need it: Dragoon's two combos take 10 GCDs, and with 6
    /// it clipped Power Surge and Chaotic Spring because the cost fell past the end of the plan.
    /// </summary>
    public int MinHorizonGcds { get; set; }
    /// <summary>
    /// Look ahead this many seconds instead of a GCD count (0: count GCDs). For jobs whose GCDs differ
    /// in length (Summoner: Emerald Rite 1.5, Slipstream 3.5), a GCD count compares plans of unequal
    /// time: four Emerald Rites looked worse than four Ruin IIIs although they take 40% less time.
    /// Plans that end early are topped up at potencyPerSecond.
    /// </summary>
    public double HorizonSeconds { get; set; }
    /// <summary>
    /// Look-ahead by level band ("60": 42 = 42 s from level 60 until the next key; above the last key
    /// HorizonSeconds). Black Mage 60-79: a Fire phase without Despair/Xenoglossy is longer than 30 s at a
    /// 2.5 s GCD, and a shorter look-ahead never left Umbral Ice (Blizzard IV ~20 a minute).
    /// </summary>
    public Dictionary<int, double> HorizonSecondsAt { get; set; } = new();
    public double HorizonFor(int level)
    {
        var keys = HorizonSecondsAt.Keys.Where(k => k <= level).ToList();
        if (keys.Count == 0) return HorizonSeconds;
        var k = keys.Max();
        return HorizonSecondsAt[k] > 0 ? HorizonSecondsAt[k] : HorizonSeconds;
    }
    /// <summary>Never break a running combo or press a step uncomboed (tested per job in the simulator at live settings).</summary>
    public bool StrictCombos { get; set; }
    /// <summary>
    /// Never press an action that throws away a proc or stacks while what spends them is usable
    /// (Summoner: summoning the next primal with Emerald Rites or Crimson Strike still up). Per job,
    /// tested in the simulator: the general version broke Paladin.
    /// </summary>
    public bool KeepProcs { get; set; }
    public Dictionary<string, StatusDef> Statuses { get; set; } = new();
    public List<ActionDef> Actions { get; set; } = new();
    /// <summary>Simple fixed priority used if the planner fails (safe mode).</summary>
    public List<string> SafeOrder { get; set; } = new();
    /// <summary>Gap closer whose charges can be kept in reserve (bar toggle).</summary>
    public TravelDef? Travel { get; set; }
    /// <summary>
    /// Melee GCDs of a job that otherwise stands at range (Red Mage's enchanted combo): once one can be pressed,
    /// auto-move walks into reach for it.
    /// </summary>
    public List<string> StepInFor { get; set; } = new();
    /// <summary>A short self shield pressed just before a raidwide (Reaper's Arcane Crest).</summary>
    public RaidwideShieldDef? RaidwideShield { get; set; }
    /// <summary>Healers: what to heal and when (pressed while Live, logged while listening).</summary>
    public CombatPilot.Engine.Healing.HealKitDef? Heals { get; set; }
    /// <summary>Actions held while the bar's Burst toggle is on Hold.</summary>
    public List<string> Burst { get; set; } = new();
    /// <summary>Main stat, for picking potions (Strength, Dexterity, Intelligence, Mind).</summary>
    public string MainStat { get; set; } = "Strength";
    /// <summary>Actions shown as buttons on the bar (click = queue it). Empty: every oGCD.</summary>
    public List<string> Bar { get; set; } = new();
    /// <summary>
    /// Used with no enemy to hit (between pulls, or a boss untargetable mid-fight), in order, while their
    /// conditions hold: Monk's chakra, Pictomancer's motifs.
    /// </summary>
    public List<DowntimeUse> Downtime { get; set; } = new();
    /// <summary>Statuses the simulator starts the pull with (the gauge timers above).</summary>
    public List<Grant> CombatStatuses { get; set; } = new();
    /// <summary>False for casters: walking costs casts, so moving is weighed more heavily.</summary>
    public bool CastsWhileMoving { get; set; } = true;
    /// <summary>Status that makes every positional land (role action True North).</summary>
    public string TrueNorthStatus { get; set; } = "True North";
    /// <summary>Openers, first = default. Run from a countdown (or the bar).</summary>
    public List<OpenerDef> Openers { get; set; } = new();
    /// <summary>[Estimate] potency one MP is worth when still in hand at the end of the look-ahead (0: MP doesn't matter to this job's damage).</summary>
    public double MpValue { get; set; }
    /// <summary>
    /// MpValue by level band (highest key at or below your level wins; above none, MpValue). White Mage
    /// below 72: 400-MP Stone IV with no Lily-to-Misery payoff ran dry at 0.03 (20 s of lost GCDs on a
    /// 5-minute dummy at 70), because Thin Air and Lucid Dreaming looked worth 12 potency.
    /// </summary>
    public Dictionary<int, double> MpValueAt { get; set; } = new();
    public double MpValueFor(int level)
    {
        var keys = MpValueAt.Keys.Where(k => k <= level).ToList();
        return keys.Count > 0 ? MpValueAt[keys.Max()] : MpValue;
    }
    /// <summary>
    /// MP refills between pulls (Black Mage: Umbral Ice / Umbral Soul), so MP left once every enemy is
    /// expected dead is worth nothing at the plan's end. Healers carry theirs into the next pull.
    /// </summary>
    public bool MpRefillsBetweenPulls { get; set; }
    /// <summary>[Estimate] MP regained per 3 s server tick in combat (2% of 10,000).</summary>
    public int MpRegenPerTick { get; set; } = 200;

    public ActionDef? Find(string name) => Actions.FirstOrDefault(a => a.Name == name);

    /// <summary>
    /// This job as it is at a level: every "byLevel" entry that covers it applied, and boost potencies at
    /// that level. The binding works on this copy, so nothing after it has to think about levels (traits
    /// change much more than potencies: Bloodfest gives 2 cartridges below 88, Delirium frees Bloodspiller
    /// below 96, Gluttony gives Soul Reaver below 96).
    /// </summary>
    public JobDef At(int level)
    {
        var d = (JobDef)MemberwiseClone();
        d.Gauge = Gauge == null ? null : LevelPatch.Apply(Gauge, Gauge.ByLevel, level);
        d.Statuses = Statuses.ToDictionary(kv => kv.Key, kv => LevelPatch.Apply(kv.Value, kv.Value.ByLevel, level));
        d.Actions = Actions.Select(a =>
        {
            var x = LevelPatch.Apply(a, a.ByLevel, level);
            if (!x.Boosts.Any(b => b.PotencyAt.Count > 0)) return x;
            if (x == a) x = LevelPatch.Copy(a);
            foreach (var b in x.Boosts)
                if (LevelPotency.At(b.PotencyAt, b.Potency, level) is { } p) b.Potency = p;
            return x;
        }).ToList();
        return d;
    }
}

/// <summary>
/// A lower-level version of a status, action or the gauge: { "maxLevel": 87, "set": { "max": 2 } } replaces
/// those fields up to level 87. Lists are replaced whole. Several may apply, in order. From the tooltips
/// at each level (tools/sim/level_potencies.py describes the source).
/// </summary>
public sealed class LevelPatch
{
    /// <summary>From / up to this level (0: no limit).</summary>
    public int MinLevel { get; set; }
    public int MaxLevel { get; set; }
    public JObject Set { get; set; } = new();

    private static readonly JsonSerializerSettings Replace = new() { ObjectCreationHandling = ObjectCreationHandling.Replace, MissingMemberHandling = MissingMemberHandling.Error };

    public static T Copy<T>(T def) where T : class =>
        JsonConvert.DeserializeObject<T>(JsonConvert.SerializeObject(def), Replace)!;

    /// <summary>The definition at a level: itself when nothing differs, else a changed copy.</summary>
    public static T Apply<T>(T def, List<LevelPatch> patches, int level) where T : class
    {
        var result = def;
        foreach (var p in patches)
        {
            if (p.MinLevel > level || (p.MaxLevel > 0 && level > p.MaxLevel)) continue;
            if (ReferenceEquals(result, def)) result = Copy(def);
            JsonConvert.PopulateObject(p.Set.ToString(), result, Replace);
        }
        return result;
    }
}

public sealed class OpenerDef
{
    public string Name { get; set; } = "";
    public string Source { get; set; } = "";
    /// <summary>Seconds before the countdown ends to press the first action (Warrior: Tomahawk at 0.7).</summary>
    public double Prepull { get; set; }
    /// <summary>Written for this level and up (below it the planner opens instead).</summary>
    public int MinLevel { get; set; }
    /// <summary>Each step: a GCD, then the oGCDs woven after it. "Potion" is skipped when potions are off.</summary>
    public List<List<string>> Steps { get; set; } = new();
    /// <summary>
    /// Pressed during the countdown before the first GCD, each at its time (seconds before 0):
    /// Samurai's Meikyo Shisui at 14, Monk's Forbidden Meditation at 1.
    /// </summary>
    public List<PrepullPress> PrepullPresses { get; set; } = new();
    /// <summary>Gauge at the pull (simulator only; in game the gauge is read): Monk's 5 chakra from meditating.</summary>
    public int StartGauge { get; set; }
}

public sealed class PrepullPress
{
    public string Action { get; set; } = "";
    public double At { get; set; }
}

public sealed class RaidwideShieldDef
{
    public string Action { get; set; } = "";
    /// <summary>Pressed when the hit lands within this many seconds (the shield must still be up then).</summary>
    public double Before { get; set; } = 3;
    /// <summary>Not this close to the hit (the press would land after it).</summary>
    public double After { get; set; } = 0.4;
}

public sealed class TravelDef
{
    public string Action { get; set; } = "";
    public int Keep { get; set; } = 1;
}

public sealed class GaugeDef
{
    public string Name { get; set; } = "";
    public int Max { get; set; } = 100;
    /// <summary>[Estimate] potency one point of gauge is worth when left over at the end of the look-ahead.</summary>
    public double ValuePerUnit { get; set; }
    /// <summary>What differs at lower levels (LevelPatch).</summary>
    public List<LevelPatch> ByLevel { get; set; } = new();
    /// <summary>A higher cap while a status is up (Gunbreaker: 6 cartridges under Bloodfest).</summary>
    public GaugeMaxWith? MaxWith { get; set; }
}

public sealed class GaugeMaxWith
{
    public string Status { get; set; } = "";
    public int Max { get; set; }
}

public sealed class StatusDef
{
    /// <summary>What differs at lower levels (LevelPatch).</summary>
    public List<LevelPatch> ByLevel { get; set; } = new();
    /// <summary>Multiplies all damage while up (e.g. Surging Tempest 1.10).</summary>
    public double DamageMult { get; set; } = 1.0;
    /// <summary>
    /// Kept up by the normal rotation (Dragoon's Power Surge from every other combo): no value for
    /// time left at the end of the plan. Otherwise the planner refreshes it early just to end with a
    /// longer timer (seen live: Chaotic Spring combo every cycle, a Lance Barrage combo broken for it).
    /// </summary>
    public bool Maintained { get; set; }
    /// <summary>While up, these actions are guaranteed critical direct hits (one stack used per action).</summary>
    public List<string> CritDhFor { get; set; } = new();
    /// <summary>While up, these actions are guaranteed critical hits (not direct hits); "*" = the next weaponskill (Life Surge).</summary>
    public List<string> CritFor { get; set; } = new();
    /// <summary>[Estimate] potency a stack is worth when still up at the end of the look-ahead.</summary>
    public double TerminalValue { get; set; }
    /// <summary>
    /// TerminalValue by level when what spends the status is weaker below it (Machinist's Battery: Rook
    /// Autoturret below 80, Automaton Queen from 80). The highest level at or below yours wins; below
    /// the lowest, the lowest's value.
    /// </summary>
    public Dictionary<int, double> TerminalValueAt { get; set; } = new();
    public double TerminalValueFor(int level)
    {
        if (TerminalValueAt.Count == 0) return TerminalValue;
        var keys = TerminalValueAt.Keys.Where(k => k <= level).ToList();
        return keys.Count > 0 ? TerminalValueAt[keys.Max()] : TerminalValueAt[TerminalValueAt.Keys.Min()];
    }
    /// <summary>
    /// Simulator: this status ends as soon as that one is gone (Reaper below 90: Enshrouded ends with the
    /// last Lemure Shroud). Live reads the real status.
    /// </summary>
    public string? EndsWithout { get; set; }
    /// <summary>Simulator: granted when the last stack is used (Hyperphantasia: Rainbow Bright). Live reads the real status.</summary>
    public Grant? WhenUsedUp { get; set; }
    /// <summary>[Estimate] potency counted against a plan for each stack still unused at its end, or left to run out.</summary>
    public double LostPerStack { get; set; }
    public int MaxStacks { get; set; } = 0;
    /// <summary>While up, every damaging weaponskill adds this potency and uses a stack (Bunshin's shadow).</summary>
    public double ExtraPerWeaponskill { get; set; }
    /// <summary>Gauge each of those extra hits gives (Dark Knight's Blood Weapon: 10 Blood per weaponskill).</summary>
    public int ExtraGauge { get; set; }
    /// <summary>
    /// The extra hit uses a stack (Bunshin, Blood Weapon). False: a lasting effect that pays on every
    /// weaponskill while up ([Estimate] Bard's Mage's Ballad: the Heartbreak Shots its Repertoire frees).
    /// </summary>
    public bool ExtraUsesStack { get; set; } = true;
    /// <summary>MP each of those weaponskills restores (Blood Weapon: 600).</summary>
    public int ExtraMp { get; set; }
    /// <summary>
    /// Ends when any weaponskill or spell is used (Gunbreaker's Ready to Rip/Tear/Gouge/Blast: the
    /// Continuation has to be woven before the next GCD or it's lost).
    /// </summary>
    public bool EndsOnGcd { get; set; }
    /// <summary>
    /// A running timer: each time it runs out it gives EveryStacks of EveryStatus and starts again
    /// (Black Mage's Polyglot every 30 s, White Mage's lilies and Sage's Addersgall every 20 s). Live, the
    /// timer is read from the gauge; in the simulator it starts at the pull (job file "combatStatuses").
    /// </summary>
    public double Every { get; set; }
    public string? EveryStatus { get; set; }
    public int EveryStacks { get; set; } = 1;
    /// <summary>MP regained per 3 s tick while up (Lucid Dreaming 550).</summary>
    public int MpPerTick { get; set; }
    /// <summary>At MaxStacks, this status is replaced by AtMax (Burgeoning Fury -> Wrathful).</summary>
    public string? AtMax { get; set; }
    public double AtMaxDuration { get; set; }
}

public sealed class WindowHold
{
    /// <summary>The action that opens the window, and its status.</summary>
    public string Action { get; set; } = "";
    /// <summary>The next use of this throws the kept one away (the next draw).</summary>
    public string LostWith { get; set; } = "";
    /// <summary>The window has to open at least this long (s) before that [Estimate]: room for both weaves.</summary>
    public double Room { get; set; } = 4;
}

public sealed class PressWith
{
    /// <summary>The cooldown to go out right after.</summary>
    public string Action { get; set; } = "";
    /// <summary>Wait when that one is ready, or back within this long (s).</summary>
    public double Within { get; set; } = 20;
}

public sealed class ActionDef
{
    public string Name { get; set; } = "";
    /// <summary>What differs at lower levels (LevelPatch).</summary>
    public List<LevelPatch> ByLevel { get; set; } = new();
    /// <summary>The hotbar action that turns into this one (Fell Cleave -> Inner Chaos). Default: itself.</summary>
    public string? Press { get; set; }
    /// <summary>Other buttons it can appear on (Drakesbane: Wheeling Thrust's after Fang and Claw, and the reverse).</summary>
    public List<string> PressAlso { get; set; } = new();
    /// <summary>A trait replaces this action with another at a higher level (Berserk -> Inner Release).</summary>
    public string? UpgradedTo { get; set; }
    /// <summary>
    /// The area version of these single-target GCDs ("|" between alternatives: Guillotine -> "Gibbet|Gallows").
    /// On one target it's never planned while one of them is usable and in reach (live 0.26: Guillotine,
    /// Soul Scythe, Dyskrasia II, Scattergun, High Thunder II and Moulinet all went out on a single dummy).
    /// </summary>
    public string? AoeOf { get; set; }
    /// <summary>
    /// From this many targets hit, the single-target actions named in AoeOf are left out while this one
    /// is usable (the job's AoE breakpoint, from The Balance). 0 = the score decides.
    /// </summary>
    public int PreferAt { get; set; }
    public double Potency { get; set; }
    /// <summary>
    /// Potency by level where it isn't level 100's ("1": 150, "84": 200: 150 up to 83, 200 from 84). From
    /// the game's tooltips at each level (tools/sim/level_potencies.py). See LevelPotency.
    /// </summary>
    public Dictionary<int, double> PotencyAt { get; set; } = new();
    /// <summary>The same for ComboPotency.</summary>
    public Dictionary<int, double> ComboPotencyAt { get; set; } = new();
    /// <summary>The same for the damage over time (Dot) per tick.</summary>
    public Dictionary<int, double> DotPotencyAt { get; set; } = new();
    /// <summary>
    /// Pet actions (Summoner's primals and demis, Ninja's Bunshin): pets hit for this share of the
    /// tooltip potency. Applied to the tooltip and the job file's number alike. EchoSim on the owner's gear:
    /// Summoner pets land at 0.775 (Titan II 800 -> 620, Exodus 1500 -> 1162, Akh Morn 1300 -> 1007).
    /// </summary>
    public double PetMult { get; set; } = 1;
    /// <summary>Combo step it follows; several allowed, separated by "|" (Lance Barrage: "True Thrust|Raiden Thrust").</summary>
    public string? ComboFrom { get; set; }
    public double ComboPotency { get; set; }
    /// <summary>Only usable as a combo step (Drakesbane only exists after Fang and Claw / Wheeling Thrust).</summary>
    public bool RequiresCombo { get; set; }
    /// <summary>Damage over time put on the target (snapshots your buffs when applied).</summary>
    public DotDef? Dot { get; set; }
    /// <summary>More damage over time it applies or refreshes (Bard's Iron Jaws: both bites).</summary>
    public List<DotDef> Dots { get; set; } = new();
    /// <summary>
    /// Single-target DoT spread to other enemies only while at most this many are fighting (0: no limit).
    /// Set from the simulator's packs where spreading measured a loss (Samurai's Higanbana spends the Sen
    /// a Tenka/Tendo Goken would use).
    /// </summary>
    public int SpreadUpTo { get; set; }
    /// <summary>
    /// Uses up every stack of a status and adds this much potency per stack (Machinist's Automaton
    /// Queen: Battery, kept as stacks of 10).
    /// </summary>
    public PotencyPerStack? PotencyPerStack { get; set; }
    /// <summary>
    /// Potency that grows with the gauge (Beastmaster's TP spenders: 400 at 100 TP up to 1,000 at 250).
    /// [Assumption] linear in between ("increases up to 1,000 as TP nears maximum").
    /// </summary>
    public GaugeScale? PotencyByGauge { get; set; }
    /// <summary>Spends the whole gauge (GaugeCost is then the minimum): "All TP will be expended".</summary>
    public bool GaugeAll { get; set; }
    /// <summary>Uses up every stack of a status for gauge and/or stacks of another (Beastmaster's Rally, Rallying Cheer).</summary>
    public PerStackGain? PerStack { get; set; }
    /// <summary>Guaranteed critical direct hit.</summary>
    public bool CritDh { get; set; }
    /// <summary>Guaranteed critical hit (not direct hit): Samurai's Iaijutsu and Ogi Namikiri.</summary>
    public bool Crit { get; set; }
    /// <summary>
    /// Counts as a combo step while this status is up, using one stack (Samurai's Meikyo Shisui:
    /// Gekko, Kasha and Yukikaze get their combo potency and bonuses without the combo).
    /// </summary>
    public string? ComboWith { get; set; }
    /// <summary>Usable from range (no melee needed).</summary>
    public bool Ranged { get; set; }
    public bool RangedOk { get; set; }
    /// <summary>
    /// With a RangedOk GCD that spends stacks (Viper's Uncoiled Fury): this many stacks stay for when you
    /// can't reach your target. In melee range it goes out only above that, on two or more enemies, or when the fight is about to end.
    /// </summary>
    public int KeepForRange { get; set; }
    /// <summary>EndsOnGcd statuses this GCD leaves up (Viper: Uncoiled Fury doesn't drop a readied coil).</summary>
    public List<string> KeepsReady { get; set; } = new();
    /// <summary>A GCD that doesn't break the current combo (since 7.0 most don't).</summary>
    public bool KeepsCombo { get; set; }
    /// <summary>
    /// Override of the shape read from game data: "self" (circle around you), "target" (circle around
    /// the target), "cone" or "line" (from you toward the target). Null: use the game's data.
    /// </summary>
    public string? Aoe { get; set; }
    public double Radius { get; set; }
    /// <summary>Cone angle in degrees (game data has no angle; default 90).</summary>
    public double Angle { get; set; }
    /// <summary>Line width (default: the game's).</summary>
    public double Width { get; set; }
    /// <summary>Potency lost per additional target (0.5 = 50% less). Read from the tooltip when it says so.</summary>
    public double Falloff { get; set; }
    public int GaugeCost { get; set; }
    /// <summary>Status whose stack makes this free (and is used up by it).</summary>
    public string? FreeWith { get; set; }
    public List<Condition> Requires { get; set; } = new();
    public List<string> Consumes { get; set; } = new();
    public List<Grant> Grants { get; set; } = new();
    public Extend? Extends { get; set; }
    /// <summary>Moves you to the target (dash/jump): checked against danger zones and for floor first.</summary>
    public bool MovesToTarget { get; set; }
    /// <summary>"rear" or "flank": bonus potency when hit from there (or under True North).</summary>
    public string? Positional { get; set; }
    /// <summary>Extra potency when the positional lands (applies to the combo potency too).</summary>
    public double PositionalBonus { get; set; }
    /// <summary>Moves you a fixed distance from where you face: "back" (Elusive Jump, Displacement) or "forward".</summary>
    public string? Moves { get; set; }
    public double MoveDistance { get; set; }
    public Reduce? ReducesRecast { get; set; }
    /// <summary>More recasts it shortens (Machinist's Blazing Shot: Double Check and Checkmate).</summary>
    public List<Reduce> ReducesRecastMore { get; set; } = new();
    /// <summary>
    /// Pressed as a series of buttons (Ninja: "Ten", "Chi", "Ninjutsu"). Planned as one GCD of GcdTime
    /// seconds; the Pilot presses the steps in order (each step: a job-file action name).
    /// </summary>
    public List<string>? Sequence { get; set; }
    /// <summary>GCD time this action takes, when fixed (mudras + ninjutsu: 0.5 each + 1.5). 0: your GCD.</summary>
    public double GcdTime { get; set; }
    /// <summary>
    /// Base GCD recast (at 2.5 s) for a GCD on charges whose own recast is its charge timer (Viper's
    /// Vicewinder: 3.0 s, scaled by your GCD). 0: from the game data.
    /// </summary>
    public double GcdRecast { get; set; }
    /// <summary>
    /// Keep the job file's potency instead of the tooltip's (Black Mage: the file's fire potencies include
    /// Astral Fire III's x1.8; the tooltip's don't, and live the planner then preferred Fire III / Paradox
    /// loops over Fire IV).
    /// </summary>
    public bool KeepPotency { get; set; }
    /// <summary>Never pressed for fewer enemies than this (Ninja's Doton, or Hissatsu: Kyuten where Shinten is the better button).</summary>
    public int MinHits { get; set; }
    /// <summary>Seconds after starting it before an oGCD can be woven (Raiton: after the two mudras and the lock).</summary>
    public double WeaveFrom { get; set; }
    /// <summary>Uses a charge of another action (ninjutsu: a mudra charge), unless one of FreeWith is up.</summary>
    public ChargeUse? UsesCharge { get; set; }
    /// <summary>Statuses this uses one stack of (Fleeting Raiju: Raiju Ready).</summary>
    public List<string> ConsumesStack { get; set; } = new();
    /// <summary>
    /// Stacks of a status it costs (a second gauge kept as stacks: Reaper's Soul in 10s, Lemure's
    /// Slice: 2 Void Shroud). Not usable with fewer.
    /// </summary>
    public List<StackCost> StackCost { get; set; } = new();
    /// <summary>Charges at your level when the game data doesn't say (a trait adds them: Life Surge 2 at 88). Simulator only; in game the game knows.</summary>
    public int Charges { get; set; }
    /// <summary>Number of hits at the tooltip's potency (Dream Within a Dream: 3).</summary>
    public int Hits { get; set; } = 1;
    /// <summary>Never chosen by the planner (mudras, the Ninjutsu button): only pressed as a step.</summary>
    /// <summary>
    /// The planner uses it only up to this level (0: always). White Mage's Thin Air: needed for MP below 72;
    /// above, the MP doesn't run short, and pressing it threw off the pack plans (Afflatus Misery unused).
    /// </summary>
    public int PlanUntil { get; set; }
    public bool PlanNever { get; set; }
    /// <summary>
    /// Only when no other GCD is usable (Summoner's Ruin III: every guide and EchoSim spend the
    /// primals first). Without it the look-ahead held Topaz Rites behind Ruin IIIs and ran out of
    /// time for Ifrit before the next demi.
    /// </summary>
    public bool LastResort { get; set; }
    /// <summary>MP cost; null = the game's (Action sheet). Set it when a trait changes the cost (Paladin halves spell costs).</summary>
    public int? MpCost { get; set; }
    /// <summary>Cost multipliers while a status is up (Black Mage: Astral Fire doubles fire costs).</summary>
    public List<MpCostWith> MpCostWith { get; set; } = new();
    /// <summary>Cast time in seconds (spells). A boost marked instant removes it (Divine Might, Requiescat).</summary>
    public double CastTime { get; set; }
    /// <summary>
    /// Cast time multipliers while a status is up with enough stacks, first match wins (Black Mage, trait
    /// Aspect Mastery III at 35: Umbral Ice III halves fire casts, Astral Fire III halves ice casts).
    /// </summary>
    public List<CastTimeWith> CastTimeWith { get; set; } = new();
    /// <summary>
    /// GCD length multipliers while a status is up, first match wins (Pictomancer: Inspiration, inside
    /// Starry Muse, 25% shorter for aetherhue spells and Star Prism; not Holy in White or Comet in Black).
    /// </summary>
    public List<CastTimeWith> RecastWith { get; set; } = new();
    /// <summary>The hard cast (no instant boost) is only for when no melee GCD reaches (Paladin's Holy Spirit).</summary>
    public bool CastOnlyAtRange { get; set; }
    /// <summary>Potency under a status, first match wins (Holy Spirit: Divine Might 500, then Requiescat 700).</summary>
    public List<Boost> Boosts { get; set; } = new();
    /// <summary>
    /// For actions that appear on another button in sequence (Confiteor -> Blade of Faith -> ...):
    /// a status the engine adds while the Press button currently shows this action, so the chain
    /// can be required and granted like any status.
    /// </summary>
    public string? ShownAs { get; set; }
    /// <summary>Cast on a party member chosen by the partner rules (Dancer's Closed Position, Astrologian cards).</summary>
    public bool AllyTarget { get; set; }
    /// <summary>AllyTarget: this action's own job order, best first (the Balance: melee and tanks); empty: PartnerOrder.Default.</summary>
    public List<string> AllyOrder { get; set; } = new();
    /// <summary>Kept for a buff window that comes before it would be lost (the Balance and the Spear for Divination).</summary>
    public WindowHold? HoldFor { get; set; }
    /// <summary>Goes out right after another cooldown, in a party: waits for it when it is ready or nearly back (Radiant Finale: Battle Voice).</summary>
    public PressWith? With { get; set; }
    /// <summary>AllyTarget: goes on yourself when no one else is there (solo).</summary>
    public bool AllySelfIfAlone { get; set; }
    /// <summary>
    /// [Estimate] Potency-equivalent cost of using this when auto-move could get you there instead
    /// (True North: keep the charge for when walking isn't possible).
    /// </summary>
    public double CostIfCanMove { get; set; }
    /// <summary>[Estimate] seconds you're locked after this oGCD when longer than usual (Stardiver). 0: the default.</summary>
    public double AnimationLock { get; set; }

    [JsonIgnore] public string PressName => Press ?? Name;

    private string[]? comboFroms;
    /// <summary>True if this action continues a combo after <paramref name="previous"/>.</summary>
    public bool Follows(string? previous) =>
        previous != null && ComboFrom != null && (comboFroms ??= ComboFrom.Split('|', StringSplitOptions.TrimEntries)).Contains(previous);
}

public sealed class GaugeScale
{
    public int From { get; set; }
    public int To { get; set; }
    public double Min { get; set; }
    public double Max { get; set; }
}

public sealed class PerStackGain
{
    public string Status { get; set; } = "";
    /// <summary>Gauge per stack used.</summary>
    public int Gauge { get; set; }
    /// <summary>Stacks of this status per stack used (Rallying Cheer: Familiar TP).</summary>
    public string? Grant { get; set; }
    public int GrantStacks { get; set; }
}

public sealed class PotencyPerStack
{
    public string Status { get; set; } = "";
    public double Potency { get; set; }
}

public sealed class StackCost
{
    public string Status { get; set; } = "";
    public int Stacks { get; set; } = 1;
}

public sealed class MpCostWith
{
    public string Status { get; set; } = "";
    public double Mult { get; set; } = 1;
}

public sealed class CastTimeWith
{
    public string Status { get; set; } = "";
    public double Mult { get; set; } = 1;
    public int MinStacks { get; set; } = 1;
}

public sealed class ChargeUse
{
    public string Action { get; set; } = "";
    public List<string> FreeWith { get; set; } = new();
}

public sealed class Boost
{
    public string Status { get; set; } = "";
    /// <summary>Only when the action lands as a combo step (Kazematoi on Aeolian Edge).</summary>
    public bool ComboOnly { get; set; }
    public double Potency { get; set; }
    /// <summary>Potency by level where it isn't level 100's (Requiescat's Holy Spirit: 600, 650 from 84, 700 from 94).</summary>
    public Dictionary<int, double> PotencyAt { get; set; } = new();
    /// <summary>Added to the action's own potency instead of replacing it (Beastmaster's combo damage).</summary>
    public double Bonus { get; set; }
    /// <summary>Uses one stack (or the status) up.</summary>
    public bool Consume { get; set; } = true;
    /// <summary>Removes the cast time.</summary>
    public bool Instant { get; set; } = true;
}

public sealed class DotDef
{
    /// <summary>The status it puts on the target (read back from the target, yours only).</summary>
    public string Status { get; set; } = "";
    /// <summary>Potency per tick (every 3 s).</summary>
    public double Potency { get; set; }
    public double Duration { get; set; }
    /// <summary>Only when the action lands as a combo step.</summary>
    public bool ComboOnly { get; set; }
    /// <summary>Only from / up to this level (0 = no limit): Iron Jaws refreshes Venomous Bite below 64, Caustic Bite from 64.</summary>
    public int MinLevel { get; set; }
    public int MaxLevel { get; set; }
}

public sealed class DowntimeUse
{
    public string Action { get; set; } = "";
    /// <summary>On top of the action's own requirements (Monk: chakra below 5).</summary>
    public List<Condition> Requires { get; set; } = new();
}

public sealed class Condition
{
    /// <summary>
    /// The condition only applies from this level (the trait or action that makes it matter); below it
    /// it always holds. Reaper: keep one Lemure Shroud for Communio only from 90 - below, Void/Cross
    /// Reaping spend all five.
    /// </summary>
    public int MinLevel { get; set; }
    /// <summary>The condition only applies up to this level (0 = no limit); above it it always holds.</summary>
    public int MaxLevel { get; set; }
    public string? Status { get; set; }
    /// <summary>With Status: at least this many stacks (Reaper: 5 Soul stacks = 50 Soul).</summary>
    public int? MinStacks { get; set; }
    /// <summary>
    /// With Status: true when it's missing or has at most this many seconds left (Samurai: Higanbana only
    /// when its damage over time is about to run out; refreshing it early spends a Sen for nothing).
    /// </summary>
    public double? MaxLeft { get; set; }
    /// <summary>At least one of these holds (Monk: in raptor form, or under Perfect Balance).</summary>
    public List<Condition>? Any { get; set; }
    /// <summary>
    /// With Status and MaxLead: true while Status's stacks are at most MaxLead above this status's stacks
    /// (Red Mage: no more Black Mana spells while Black Mana leads White Mana by 30 or more).
    /// </summary>
    public string? StacksVs { get; set; }
    public int MaxLead { get; set; }
    /// <summary>All of these hold (used inside Any/Not: Samurai's Higanbana needs exactly one Sen).</summary>
    public List<Condition>? All { get; set; }
    public int? Gauge { get; set; }
    public Condition? Not { get; set; }
}

public sealed class Grant
{
    public int Gauge { get; set; }
    /// <summary>MP restored (Paladin's Riot Blade combo: 1000).</summary>
    public int Mp { get; set; }
    public string? Status { get; set; }
    public double Duration { get; set; }
    public int Stacks { get; set; }
    /// <summary>Add to the remaining time instead of resetting it, up to Max.</summary>
    public bool Extend { get; set; }
    public double Max { get; set; }
    /// <summary>Only when the action lands as a combo step.</summary>
    public bool ComboOnly { get; set; }
    /// <summary>Only while this status is up.</summary>
    public string? IfStatus { get; set; }
    /// <summary>Only from this level (the trait that adds it).</summary>
    public int MinLevel { get; set; }
    /// <summary>Only up to this level (0 = no limit): a lower-level version of the effect.</summary>
    public int MaxLevel { get; set; }
    /// <summary>Not when one of these is up as the action starts (Red Mage: only a hard cast grants Dualcast).</summary>
    public List<string> UnlessStatus { get; set; } = new();
    /// <summary>With IfStatus: only with at least this many stacks of it (Paradox: three Umbral Hearts).</summary>
    public int IfStacks { get; set; }
    /// <summary>
    /// Chance it happens (0 or 1 = always): Bard's Hawk's Eye 35%, Dancer's procs 50%. The simulator rolls
    /// for it; the look-ahead counts the expected value instead (chance x the status's or gauge's worth).
    /// </summary>
    public double Chance { get; set; }
}

public sealed class Extend
{
    public string Status { get; set; } = "";
    public double Seconds { get; set; }
    public double Max { get; set; }
}

public sealed class Reduce
{
    public string Action { get; set; } = "";
    public double Seconds { get; set; }
    public int MinLevel { get; set; }
}

/// <summary>
/// Every role action each job has in game (7.x). Every job file must list all of its role's actions
/// (the simulator's check fails otherwise): rotation ones as usual (True North, Lucid Dreaming,
/// Swiftcast), the rest as planNever, so the engine knows them when you, Mit Planner or Cooldown Grid
/// press them. Added after Monk, Reaper and Viper shipped without True North (Dec 2026).
/// </summary>
public static class RoleActions
{
    private static readonly string[] Tank = { "Rampart", "Low Blow", "Provoke", "Interject", "Reprisal", "Arm's Length", "Shirk" };
    private static readonly string[] Melee = { "Second Wind", "Leg Sweep", "Bloodbath", "Feint", "Arm's Length", "True North" };
    private static readonly string[] Ranged = { "Leg Graze", "Second Wind", "Foot Graze", "Peloton", "Head Graze", "Arm's Length" };
    private static readonly string[] Caster = { "Addle", "Sleep", "Lucid Dreaming", "Swiftcast", "Surecast" };
    private static readonly string[] Healer = { "Repose", "Esuna", "Lucid Dreaming", "Swiftcast", "Surecast", "Rescue" };

    public static string[] For(string job) => job switch
    {
        "PLD" or "WAR" or "DRK" or "GNB" => Tank,
        "MNK" or "DRG" or "NIN" or "SAM" or "RPR" or "VPR" => Melee,
        "BRD" or "MCH" or "DNC" => Ranged,
        "BLM" or "SMN" or "RDM" or "PCT" => Caster,
        "WHM" or "SCH" or "AST" or "SGE" => Healer,
        _ => System.Array.Empty<string>(),
    };
}

