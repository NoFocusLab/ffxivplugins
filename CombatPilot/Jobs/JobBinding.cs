using System.Linq;
using System;
using System.Collections.Generic;

namespace CombatPilot.Jobs;

public enum Shape { Single, CircleSelf, CircleTarget, Cone, Line }

/// <summary>One job-file action matched to the game: ids, timing and potency.</summary>
public sealed class BoundAction
{
    public required ActionDef Def { get; init; }
    public uint Id { get; init; }
    public uint PressId { get; init; }
    /// <summary>Other buttons this action can appear on.</summary>
    public List<uint> PressAlsoIds { get; } = new();
    public int Level { get; init; }
    public bool IsGcd { get; init; }
    /// <summary>Recast group (cooldowns shared between actions, e.g. Upheaval/Orogeny); -1 = none of its own.</summary>
    public int CooldownGroup { get; init; }
    public uint Icon { get; init; }
    public double Potency { get; set; }
    /// <summary>The game's recast when it isn't the usual 2.5 s GCD (Emerald Rite 1.5, Slipstream 3.5); 0 otherwise.</summary>
    public double Recast { get; set; }

    /// <summary>
    /// Seconds this GCD takes at your current GCD. A fixed gcdTime (mudras) stands; a longer or
    /// shorter recast scales with spell/skill speed like the GCD does (EchoSim at 2.34: Emerald Rite
    /// 1.40, Ruby Rite 2.81, Slipstream 3.27).
    /// </summary>
    public double GcdTimeAt(double gcd) =>
        Def.GcdTime > 0 ? Def.GcdTime : Def.GcdRecast > 0 ? Def.GcdRecast * gcd / 2.5 : Recast > 0 && Math.Abs(Recast - 2.5) > 0.01 ? Recast * gcd / 2.5 : gcd;
    public double ComboPotency { get; set; }
    /// <summary>Damage over time per tick at your level, by status (default: the job file's).</summary>
    public Dictionary<string, double> DotPotency { get; } = new();
    public double DotPotencyOf(DotDef d) => DotPotency.TryGetValue(d.Status, out var v) ? v : d.Potency;
    /// <summary>Potency was set below the job file's level-100 number (boosts that only change the cast keep it).</summary>
    public bool LevelScaled { get; set; }
    /// <summary>"game" when read from the tooltip, "data" when from the job file, "trait" from the trait table at your level.</summary>
    public string PotencySource { get; set; } = "data";
    public double? TooltipPotency { get; set; }
    // ---- area of effect (from game data: CastType, EffectRange, XAxisModifier; the job file can override)
    public Shape Shape { get; set; } = Shape.Single;
    public double Radius { get; set; }
    public double Width { get; set; }
    public double Angle { get; set; } = 90;
    public double Falloff { get; set; }
    public bool IsAoe => Shape != Shape.Single;
    /// <summary>Heals: the direct cure potency at your level, from the tooltip (0: none); the heal planner's size estimate.</summary>
    public double CurePotency { get; set; }

    /// <summary>The game lets you aim it at a party member (with MovesToTarget: a "move to ally" dash).</summary>
    public bool CanTargetParty { get; init; }
    /// <summary>The game aims it at an enemy (Summon Solar Bahamut has no potency of its own but still needs the target).</summary>
    public bool TargetsEnemy { get; init; }
    /// <summary>An inventory item (potion), used with the item's id (HQ: id + 1,000,000).</summary>
    public bool IsItem { get; init; }
    /// <summary>MP cost (job file override, else the game's).</summary>
    public int MpCost { get; set; }
    public string Name => Def.Name;
}

/// <summary>
/// A job file bound to action data for one level: the game's (JobBinding.Game.cs, in the plugin) or a
/// snapshot of it (the offline simulator). Rebuilt on job or level change.
/// </summary>
public sealed partial class JobBinding
{
    public JobDef Def { get; }
    public string Abbreviation { get; }
    public int Level { get; }
    public List<BoundAction> Actions { get; } = new();
    public Dictionary<string, BoundAction> ByName { get; } = new();
    /// <summary>MP a raise costs on this job (0: no raise). Kept in reserve when the job's toggle says so.</summary>
    public int RaiseMpCost { get; private set; }
    public string RaiseName { get; private set; } = "";
    /// <summary>The raise's action id, and Vercure's (Red Mage's hard cast for Dualcast); 0: none.</summary>
    public uint RaiseId { get; private set; }
    public uint VercureId { get; private set; }
    /// <summary>Job-file names that didn't match any action.</summary>
    public List<string> Unresolved { get; } = new();

