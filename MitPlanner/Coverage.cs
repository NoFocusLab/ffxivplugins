using System.Collections.Generic;
using System.Linq;

namespace MitPlanner;

/// <summary>How one hit is covered by the tanks' plans.</summary>
/// <param name="Tank">0 = MT, 1 = OT (the tank that takes this hit); -1 for raid-wides.</param>
/// <param name="Mits">Names of what's active at the hit.</param>
/// <param name="Covered">Buster: a heavy mit (Big or Rampart) is up. Raid-wide: Reprisal and a party mit are both up.</param>
/// <param name="Missed">Not covered although the missing cooldown could have been planned without breaking anything.</param>
public sealed record CoverageRow(TimelineEvent Event, MechanicType Type, int Tank, List<string> Mits, bool Covered, string? Missed);

/// <summary>
/// Offline coverage check for a tank pair's plans (MitPlanner.Check, CI). Assumes a plain tank buster
/// hits the MT ([Assumption]: swaps are decided live by "If I'm targeted"), a shared buster both tanks.
/// A mit counts when it fires for that tank (its condition), is pressed before the hit and still up at
/// it; one-shot barriers count only for the mechanic they were planned for.
/// </summary>
public static class Coverage
{
    public static List<CoverageRow> Analyze(PlanContext ctx, FightDefinition fight, Timeline timeline, TankKit kit,
        List<PlanEntry>[] plans, IReadOnlyList<CatalogEntry> catalog)
    {
        var rows = new List<CoverageRow>();
        string Name(uint id) => catalog.FirstOrDefault(c => c.ActionId == id)?.Name ?? id.ToString();

        var busters = PlanGenerator.FirstPass(ctx, timeline, MechanicType.TankBuster)
            .Concat(PlanGenerator.FirstPass(ctx, timeline, MechanicType.SharedTankBuster))
            .OrderBy(e => e.FightTime).ToList();
        foreach (var ev in busters)
        {
            var type = ctx.TagFor(ev.Label);
            var hit = type == MechanicType.SharedTankBuster ? new[] { 0, 1 } : new[] { 0 };
            foreach (var h in hit)
            {
                var active = Active(ctx, timeline, plans, ev, h, hit).ToList();
                var heavy = active.Any(a => a.ActionId == kit.Big || a.ActionId == kit.Rampart);
                string? missed = null;
                if (!heavy)
                {
                    var self = type == MechanicType.SharedTankBuster ? TargetCondition.Always : TargetCondition.IfTargeted;
                    // The OT's heavy mits planned "if targeted" on plain busters (normally the MT's) are only a
                    // reserve for swaps: a shared buster, which certainly hits the OT, comes first.
                    var basis = h == 0 ? plans[h] : plans[h].Where(e => !(e.Condition == TargetCondition.IfTargeted &&
                        (e.ActionId == kit.Big || e.ActionId == kit.Rampart) &&
                        timeline.Events.FirstOrDefault(x => x.Key == e.EventKey) is { } src && ctx.TagFor(src.Label) == MechanicType.TankBuster)).ToList();
                    foreach (var id in new[] { kit.Big, kit.Rampart })
                        if (catalog.Any(c => c.ActionId == id) && Fits(ctx, timeline, basis, catalog, ev, id, 3.25f, self))
                        { missed = Name(id); break; }
                }
                rows.Add(new CoverageRow(ev, type, h, active.Select(a => Name(a.ActionId)).Distinct().ToList(), heavy, missed));
            }
        }

        var raidwides = PlanGenerator.FirstPass(ctx, timeline, MechanicType.Raidwide)
            .Concat(fight.Category.Contains("Raid") || fight.Category.Contains("Ultimate")
                ? PlanGenerator.FirstPass(ctx, timeline, MechanicType.Stack) : Enumerable.Empty<TimelineEvent>())
            .OrderBy(e => e.FightTime).ToList();
        foreach (var ev in raidwides)
        {
            var active = Active(ctx, timeline, plans, ev, 0, new[] { 0, 1 }).Concat(Active(ctx, timeline, plans, ev, 1, new[] { 0, 1 }))
                .Distinct().ToList();
            var rep = active.Any(a => a.ActionId == TankKits.ReprisalId);
            var party = active.Any(a => a.ActionId == kit.PartyMit);
            string? missed = null;
            if (!rep && catalog.Any(c => c.ActionId == TankKits.ReprisalId) &&
                (Fits(ctx, timeline, plans[0], catalog, ev, TankKits.ReprisalId, 5f, TargetCondition.Always) ||
                 Fits(ctx, timeline, plans[1], catalog, ev, TankKits.ReprisalId, 5f, TargetCondition.Always)))
                missed = "Reprisal";
            else if (!party && catalog.Any(c => c.ActionId == kit.PartyMit) &&
                (Fits(ctx, timeline, plans[0], catalog, ev, kit.PartyMit, 3.75f, TargetCondition.Always) ||
                 Fits(ctx, timeline, plans[1], catalog, ev, kit.PartyMit, 3.75f, TargetCondition.Always)))
                missed = Name(kit.PartyMit);
            rows.Add(new CoverageRow(ev, ctx.TagFor(ev.Label), -1, active.Select(a => Name(a.ActionId)).Distinct().ToList(), rep && party, missed));
        }
        return rows;
    }

