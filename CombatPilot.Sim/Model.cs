using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CombatPilot.Jobs;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CombatPilot.Sim;

/// <summary>One action's data from the public game tables (tools/sim/build_action_data.py).</summary>
public sealed class ActionData
{
    public uint Id { get; set; }
    public int Level { get; set; }
    public int CdGroup { get; set; }
    public int CdGroup2 { get; set; }
    public double Recast { get; set; }
    public double Cast { get; set; }
    public int MaxCharges { get; set; }
    public int Range { get; set; }
    public int EffectRange { get; set; }
    public int CastType { get; set; }
    public int XAxis { get; set; }
    public int MpCost { get; set; }
    public bool CanTargetParty { get; set; }
    public uint ComboFrom { get; set; }
    public bool AffectsPosition { get; set; }
    /// <summary>From the tooltip ("N% less for all remaining enemies").</summary>
    public double Falloff { get; set; }
    /// <summary>From the tooltip ("400 when executed from a target's flank"): the game's positional and its bonus.</summary>
    public string? Positional { get; set; }
    public double PositionalBonus { get; set; }
    /// <summary>The level-100 tooltip's potency ("a potency of 580"), 0 when it states none.</summary>
    public double TooltipPotency { get; set; }
    /// <summary>Heals, from the tooltip: the direct cure potency, and a regen's potency per tick and seconds (0: none).</summary>
    public double CurePotency { get; set; }
    public double RegenPotency { get; set; }
    public double RegenSeconds { get; set; }
    /// <summary>
    /// Charges by level from the traits that add them ("0": below the first trait). MaxCharges is the
    /// action's own (base) number; Onslaught is 2 there and 3 from Enhanced Onslaught (88).
    /// </summary>
    public Dictionary<int, int>? ChargesAt { get; set; }

    /// <summary>Recast by level from the traits that shorten it ("0": the action's own; Manafont 120, 100 from 84). Recast is level 100's.</summary>
    public Dictionary<int, double>? RecastAt { get; set; }

    public double RecastFor(int level) =>
        RecastAt is { Count: > 0 } t ? t[t.Keys.Where(k => k <= level).DefaultIfEmpty(t.Keys.Min()).Max()] : Recast;

    /// <summary>Charges at a level: the trait table when there is one, else null (use MaxCharges / the job file).</summary>
    public int? ChargesFor(int level) =>
        ChargesAt is { Count: > 0 } t ? t[t.Keys.Where(k => k <= level).DefaultIfEmpty(t.Keys.Min()).Max()] : null;
}

/// <summary>
/// A fight as the simulator sees it. Everything is in seconds from the pull. The dummy is an empty
/// timeline; a real fight comes from a Cactbot timeline (Mit Planner's converter) or a parse.
/// Profiles tuned against a timeline are keyed by Territory.
/// </summary>
public sealed class FightTimeline
{
    public string Name { get; set; } = "Striking dummy";
    public uint Territory { get; set; }
    public double Duration { get; set; } = 300;
    /// <summary>Target gone (untargetable / no damage): from, until.</summary>
    public List<double[]> Downtime { get; set; } = new();
    /// <summary>You can't reach the target in melee (mechanics): from, until. Ranged/rangedOk actions still land.</summary>
    public List<double[]> OutOfMelee { get; set; } = new();
    /// <summary>You're walking and can't start a hard cast: from, until.</summary>
    public List<double[]> Moving { get; set; } = new();
    /// <summary>Extra enemies in range: from, until, count (AoE math).</summary>
    public List<double[]> Adds { get; set; } = new();
    /// <summary>
    /// Every enemy, one by one: [from, dies] (seconds). The first one alive is your target; when it dies
    /// the next one alive is. Empty: your target for the whole fight plus Adds (each its own enemy).
    /// </summary>
    public List<double[]> Enemies { get; set; } = new();