    /// <summary>Simulator: a binding from actions already built (from an action-data snapshot).</summary>
    public JobBinding(JobDef def, string abbreviation, int level, IEnumerable<BoundAction> actions)
    {
        Def = def;
        Abbreviation = abbreviation;
        Level = level;
        foreach (var a in actions) { Actions.Add(a); ByName[a.Name] = a; }
        AliasUpgrades();
    }

    /// <summary>
    /// Below the level an action is learned, names that refer to it (reducesRecast, comboFrom of other
    /// actions, burst lists...) resolve to the older version that's bound instead: Blazing Shot's
    /// "Double Check" means Gauss Round at level 80, Clean Shot follows "Heated Slug Shot" = Slug Shot.
    /// Only names that aren't bound themselves are aliased.
    /// </summary>
    private void AliasUpgrades()
    {
        var defs = Def.Actions.GroupBy(a => a.Name).ToDictionary(g => g.Key, g => g.First());
        foreach (var b in Actions.ToList())
        {
            var next = b.Def.UpgradedTo;
            var guard = 0;
            while (next != null && guard++ < 10)
            {
                if (!ByName.ContainsKey(next)) ByName[next] = b;
                next = defs.TryGetValue(next, out var d) ? d.UpgradedTo : null;
            }
        }
        // And the other way: above the level an action is upgraded, its old name means the upgrade (the
        // game swaps the button): an opener written for 90 that says Requiescat presses Imperator at 96,
        // Spirits Within is Expiacion from 86, Edge of Darkness is Edge of Shadow from 74.
        foreach (var d in Def.Actions)
        {
            if (ByName.ContainsKey(d.Name) || d.UpgradedTo == null) continue;
            var next = d.UpgradedTo;
            var guard = 0;
            while (next != null && guard++ < 10 && !ByName.ContainsKey(next))
                next = defs.TryGetValue(next, out var nd) ? nd.UpgradedTo : null;
            if (next != null && ByName.TryGetValue(next, out var up) && up.Name == next) ByName[d.Name] = up;
        }
        // Damage over time applied by other actions (Iron Jaws refreshing both bites) ticks for the
        // level potency of the action that owns it.
        var owned = Actions.SelectMany(b => b.DotPotency).GroupBy(kv => kv.Key).ToDictionary(g => g.Key, g => g.First().Value);
        foreach (var b in Actions)
            foreach (var dot in b.Def.Dots)
                if (owned.TryGetValue(dot.Status, out var v)) b.DotPotency[dot.Status] = v;
    }
}

/// <summary>
/// Potencies at your level from the job file's tables (PotencyAt / ComboPotencyAt / DotPotencyAt), which
/// start at the action's own level. At or above the last entry the job file's own number stands.
/// A combo potency without a table moves with the potency (the same difference).
/// </summary>
public static class LevelPotency
{
    public static double? At(IReadOnlyDictionary<int, double> table, double level100, int level)
    {
        if (table.Count == 0 || level >= table.Keys.Max()) return null;
        var below = table.Keys.Where(k => k <= level).ToList();
        var v = below.Count > 0 ? table[below.Max()] : table[table.Keys.Min()];
        return Math.Abs(v - level100) < 0.01 ? null : v;
    }

    /// <summary>Apply the tables to a bound action (potency already set from the job file or tooltip).</summary>
    public static void Apply(BoundAction b, int level)
    {
        var d = b.Def;
        if (At(d.PotencyAt, d.Potency, level) is { } p)
        {
            var mult = Math.Max(1, d.Hits) * d.PetMult;
            if (d.ComboPotency > 0 && d.ComboPotencyAt.Count == 0) b.ComboPotency = Math.Max(p, d.ComboPotency - (d.Potency - p));
            b.Potency = p * mult;
            b.PotencySource = "trait";
            b.LevelScaled = true;
        }
        if (At(d.ComboPotencyAt, d.ComboPotency, level) is { } cp)
        {
            b.ComboPotency = cp;
            b.LevelScaled = true;
        }
        if (d.Dot != null && At(d.DotPotencyAt, d.Dot.Potency, level) is { } dp)
            b.DotPotency[d.Dot.Status] = dp;
    }
}
