using System;
using System.Collections.Generic;
using System.Linq;
using CombatPilot.Jobs;

namespace CombatPilot.Engine;

/// <summary>A party raid buff: who brings it, how long it lasts, how often, and what it's worth.</summary>
public sealed record RaidBuff(string Name, string Job, double Duration, double Cooldown, double Mult, bool OnTarget);

/// <summary>The party raid buffs, and what your own costs the party for every second it goes out late.</summary>
public static class RaidBuffs
{
    /// <summary>
    /// [Estimate] Durations/cooldowns are Dawntrail values; multipliers are flat averages (crit and
    /// direct-hit rate buffs converted to their average damage gain).
    /// </summary>
    public static readonly RaidBuff[] Table =
    {
        new("Battle Litany", "DRG", 20, 120, 1.04, false),
        new("Brotherhood", "MNK", 20, 120, 1.05, false),
        new("Arcane Circle", "RPR", 20, 120, 1.03, false),
        new("Embolden", "RDM", 20, 120, 1.05, false),
        new("Technical Finish", "DNC", 20, 120, 1.05, false),
        new("Searing Light", "SMN", 20, 120, 1.05, false),
        new("Starry Muse", "PCT", 20, 120, 1.05, false),
        new("Radiant Finale", "BRD", 20, 110, 1.04, false),
        new("Battle Voice", "BRD", 20, 120, 1.05, false),
        new("Divination", "AST", 20, 120, 1.06, false),
        new("Chain Stratagem", "SCH", 20, 120, 1.04, true),
        new("Dokumori", "NIN", 20, 120, 1.05, true),
    };

    public static readonly Dictionary<string, RaidBuff> ByName = Table.ToDictionary(b => b.Name);

    /// <summary>[Estimate] how much more of its damage a party does per second inside its 2-minute burst than outside (1 = its average).</summary>
    private const double BurstExcess = 1.3;
    /// <summary>[Estimate] a second lost isn't won back: every later use slips with it. Bursts it still costs, for a fight of 8-10 minutes.</summary>
    private const double LaterBursts = 2.5;

    /// <summary>[Estimate] Devilment on your dance partner (+20% critical and direct hit rate), one DPS job's damage.</summary>
    private const double DevilmentMult = 1.14;

    /// <summary>[Estimate] a job's damage next to a DPS job's.</summary>
    public static double Weight(string job) => job switch
    {
        "PLD" or "WAR" or "DRK" or "GNB" => 0.68,
        "WHM" or "SCH" or "AST" or "SGE" => 0.55,
        "DNC" or "BRD" or "MCH" => 0.85,
        _ => 1,
    };

    /// <summary>The rest of a full party for this job, for the simulator.</summary>
    public static double FullPartyWithout(string job) => 3.85 + 2 * 0.68 + 2 * 0.55 - Weight(job);

    /// <summary>
    /// Your raid buffs' presses, and what a second of each sitting ready costs the party, in your own potency.
    /// others: the summed Weight of everyone else in the party (0: alone, nothing to lose).
    /// </summary>
    public static Dictionary<string, double> LateCosts(JobBinding job, double others)
    {
        var res = new Dictionary<string, double>();
        if (others <= 0) return res;
        double Cost(double mult, double who) =>
            (mult - 1) * BurstExcess * LaterBursts * who / Weight(job.Def.Job) * job.Def.PotencyPerSecondFor(job.Level);
        foreach (var a in job.Actions)
        {
            if (a.Name == "Devilment") res[a.Name] = Cost(DevilmentMult, 1);
            foreach (var gr in a.Def.Grants)
                if (gr.Status != null && gr.MinLevel <= job.Level && ByName.TryGetValue(gr.Status, out var b))
                    res[a.Name] = Cost(b.Mult, others);
        }
        return res;
    }
}