    /// <summary>Enemies as [from, dies]: Enemies, or the target plus one per add.</summary>
    public List<double[]> EnemyList()
    {
        if (Enemies.Count > 0) return Enemies;
        var list = new List<double[]> { new[] { 0, Duration } };
        foreach (var a in Adds)
            for (var k = 0; k < (int)a[2]; k++) list.Add(new[] { a[0], a[1] });
        return list;
    }
    /// <summary>Party raid buffs (not yours): name, from, until, damage multiplier.</summary>
    public List<PartyBuff> PartyBuffs { get; set; } = new();
    /// <summary>Raid buffs every 120 s from this time (a typical party), when PartyBuffs is empty. 0 = none.</summary>
    public double StandardPartyBuffsFrom { get; set; }

    /// <summary>Your raid buff waits for the party's burst (what BurstHolds does live): from, until.</summary>
    public List<double[]> PartyHolds { get; set; } = new();

    public bool In(List<double[]> windows, double t) => windows.Any(w => w[0] <= t && t < w[1]);

    public static FightTimeline Load(string path) =>
        JsonConvert.DeserializeObject<FightTimeline>(File.ReadAllText(path)) ?? new FightTimeline();
}

public sealed class PartyBuff
{
    public string Name { get; set; } = "";
    public double From { get; set; }
    public double Until { get; set; }
    public double Mult { get; set; } = 1.05;
}

/// <summary>What a job should do on a fight, from its guide (The Balance): checked on every build.</summary>
public sealed class Expectations
{
    public string Job { get; set; } = "";
    public string Fight { get; set; } = "";
    public double Seconds { get; set; } = 300;
    public double GcdLength { get; set; } = 2.5;
    /// <summary>Level the job is bound at (level sync): actions, traits, potencies and openers for that level.</summary>
    public int Level { get; set; } = 100;
    /// <summary>
    /// A second, faster GCD for the striking dummy: the job must do more damage there than at GcdLength (0: GcdLength - 0.10).
    /// A sweep at 2.30-2.50 found jobs that lost damage as the GCD got faster; the checks ran at one GCD only.
    /// </summary>
    public double GcdLength2 { get; set; }
    /// <summary>Action -> [min, max] uses per minute.</summary>
    public Dictionary<string, double[]> PerMinute { get; set; } = new();
    /// <summary>Most seconds of GCD lost to clipping/holding over the fight.</summary>
    public double MaxLostGcdSeconds { get; set; } = 1.0;
    /// <summary>Every opener step usable in order at its level.</summary>
    public bool OpenerValid { get; set; } = true;
    /// <summary>Actions that must never go out back to back as GCDs (combo breaks): e.g. "Fang and Claw".</summary>
    public List<string> NeverTwiceInARow { get; set; } = new();
    /// <summary>Burst windows (xivanalysis-style): after each use of an action, these must go out within N seconds.</summary>
    public List<WindowRule> Windows { get; set; } = new();
    /// <summary>Never press Action while Status has at least AtLeast stacks (Armor Crush at 4+ Kazematoi; a melee GCD with Raiju Ready).</summary>
    public List<NeverWhenRule> NeverWhen { get; set; } = new();
    /// <summary>Action -> most seconds it may sit ready in total over the fight (Kunai's Bane on cooldown).</summary>
    public Dictionary<string, double> MaxHeldSeconds { get; set; } = new();
    /// <summary>Single-target DoTs: at least this many different enemies get one (spreading on packs). 0: no check.</summary>
    public int MinDotEnemies { get; set; }
    /// <summary>Single-target DoTs: at least this many presses on an enemy other than your target (your target is never switched).</summary>
    public int MinSpreads { get; set; }
    /// <summary>Single-target DoTs: at most this many presses on other enemies (-1: no check; 0: the job never spreads).</summary>
    public int MaxSpreads { get; set; } = -1;
    /// <summary>Single-target DoTs: never on an enemy with less than this many seconds to live. 0: no check.</summary>
    public double NoDotUnder { get; set; }
}

