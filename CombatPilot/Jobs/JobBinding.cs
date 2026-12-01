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
    /// <summary>"game" when read from the tooltip, "data" when from the job file.</summary>
    public string PotencySource { get; set; } = "data";
    public double? TooltipPotency { get; set; }
    // ---- area of effect (from game data: CastType, EffectRange, XAxisModifier; the job file can override)
    public Shape Shape { get; set; } = Shape.Single;
    public double Radius { get; set; }
    public double Width { get; set; }
    public double Angle { get; set; } = 90;
    public double Falloff { get; set; }
    public bool IsAoe => Shape != Shape.Single;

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
    }
}
