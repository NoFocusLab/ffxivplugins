using System.Collections.Generic;
using System.Linq;

namespace MitPlanner;

/// <summary>The plan generator's entry points in game: settings, party and level from the client.</summary>
public static partial class PlanGenerator
{
    /// <summary>The planning context for a fight in game: your tags, healer lead, the duty's level and your party.</summary>
    public static PlanContext GameContext(Configuration config, FightDefinition fight)
    {
        var level = (int)(Plugin.ObjectTable.LocalPlayer?.Level ?? 100);
        if (fight.SyncLevel > 0 && fight.SyncLevel < level) level = fight.SyncLevel;
        var party = PartyMakeup.FromJobs(Plugin.PartyList.Select(m => m.ClassJob.RowId));
        // Hit sizes (settings-folder file, see Fights.Weights) when there are some for this fight; else estimates by type.
        var weights = Fights.Weights;
        System.Func<TimelineEvent, HitInfo?>? hit = null;
        System.Func<TimelineEvent, float?>? near = null;
        if (weights.Has(fight.TerritoryId))
        {
            var timeline = Fights.Load(fight);
            hit = e => weights.For(fight.TerritoryId, timeline, e);
            near = e => weights.Near(fight.TerritoryId, e, config.TagFor(fight, e.Label));
        }
        return new PlanContext(label => config.TagFor(fight, label), config.HealerLeadSeconds, GameEnv.Instance, level, party, hit,
            Fights.Presses, near);
    }

    public static Result Generate(Configuration config, FightDefinition fight, Timeline timeline,
        uint jobId, TankRole role, IReadOnlyList<CatalogEntry> catalog) =>
        Generate(GameContext(config, fight), fight, timeline, jobId, role, catalog);

    /// <summary>
    /// A tank buster was just learned in game: add mits for each hit of it to your current
    /// role's plan, skipping hits that already have something planned. Cooldown QC runs against
    /// your whole plan, so it slots in around what's already there. Returns what was added.
    /// </summary>
    public static List<string> AddForLearnedBuster(Configuration config, FightDefinition fight, Timeline timeline,
        uint jobId, IReadOnlyList<CatalogEntry> catalog, string label)
    {
        var ctx = GameContext(config, fight);
        var added = new List<string>();
        var types = new[] { MechanicType.TankBuster, MechanicType.SharedTankBuster };
        if (HealerKits.For(jobId) is { } healer)
        {
            var hplan = config.PlanFor(fight.TerritoryId, jobId);
            var draft = new HealerDraft(ctx, timeline, healer, catalog, hplan);
            foreach (var ev in types.SelectMany(ty => FirstPass(ctx, timeline, ty)).Where(e => e.Label == label))
            {
                if (hplan.Any(p => p.EventKey == ev.Key)) continue;
                var before = hplan.Count;
                AddHealerBusterMits(ctx, fight, draft, ev);
                foreach (var entry in hplan.Skip(before))
                    added.Add($"{catalog.FirstOrDefault(c => c.ActionId == entry.ActionId)?.Name ?? entry.ActionId.ToString()} @ {Label(ev)}");
            }
            if (added.Count > 0) config.Save();
            return added;
        }

        var kit = TankKits.For(jobId);
        if (kit == null) return added;

        bool Has(uint id) => catalog.Any(c => c.ActionId == id);
        var role = config.Role;
        var tools = new BusterTools(kit, Has(kit.Short), Has(kit.Big), Has(kit.Rampart), Has(kit.Secondary), Has(kit.Sent),
            kit.Fillers.Where(Has).ToArray(), Has(TankKits.ReprisalId));
        var shared = config.TagFor(fight, label) == MechanicType.SharedTankBuster;

        var plan = config.PlanFor(fight.TerritoryId, jobId, role);
        foreach (var ev in types.SelectMany(ty => FirstPass(ctx, timeline, ty)).Where(e => e.Label == label))
        {
            if (plan.Any(p => p.EventKey == ev.Key)) continue;
            var before = plan.Count;
            AddBusterMits(ctx, plan, timeline, catalog, null, tools, role, ev, shared, choice: null);
            foreach (var entry in plan.Skip(before))
                added.Add($"{catalog.FirstOrDefault(c => c.ActionId == entry.ActionId)?.Name ?? entry.ActionId.ToString()} @ {Label(ev)}");
        }
        if (added.Count > 0) config.Save();
        return added;
    }
}