    /// <summary>Plan entries (of either tank) that are up on tank <paramref name="h"/> when <paramref name="ev"/> lands.</summary>
    private static IEnumerable<PlanEntry> Active(PlanContext ctx, Timeline timeline, List<PlanEntry>[] plans, TimelineEvent ev, int h, int[] hitTanks)
    {
        for (var owner = 0; owner < 2; owner++)
        {
            foreach (var e in plans[owner])
            {
                var src = timeline.Events.FirstOrDefault(x => x.Key == e.EventKey);
                if (src == null) continue;
                // Does it fire? Conditions are about the mechanic it was planned for.
                var srcType = ctx.TagFor(src.Label);
                var srcHit = srcType == MechanicType.SharedTankBuster || !srcType.IsBuster() ? new[] { 0, 1 } : new[] { 0 };
                var ownerHit = srcHit.Contains(owner);
                var fires = e.Condition switch
                {
                    TargetCondition.Always => true,
                    TargetCondition.IfTargeted => ownerHit,
                    TargetCondition.IfNotTargeted => !ownerHit,
                    _ => true,
                };
                if (!fires) continue;
                // On whom: sent mits go to the targeted tank, party-wide ones to everyone, the rest on the owner.
                var onH = e.SendToTarget ? owner != h
                    : e.ActionId == TankKits.ReprisalId || IsPartyMit(e.ActionId) || owner == h;
                if (!onH) continue;
                var info = TankMits.For(e.ActionId, ctx.Level);
                if (info == null) continue;
                var at = src.FightTime - ctx.Env.PressBefore(e);
                if (at > ev.FightTime || at + info.Duration < ev.FightTime) continue;
                if (!info.Lasting && e.EventKey != ev.Key) continue;
                // Shake It Off pressed since takes the Warrior's own mits off.
                if (TankMits.ShakenOff(e.ActionId) && plans[owner].Any(x => x.ActionId == TankMits.ShakeItOff &&
                        timeline.Events.FirstOrDefault(y => y.Key == x.EventKey) is { } raid &&
                        raid.FightTime - ctx.Env.PressBefore(x) is var shaken && shaken >= at && shaken < ev.FightTime)) continue;
                yield return e;
            }
        }
    }

    private static bool IsPartyMit(uint id) => id is 3540 or 7388 or 16471 or 16160;

    /// <summary>
    /// A DPS plan's raid-wides: which of the job's party mits are up at each, and one that's missing although
    /// it could have been planned without breaking anything (Missed). Covered = every kit action that's
    /// available at this level is up.
    /// </summary>
    public static List<CoverageRow> AnalyzeDps(PlanContext ctx, FightDefinition fight, Timeline timeline, DpsKit kit,
        List<PlanEntry> plan, IReadOnlyList<CatalogEntry> catalog)
    {
        var rows = new List<CoverageRow>();
        var tools = kit.Raidwide.Where(id => catalog.Any(c => c.ActionId == id)).ToList();
        var raidwides = PlanGenerator.FirstPass(ctx, timeline, MechanicType.Raidwide)
            .Concat(fight.Category.Contains("Raid") || fight.Category.Contains("Ultimate")
                ? PlanGenerator.FirstPass(ctx, timeline, MechanicType.Stack) : Enumerable.Empty<TimelineEvent>())
            .OrderBy(e => e.FightTime).ToList();
        foreach (var ev in raidwides)
        {
            var up = new List<string>();
            string? missed = null;
            for (var k = 0; k < tools.Count; k++)
            {
                var id = tools[k];
                var name = catalog.First(c => c.ActionId == id).Name;
                var info = DpsKits.Info(id, ctx.Level);
                var active = info != null && plan.Any(e =>
                {
                    if (e.ActionId != id) return false;
                    var src = timeline.Events.FirstOrDefault(x => x.Key == e.EventKey);
                    if (src == null) return false;
                    var at = src.FightTime - ctx.Env.PressBefore(e);
                    return at <= ev.FightTime && at + info.Duration >= ev.FightTime && (info.Lasting || e.EventKey == ev.Key);
                });
                if (active) { up.Add(name); continue; }
                if (missed == null && Fits(ctx, timeline, plan, catalog, ev, id, 4f - k * 1.25f, TargetCondition.Always)) missed = name;
            }
            rows.Add(new CoverageRow(ev, ctx.TagFor(ev.Label), -1, up, up.Count == tools.Count, missed));
        }
        return rows;
    }

    private static bool Fits(PlanContext ctx, Timeline timeline, List<PlanEntry> plan, IReadOnlyList<CatalogEntry> catalog,
        TimelineEvent ev, uint actionId, float lead, TargetCondition condition)
    {
        var trial = new List<PlanEntry>(plan)
        {
            new() { EventKey = ev.Key, ActionId = actionId, LeadSeconds = lead, Condition = condition },
        };
        return PlanCheck.Run(timeline, trial, catalog, ctx.Env).Count == 0;
    }
}
