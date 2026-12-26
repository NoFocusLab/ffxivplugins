using System;
using System.Collections.Generic;
using System.Linq;

namespace MitPlanner;

/// <summary>How a healer plan covers one hit. For a buster, layers are tank shields; for the rest, party mits, shields and regens.</summary>
public sealed record HealerRow(TimelineEvent Event, float Size, bool Buster, int Layers, int Wanted, List<string> Up, List<string> Heals);

public sealed record HealerReport(List<HealerRow> Rows, List<string> Problems, int Bursts, int BurstsHealed, int GcdPresses);

/// <summary>
/// Offline check of a healer plan (MitPlanner.Check, CI), besides the cooldown and gauge check: every press has what must go
/// first, heals go out after their hit and mits before it, GCDs don't collide, and no hit was left short of a layer, a tank
/// shield or a heal that still fitted.
/// </summary>
public static class HealerCoverage
{
    public static HealerReport Analyze(PlanContext ctx, FightDefinition fight, Timeline timeline, HealerKit kit, List<PlanEntry> plan,
        IReadOnlyList<CatalogEntry> catalog)
    {
        var rows = new List<HealerRow>();
        var problems = new List<string>();
        string Name(uint id) => catalog.FirstOrDefault(c => c.ActionId == id)?.Name ?? $"#{id}";
        // Trials go on a copy: what still fits must not change the plan.
        PlanGenerator.HealerDraft Draft() => new(ctx, timeline, kit, catalog, new List<PlanEntry>(plan));
        var draft = Draft();
        var party = PlanGenerator.HealerPartyHits(ctx, fight, timeline);

        foreach (var e in plan)
        {
            var name = Name(e.ActionId);
            if (draft.Event(e) is not { } ev) { problems.Add($"{name} is planned for {e.EventKey}, which isn't in the timeline"); continue; }
            var at = draft.DoneAt(e);
            var pressed = ev.FightTime - ctx.Env.PressBefore(e);
            if (catalog.All(c => c.ActionId != e.ActionId)) problems.Add($"{name} on {e.EventKey} isn't available at level {ctx.Level}");
            var tool = kit.ById(e.ActionId);
            if (tool == null)
            {
                if (!kit.Tools.Any(t => t.Parent == e.ActionId && plan.Any(x => x.ActionId == t.Id && draft.DoneAt(x) > at && draft.DoneAt(x) <= at + t.ParentSeconds)))
                    problems.Add($"{name} on {e.EventKey} is planned without the ability it's for");
                continue;
            }
            var heal = tool.Use is HealerUse.PartyHeal or HealerUse.TankHeal;
            if (heal && at <= ev.FightTime) problems.Add($"{name} on {e.EventKey} heals before the hit");
            if (!heal && !tool.Regen && at > ev.FightTime) problems.Add($"{name} on {e.EventKey} comes after the hit");
            if (!heal && at <= ev.FightTime && !draft.Covers(e, tool, ev)) problems.Add($"{name} on {e.EventKey} has run out by the hit");
            if (e.ActionId != HealerKits.EarthlyStar && pressed > at + 0.01f) problems.Add($"{name} on {e.EventKey} is pressed after it should be done");
            if (tool.Parent != 0 && !plan.Any(p => p.ActionId == tool.Parent && draft.DoneAt(p) < at && draft.DoneAt(p) + tool.ParentSeconds >= at))
                problems.Add($"{name} on {e.EventKey} without {Name(tool.Parent)} first");
            if (tool.Id == HealerKits.FeyBlessing && plan.Any(p => p.ActionId == HealerKits.SummonSeraph && draft.DoneAt(p) <= at && draft.DoneAt(p) + HealerKits.SeraphSeconds > at))
                problems.Add($"{name} on {e.EventKey} while Seraph is out");
            if (tool.Gcd && plan.Any(p => p != e && kit.ById(p.ActionId) is { Gcd: true } && Math.Abs(draft.DoneAt(p) - at) < 2.5f))
                problems.Add($"{name} on {e.EventKey} clashes with another GCD");
        }

        List<string> Heals(TimelineEvent ev) => plan.Where(p => p.EventKey == ev.Key && p.LeadSeconds < 0).OrderByDescending(p => p.LeadSeconds)
            .Select(p => Name(p.ActionId)).ToList();
        foreach (var ev in party)
        {
            var size = PlanGenerator.HealerSize(ctx, fight, ev);
            var up = kit.Tools.Where(t => t.Use == HealerUse.Party && draft.Up(t, ev)).Select(t => Name(t.Id)).ToList();
            var wanted = PlanGenerator.HealerLayers(size);
            rows.Add(new(ev, size, false, up.Count, wanted, up, Heals(ev)));
            if (up.Count < wanted && PlanGenerator.AddHealerLayer(ctx, Draft(), catalog, ev, size) is { } missed)
                problems.Add($"{ev.Key} ({size:0%}) left without {Name(missed.Id)} although it was available");
        }
        foreach (var ev in PlanGenerator.HealerBusters(ctx, timeline))
        {
            var up = kit.Tools.Where(t => t.Use == HealerUse.Tank && draft.Up(t, ev)).Select(t => Name(t.Id)).ToList();
            var size = PlanGenerator.HealerSize(ctx, fight, ev);
            rows.Add(new(ev, size, true, up.Count, 1, up, Heals(ev)));
            if (up.Count == 0 && kit.Tools.FirstOrDefault(t => t.Use == HealerUse.Tank && (!t.Gcd || size >= PlanGenerator.GcdFrom) && Draft().Add(t, ev, after: false)) is { } missed)
                problems.Add($"{ev.Key} (tank buster) left without {Name(missed.Id)} although it was available");
        }
        var bursts = PlanGenerator.HealerBursts(ctx, fight, party).Where(b => b.Size >= PlanGenerator.HealFrom).ToList();
        bool Healed(TimelineEvent ev) => plan.Any(p => p.EventKey == ev.Key && kit.ById(p.ActionId)?.Use == HealerUse.PartyHeal);
        foreach (var (ev, size) in bursts.Where(b => !Healed(b.Last)))
            if (kit.Of(HealerUse.PartyHeal, false).FirstOrDefault(t => Draft().Add(t, ev, after: true)) is { } missed)
                problems.Add($"{ev.Key} ({size:0%}) not healed with {Name(missed.Id)} although it was available");
        return new(rows.OrderBy(r => r.Event.FightTime).ToList(), problems, bursts.Count, bursts.Count(b => Healed(b.Last)),
            plan.Count(p => kit.ById(p.ActionId)?.Gcd == true));
    }
}