public sealed class WindowRule
{
    public string After { get; set; } = "";
    public double Seconds { get; set; } = 15;
    /// <summary>Action -> uses required inside each window.</summary>
    public Dictionary<string, int> Contains { get; set; } = new();
    /// <summary>Windows that may fall short (the last one cut off by the fight's end, an odd opener).</summary>
    public int Allowed { get; set; }
    /// <summary>Report only, don't fail: a guideline the optimizers don't agree on (EchoSim fits 1 Raiton in odd Ninja windows).</summary>
    public bool ReportOnly { get; set; }
}

public sealed class NeverWhenRule
{
    public string Action { get; set; } = "";
    public string Status { get; set; } = "";
    public int AtLeast { get; set; } = 1;
    /// <summary>Times it may happen before failing (a known, measured trade-off; still reported).</summary>
    public int Allowed { get; set; }
}

public static class Data
{
    /// <summary>The repository root (walks up until it finds the CombatPilot folder).</summary>
    public static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !Directory.Exists(Path.Combine(d.FullName, "CombatPilot", "Jobs"))) d = d.Parent;
        return d?.FullName ?? Directory.GetCurrentDirectory();
    }

    public static JobDef Job(string job) =>
        JsonConvert.DeserializeObject<JobDef>(File.ReadAllText(Path.Combine(Root(), "CombatPilot", "Jobs", job + ".json")))!;

    public static Dictionary<string, ActionData> Actions(string job)
    {
        var all = JObject.Parse(File.ReadAllText(Path.Combine(Root(), "CombatPilot.Sim", "actions.json")));
        return all[job]?["actions"]?.ToObject<Dictionary<string, ActionData>>() ?? new();
    }

    /// <summary>Bind a job file to the data snapshot at a level, the way the plugin binds to the game.</summary>
    public static JobBinding Bind(JobDef def, int level, out List<string> problems)
    {
        problems = new();
        def = def.At(level);
        var data = Actions(def.Job);
        var bound = new List<BoundAction>();
        foreach (var a in def.Actions)
        {
            if (!data.TryGetValue(a.Name, out var row)) { problems.Add($"{a.Name}: not in the game data"); continue; }
            if (row.Level > level) continue;
            if (a.UpgradedTo != null && data.TryGetValue(a.UpgradedTo, out var up) && up.Level <= level) continue;
            var pressId = a.Press != null && data.TryGetValue(a.Press, out var p) ? p.Id : row.Id;
            var isGcd = row.CdGroup == 58 || row.CdGroup2 == 58 || a.Sequence != null;
            var b = new BoundAction
            {
                Def = a,
                Id = row.Id,
                PressId = pressId,
                Level = row.Level,
                IsGcd = isGcd,
                CooldownGroup = row.CdGroup == 58 || a.UsesCharge != null ? -1 : row.CdGroup,
                CanTargetParty = row.CanTargetParty,
                Potency = a.Potency * Math.Max(1, a.Hits) * a.PetMult,
                Recast = row.CdGroup == 58 ? row.Recast : 0,
                ComboPotency = a.ComboPotency,
                MpCost = a.MpCost ?? row.MpCost,
                Falloff = a.Falloff > 0 ? a.Falloff : row.Falloff,
            };
            // Same shape rules as the plugin (JobBinding.Game.cs ReadShape).
            b.Radius = row.EffectRange;
            b.Width = row.XAxis;
            b.Shape = row.CastType switch
            {
                2 or 5 => row.Range == 0 ? Shape.CircleSelf : Shape.CircleTarget,
                3 or 13 => Shape.Cone,
                4 or 12 => Shape.Line,
                _ => Shape.Single,
            };
            if (row.EffectRange == 0 && b.Shape != Shape.Single) b.Shape = Shape.Single;
            if (a.Aoe != null)
                b.Shape = a.Aoe switch { "self" => Shape.CircleSelf, "target" => Shape.CircleTarget, "cone" => Shape.Cone, "line" => Shape.Line, _ => Shape.Single };
            if (a.Radius > 0) b.Radius = a.Radius;
            foreach (var also in a.PressAlso)
                if (data.TryGetValue(also, out var ar)) b.PressAlsoIds.Add(ar.Id);
            LevelPotency.Apply(b, level);
            bound.Add(b);
        }
        return new JobBinding(def, def.Job, level, bound);
    }
}
