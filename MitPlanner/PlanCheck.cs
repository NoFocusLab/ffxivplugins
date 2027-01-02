using System;
using System.Collections.Generic;
using System.Linq;

namespace MitPlanner;

/// <summary>A planned use that can't happen because the cooldown won't be back yet.</summary>
public sealed record PlanConflict(
    PlanEntry Entry,
    float PlannedAt,      // estimated fight time the plan wants it pressed
    float ReadyAt,        // when it's actually available again
    TimelineEvent? BlockedBy,   // the earlier planned use that's still on cooldown
    float RecastSeconds,
    int MaxCharges,
    string? Gauge = null);        // out of this healing gauge (Aetherflow, ...) rather than on cooldown

/// <summary>
/// QC for a plan: walks each cooldown's planned uses in fight order and simulates its recharge
/// (including charges, which recharge one at a time) to find uses that come too soon.
/// Healing gauges (Aetherflow, Addersgall, Lilies) are counted the same way across every action that spends them.
/// Uses estimated fight time, so checks across a phase change are estimates too.
/// </summary>
public static partial class PlanCheck
{
    public static Dictionary<Guid, PlanConflict> Run(Timeline timeline, IEnumerable<PlanEntry> plan, IReadOnlyList<CatalogEntry> catalog, IPlanEnv env,
        bool keepReserve = false)
    {
        var conflicts = new Dictionary<Guid, PlanConflict>();
        plan = plan as IReadOnlyCollection<PlanEntry> ?? plan.ToList();

        foreach (var byAction in plan.GroupBy(p => TankMits.RecastKey(p.ActionId)))
        {
            var ability = catalog.FirstOrDefault(c => TankMits.RecastKey(c.ActionId) == byAction.Key);
            if (ability == null || ability.RecastSeconds <= 0) continue;

            int maxCharges = Math.Max(1, env.MaxCharges(ability.ActionId));
            var recast = ability.RecastSeconds; // per charge for charge abilities

            // Several entries for the same cooldown on the same mechanic are alternatives
            // (e.g. OT: "Short on me if targeted" / "send Short to the MT if not", also Bloodwhetting / Nascent Flash): only one
            // can fire, so they count as a single use.
            var groups = byAction.GroupBy(p => p.EventKey).ToDictionary(g => g.First().Id, g => g.ToList());
            var uses = byAction
                .GroupBy(p => p.EventKey)
                .Select(g => g.First())
                .Select(p => (Entry: p, Event: timeline.Find(p.EventKey)))
                .Where(u => u.Event != null)
                .Select(u => (u.Entry, Event: u.Event!, At: u.Event!.FightTime - env.PressBefore(u.Entry)))
                .OrderBy(u => u.At)
                .ToList();

            // Charges start full at the pull; one charge recharges at a time.
            var charges = maxCharges;
            var rechargeStart = 0f;
            TimelineEvent? lastUse = null;

            foreach (var use in uses)
            {
                var t = use.At;
                Advance(ref charges, ref rechargeStart, maxCharges, recast, t);

                if (charges == 0)
                {
                    var readyAt = rechargeStart + recast;
                    foreach (var alt in groups[use.Entry.Id])
                        conflicts[alt.Id] = new PlanConflict(alt, t, readyAt, lastUse, recast, maxCharges);
                    // Assume it gets pressed as soon as it's back, so later checks stay realistic.
                    t = readyAt;
                    Advance(ref charges, ref rechargeStart, maxCharges, recast, t);
                }

                if (charges == maxCharges) rechargeStart = t;
                charges--;
                lastUse = use.Event;
            }
        }

        foreach (var spend in plan.Where(p => HealerKits.Gauge(p.ActionId) != null && catalog.Any(c => c.ActionId == p.ActionId))
                     .GroupBy(p => HealerKits.Gauge(p.ActionId)!))
            CheckGauge(timeline, spend.Key, spend, env, keepReserve ? spend.Key.Reserve : 0, conflicts);

        CheckOath(timeline, plan.Where(p => TankMits.SpendsOath(p.ActionId) && catalog.Any(c => c.ActionId == p.ActionId)), env, conflicts);
        return conflicts;
    }

    /// <summary>Estimated Paladin Oath: 5 per auto-attack, conservatively one per 2.5s of known uptime.
    /// Starts at zero; known untargetable spans generate none. Alternatives on the same event spend once.
    /// No guarantee for actual weapon delay, missed auto-attacks, unsynced timelines or death.</summary>
    private static void CheckOath(Timeline timeline, IEnumerable<PlanEntry> plan, IPlanEnv env, Dictionary<Guid, PlanConflict> conflicts)
    {
        var groups = plan.GroupBy(e => e.EventKey).SelectMany(g =>
        {
            var entries = g.ToList();
            var alternatives = entries.Where(e => e.Condition is TargetCondition.IfTargeted or TargetCondition.IfNotTargeted).ToList();
            var result = entries.Except(alternatives).Select(e => new List<PlanEntry> { e }).ToList();
            // OT's mutually exclusive self/other alternatives spend once. Other simultaneous entries spend separately.
            var self = alternatives.Where(e => e.Condition == TargetCondition.IfTargeted).ToList();
            var other = alternatives.Where(e => e.Condition == TargetCondition.IfNotTargeted).ToList();
            for (var i = 0; i < Math.Max(self.Count, other.Count); i++) result.Add(self.Skip(i).Take(1).Concat(other.Skip(i).Take(1)).ToList());
            return result;
        }).Select(es => (Entries: es, Event: timeline.Find(es[0].EventKey)))
          .Where(u => u.Event != null).Select(u => (u.Entries, Event: u.Event!, At: u.Event!.FightTime - u.Entries.Max(env.PressBefore)))
          .OrderBy(u => u.At).ToList();
        if (groups.Count == 0) return;
        var downtime = new List<(float From, float To)>();
        float? from = null;
        foreach (var e in timeline.Events.OrderBy(e => e.FightTime))
            if (e.Label == "--untargetable--") from ??= e.FightTime;
            else if (e.Label == "--targetable--" && from is { } start) { downtime.Add((start, e.FightTime)); from = null; }
        if (from is { } remaining) downtime.Add((remaining, Math.Max(remaining, groups.Max(g => g.At))));
        float Uptime(float at) => Math.Max(0, at - downtime.Sum(d => Math.Max(0, Math.Min(at, d.To) - Math.Max(0, d.From))));
        float AtUptime(float active) { var at = active; foreach (var d in downtime) if (d.From < at) at += Math.Max(0, d.To - Math.Max(0, d.From)); return at; }
        const float swing = 2.5f;
        var oath = 0;
        var lastTick = 0;
        TimelineEvent? last = null;
        foreach (var use in groups)
        {
            var tick = (int)Math.Floor(Uptime(use.At) / swing);
            oath = Math.Min(100, oath + 5 * Math.Max(0, tick - lastTick));
            lastTick = tick;
            if (oath < TankMits.OathCost)
            {
                var readyAt = AtUptime((tick + (TankMits.OathCost - oath + 4) / 5) * swing);
                foreach (var e in use.Entries) conflicts.TryAdd(e.Id, new PlanConflict(e, use.At, readyAt, last, 25, 2, "Oath (estimate)"));
                continue;
            }
            oath -= TankMits.OathCost;
            last = use.Event;
        }
    }

    /// <summary>Walks one gauge's planned spends in fight order. <paramref name="reserve"/>: stacks that must be left after each.</summary>
    private static void CheckGauge(Timeline timeline, HealerGauge gauge, IEnumerable<PlanEntry> plan, IPlanEnv env, int reserve,
        Dictionary<Guid, PlanConflict> conflicts)
    {
        var uses = plan.GroupBy(p => (p.EventKey, p.ActionId)).Select(g => g.First())
            .Select(p => (Entry: p, Event: timeline.Find(p.EventKey)))
            .Where(u => u.Event != null)
            .Select(u => (u.Entry, Event: u.Event!, At: u.Event!.FightTime - env.PressBefore(u.Entry)))
            .OrderBy(u => u.At).ToList();
        var stacks = gauge.Start;
        var next = gauge.Every; // when the next stack (or the refill) comes
        TimelineEvent? last = null;
        foreach (var use in uses)
        {
            while (next <= use.At + 0.001f)
            {
                stacks = gauge.RefillAll ? gauge.Max : Math.Min(gauge.Max, stacks + 1);
                next += gauge.Every;
            }
            if (stacks <= reserve)
            {
                conflicts.TryAdd(use.Entry.Id, new PlanConflict(use.Entry, use.At, next, last, gauge.Every, gauge.Max, gauge.Name));
                continue; // it doesn't go out, so it spends nothing
            }
            // A full gauge isn't filling: its timer starts with this spend.
            if (stacks == gauge.Max && !gauge.RefillAll) next = use.At + gauge.Every;
            stacks--;
            last = use.Event;
        }
    }

    private static void Advance(ref int charges, ref float rechargeStart, int max, float recast, float t)
    {
        while (charges < max && rechargeStart + recast <= t + 0.001f)
        {
            charges++;
            rechargeStart += recast;
        }
    }
}
