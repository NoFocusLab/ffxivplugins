using System;
using System.Collections.Generic;
using System.Linq;

namespace MitPlanner;

/// <summary>
/// Healer Default plans. They assume the other healer covers nothing (the owner, Dec 25 2026: as in live healing).
///   - Party hits get layers by size: one under 60% of max HP, two from 60%, three from 100%. A use still up counts.
///   - What at least half of the top healers press on a hit goes in first, hardest hits first; the rest is filled from
///     the kit in its order. Long cooldowns go on hits of 60%+; from savage and extreme up, what they leave goes on bare hits.
///   - Party heals go right after a big hit (or a burst of them): one from 50% of max HP, a second from 120%.
///     From savage and extreme up, light hits within 15s of each other add up to that.
///   - Tank busters: one shield, two from 90%, plus the GCD shield from 150% or when nothing else is back, and a heal
///     on the tank after 100%+.
///   - GCD shields go on hits of 100%+, and on hits of 50%+ with nothing else: under that they cost damage for a hit
///     the party walks off (the owner's Dec 26 2026 runs of normal raids).
///   - Aetherflow, Addersgall and Lilies are counted (PlanCheck); one Aetherflow and one Addersgall stay free.
/// The thresholds are an [Estimate]; tune them from logged pulls.
/// </summary>
public static partial class PlanGenerator
{
    /// <summary>A second press on the same hit goes this much earlier (or later, after it): animation lock.</summary>
    private const float HealerStagger = 0.75f;
    /// <summary>Summon Seraph before Consolation, Neutral Sect before Sun Sign: the first one needs a moment.</summary>
    private const float ParentStagger = 2f;
    /// <summary>Heals after a hit: late enough that the damage shows.</summary>
    private const float AfterSeconds = 1.5f;
    /// <summary>Hits closer than this are one burst; the heal comes after the last.</summary>
    private const float BurstGap = 3f;
    /// <summary>Light hits within this long of each other add up: three of 30% in 17s need a heal although no one of them does.</summary>
    private const float WearSeconds = 15f;
    /// <summary>A party heal goes after a burst from this size on.</summary>
    public const float HealFrom = 0.5f;
    private const float Consensus = 0.5f;
    /// <summary>A hit under this share of max HP isn't worth a GCD.</summary>
    public const float GcdFrom = 0.5f;

    /// <summary>How hard a hit lands, as a share of max HP: the table, else its fight's other hits, else by type and how hard the content is [Estimate].</summary>
    public static float HealerSize(PlanContext ctx, FightDefinition fight, TimelineEvent ev)
    {
        if (ctx.Hit?.Invoke(ev) is { } hit) return hit.Raw;
        return ctx.Near?.Invoke(ev) ?? HitWeights.Default(ctx.TagFor(ev.Label), fight);
    }

    /// <summary>
    /// Some timelines have two lines for one hit, "Clawful (cast)" and "Clawful (damage)", with the same tag: planned as two
    /// hits, the first took a mit or a GCD shield of its own. Only the line where it lands counts.
    /// </summary>
    private static List<TimelineEvent> OncePerHit(IEnumerable<TimelineEvent> hits)
    {
        var list = hits.OrderBy(e => e.FightTime).ThenBy(e => e.Index).ToList();
        return list.Where(e => !(e.Label.EndsWith("(cast)") || e.Label.EndsWith("(castbar)")) || !list.Any(x =>
            x.Label != e.Label && x.FightTime >= e.FightTime && x.FightTime - e.FightTime <= 5 && HitWeights.Base(x.Label) == HitWeights.Base(e.Label))).ToList();
    }

    /// <summary>Party mits, shields and regens a hit of this size should have.</summary>
    public static int HealerLayers(float size) => size >= 1f ? 3 : size >= 0.6f ? 2 : 1;

    /// <summary>The party hits a healer plans for: raid-wides, and stacks in raids.</summary>
    public static List<TimelineEvent> HealerPartyHits(PlanContext ctx, FightDefinition fight, Timeline timeline) =>
        OncePerHit(FirstPass(ctx, timeline, MechanicType.Raidwide)
            .Concat(StacksCount(fight) ? FirstPass(ctx, timeline, MechanicType.Stack) : Enumerable.Empty<TimelineEvent>()));

    public static List<TimelineEvent> HealerBusters(PlanContext ctx, Timeline timeline) =>
        OncePerHit(FirstPass(ctx, timeline, MechanicType.TankBuster).Concat(FirstPass(ctx, timeline, MechanicType.SharedTankBuster)));

    /// <summary>
    /// Hits in quick succession, healed after the last one: that hit, and their sizes added up. In savage, extremes and harder,
    /// light bursts too small for a heal count towards the next one within <see cref="WearSeconds"/>.
    /// </summary>
    public static List<(TimelineEvent Last, float Size)> HealerBursts(PlanContext ctx, FightDefinition fight, List<TimelineEvent> hits)
    {
        var bursts = new List<(TimelineEvent Last, float Size)>();
        foreach (var ev in hits)
        {
            var size = HealerSize(ctx, fight, ev);
            if (bursts.Count > 0 && ev.FightTime - bursts[^1].Last.FightTime < BurstGap) bursts[^1] = (ev, bursts[^1].Size + size);
            else bursts.Add((ev, size));
        }
        if (HitWeights.Tier(fight) != HitWeights.Difficulty.Normal)
            for (var i = 1; i < bursts.Count; i++)
                if (bursts[i].Size < HealFrom && bursts[i - 1].Size < HealFrom &&
                    bursts[i].Last.FightTime - bursts[i - 1].Last.FightTime <= WearSeconds)
                    bursts[i] = (bursts[i].Last, bursts[i].Size + bursts[i - 1].Size);
        return bursts;
    }

    /// <summary>A healer plan being built: what's in it and what still fits.</summary>
    public sealed class HealerDraft
    {
        private readonly PlanContext ctx;
        private readonly Timeline timeline;
        private readonly IReadOnlyList<CatalogEntry> catalog;
        public HealerKit Kit { get; }
        public List<PlanEntry> Plan { get; }

        public HealerDraft(PlanContext ctx, Timeline timeline, HealerKit kit, IReadOnlyList<CatalogEntry> catalog, List<PlanEntry> plan)
        {
            this.ctx = ctx; this.timeline = timeline; this.catalog = catalog; Kit = kit; Plan = plan;
        }

        public bool Has(uint id) => catalog.Any(c => c.ActionId == id);
        public TimelineEvent? Event(PlanEntry e) => timeline.Find(e.EventKey);
        /// <summary>When its effect starts (fight time).</summary>
        public float DoneAt(PlanEntry e) => Event(e) is { } ev ? ev.FightTime - e.LeadSeconds : float.NaN;

        /// <summary>Up when the hit lands. A barrier counts only for the hit it was planned for.</summary>
        public bool Covers(PlanEntry e, HealerTool tool, TimelineEvent ev) =>
            DoneAt(e) is var at && at <= ev.FightTime && at + tool.Duration >= ev.FightTime && (tool.Lasting || e.EventKey == ev.Key);

        public bool Up(HealerTool tool, TimelineEvent ev) => Plan.Any(e => e.ActionId == tool.Id && Covers(e, tool, ev));

        public int Layers(TimelineEvent ev) => Kit.Tools.Count(t => t.Use == HealerUse.Party && Up(t, ev));

        /// <summary>Add a tool for a hit if everything it needs is there and nothing already planned loses its cooldown or stack.</summary>
        public bool Add(HealerTool tool, TimelineEvent ev, bool after)
        {
            if (!Has(tool.Id) || Plan.Any(e => e.ActionId == tool.Id && e.EventKey == ev.Key) || !after && Up(tool, ev)) return false;
            var tank = tool.Use is HealerUse.Tank or HealerUse.TankHeal;
            // Kerachole's and Taurochole's 10% don't add up.
            if (tool.Id == 24303 && Plan.Any(e => e.ActionId == 24298 && Covers(e, Kit.ById(24298)!, ev))) return false;

            var sameSide = Plan.Count(e => e.EventKey == ev.Key && e.LeadSeconds < 0 == after);
            var lead = after ? -(AfterSeconds + sameSide * HealerStagger)
                : tool.Duration <= 6 && tool.Duration > 0 ? ctx.HealerLeadSeconds   // short ones stay close to the hit
                : ctx.HealerLeadSeconds + sameSide * HealerStagger;
            var entry = Make(tool.Id, ev, lead, tank);
            var at = ev.FightTime - lead;
            if (at < 0) return false; // before the pull
            if (tool.Gcd && Plan.Any(e => Kit.ById(e.ActionId) is { Gcd: true } && Math.Abs(DoneAt(e) - at) < 4)) return false;
            if (tool.Id == HealerKits.FeyBlessing && Plan.Any(e => e.ActionId == HealerKits.SummonSeraph &&
                    DoneAt(e) <= at && DoneAt(e) + HealerKits.SeraphSeconds > at)) return false;

            PlanEntry? parent = null;
            if (tool.Parent != 0 && !Plan.Any(e => e.ActionId == tool.Parent && DoneAt(e) + 1 <= at && DoneAt(e) + tool.ParentSeconds >= at))
            {
                if (!Has(tool.Parent)) return false;
                parent = Make(tool.Parent, ev, lead + ParentStagger, false);
                if (DoneAt(parent) < 0 || tool.Parent == HealerKits.SummonSeraph && Plan.Any(e => e.ActionId == HealerKits.FeyBlessing &&
                        DoneAt(e) >= DoneAt(parent) && DoneAt(e) < DoneAt(parent) + HealerKits.SeraphSeconds)) return false;
                if (!Fits(parent)) return false;
                Plan.Add(parent);
            }
            if (Fits(entry)) { Plan.Add(entry); return true; }
            if (parent != null) Plan.Remove(parent);
            return false;
        }

        private PlanEntry Make(uint id, TimelineEvent ev, float lead, bool tank)
        {
            var ability = catalog.First(c => c.ActionId == id);
            var entry = Entry(ev, id, lead, tank && ctx.TagFor(ev.Label).IsBuster() ? TargetCondition.IfTankTargeted : TargetCondition.Always);
            // Placement only means something for ground heals and spells cast on someone.
            if (ability.IsGround) entry.Placement = EntryPlacement.ArenaCenter;
            else if (tank && ability.CanTargetAlly) entry.Placement = EntryPlacement.OnTank;
            return entry;
        }

        /// <summary>Only entries on the same cooldown or gauge can clash, so only those are checked (a plan has many).</summary>
        private bool Fits(PlanEntry entry)
        {
            var gauge = HealerKits.Gauge(entry.ActionId);
            var near = Plan.Where(e => TankMits.RecastKey(e.ActionId) == TankMits.RecastKey(entry.ActionId) ||
                                       gauge != null && HealerKits.Gauge(e.ActionId) == gauge).Append(entry);
            return PlanCheck.Run(timeline, near, catalog, ctx.Env, keepReserve: true).Count == 0;
        }
    }

    private static bool CanLayer(PlanContext ctx, IReadOnlyList<CatalogEntry> catalog, HealerTool tool, float size)
    {
        if (size >= 0.6f) return true;
        // Light hits: only what's back within a minute (a follow-up by the cooldown it comes from).
        var id = tool.Parent != 0 ? tool.Parent : tool.Id;
        return catalog.FirstOrDefault(c => c.ActionId == id) is { RecastSeconds: <= 60 };
    }

    /// <summary>One more layer on a hit, off the GCD. Null when nothing fits (used by the checker too).</summary>
    public static HealerTool? AddHealerLayer(PlanContext ctx, HealerDraft draft, IReadOnlyList<CatalogEntry> catalog, TimelineEvent ev, float size) =>
        draft.Kit.Of(HealerUse.Party, gcd: false).FirstOrDefault(t => CanLayer(ctx, catalog, t, size) && draft.Add(t, ev, after: false));

    private static Result GenerateHealer(PlanContext ctx, FightDefinition fight, Timeline timeline, HealerKit kit,
        IReadOnlyList<CatalogEntry> catalog)
    {
        var draft = new HealerDraft(ctx, timeline, kit, catalog, new List<PlanEntry>());
        var notes = new List<string>();
        var party = HealerPartyHits(ctx, fight, timeline);
        var bySize = party.Select(e => (Event: e, Size: HealerSize(ctx, fight, e))).OrderByDescending(h => h.Size).ThenBy(h => h.Event.FightTime).ToList();
        var busters = HealerBusters(ctx, timeline);
        var bursts = HealerBursts(ctx, fight, party).OrderByDescending(b => b.Size).ThenBy(b => b.Last.FightTime).ToList();

        // 1. What top healers agree on.
        var agreed = 0;
        var moments = (ctx.Presses ?? HealerPresses.Empty).For(fight.TerritoryId, kit.Abbr)
            .Select(m => (Event: timeline.Find(m.Key), m.Presses)).Where(m => m.Event is { Hidden: false });
        foreach (var (ev, press, tool) in moments
                     .SelectMany(m => m.Presses.Where(p => p.Share >= Consensus && kit.Named(p.Ability) != null)
                         .Select(p => (Event: m.Event!, Press: p, Tool: kit.Named(p.Ability)!)))
                     .OrderByDescending(x => ctx.Weight(x.Event) * x.Press.Share).ThenBy(x => x.Event.FightTime))
        {
            var heal = tool.Use is HealerUse.PartyHeal or HealerUse.TankHeal;
            // Another hit right behind this one: the heal waits for the last (step 3).
            if (heal && bursts.All(b => b.Last != ev) && party.Contains(ev)) continue;
            if (draft.Add(tool, ev, after: heal || tool.Regen && !press.Before)) agreed++;
        }

        // 2. A first layer on every hit, then tank shields, so neither takes everything.
        foreach (var (ev, size) in bySize)
            if (draft.Layers(ev) == 0) AddHealerLayer(ctx, draft, catalog, ev, size);
        var bareBusters = busters.Where(ev => AddHealerBusterMits(ctx, fight, draft, ev) == 0).ToList();

        // 3. Heals after big hits.
        AddHeals(HealFrom, 1);
        AddHeals(1.2f, 2);

        // 4. More layers on the heavy ones, then GCD shields.
        MoreLayers();
        foreach (var (ev, size) in bySize)
        {
            var bare = draft.Layers(ev) == 0;
            if (size < (bare ? GcdFrom : 1f)) continue;
            foreach (var t in kit.Of(HealerUse.Party, gcd: true))
                if ((size >= 0.9f || t.Id != HealerKits.Macrocosmos) && draft.Add(t, ev, after: false)) break;
        }

        // What went in since can have moved a press by a stagger, so something may fit now that didn't.
        while (MoreLayers()) { }

        // 5. Savage, extremes and harder: a hit that still has nothing gets a long cooldown nothing heavier could use.
        if (HitWeights.Tier(fight) != HitWeights.Difficulty.Normal)
            foreach (var (ev, _) in bySize.Where(h => draft.Layers(h.Event) == 0))
                kit.Of(HealerUse.Party, gcd: false).Any(t => draft.Add(t, ev, after: false));

        bool MoreLayers()
        {
            var added = false;
            for (var n = 1; n <= 3; n++)
                foreach (var (ev, size) in bySize)
                    if (HealerLayers(size) >= n && draft.Layers(ev) < n) added |= AddHealerLayer(ctx, draft, catalog, ev, size) != null;
            return added;
        }

        void AddHeals(float from, int count)
        {
            foreach (var (ev, size) in bursts.Where(b => b.Size >= from))
            {
                int Planned() => draft.Plan.Count(e => e.EventKey == ev.Key && kit.ById(e.ActionId)?.Use == HealerUse.PartyHeal);
                foreach (var t in kit.Of(HealerUse.PartyHeal, false).Concat(kit.Of(HealerUse.PartyHeal, true)))
                {
                    if (Planned() >= count) break;
                    if (t.Id == 133 && size < 1.2f) continue; // Medica is a cast that costs damage: the biggest hits only
                    draft.Add(t, ev, after: true);
                }
            }
        }

        // Notes for the Plan tab.
        var plan = draft.Plan;
        notes.Add($"Shields and mits finish {ctx.HealerLeadSeconds:0.#}s before the hit (Settings: Display); heals go {AfterSeconds:0.#}s after it. " +
                  "The plan assumes the other healer covers nothing.");
        if (agreed > 0) notes.Add($"{agreed} of {plan.Count} presses are what at least half of the top healers do on that hit (FFLogs).");
        if (party.Count > 0)
        {
            var full = bySize.Count(h => draft.Layers(h.Event) >= HealerLayers(h.Size));
            notes.Add($"Raid-wides{(StacksCount(fight) ? " and stacks" : "")}: {party.Count}, {full} with everything their size asks for " +
                      "(1 mit or shield; 2 from 60% of max HP; 3 from 100%).");
            var none = bySize.Where(h => draft.Layers(h.Event) == 0).OrderBy(h => h.Event.FightTime).Select(h => Label(h.Event)).ToList();
            if (none.Count > 0) notes.Add("Nothing back in time for: " + string.Join("; ", none) + ".");
        }
        else notes.Add("This fight has no mechanics tagged as raid-wides.");
        if (busters.Count == 0) notes.Add("This fight has no mechanics tagged as tank busters (yet: head-marker busters are learned in the first pull).");
        if (bareBusters.Count > 0) notes.Add("No tank shield back in time for: " + string.Join("; ", bareBusters.Select(Label)) + ".");
        if (plan.Any(e => kit.ById(e.ActionId)?.Gcd == true))
            notes.Add("GCD heals and shields are pressed for you only while Combat Pilot is Live (or with 'GCD auto' ticked); otherwise they're callouts.");
        if (plan.Select(e => HealerKits.Gauge(e.ActionId)).FirstOrDefault(g => g is { Reserve: > 0 }) is { } gauge)
            notes.Add($"{gauge.Name} is counted, with {gauge.Reserve} stack left for healing the plan can't foresee.");
        return new(plan, notes);
    }

    /// <summary>Shields for one buster by its size, and a heal after a heavy one. Returns how many shields it has.</summary>
    private static int AddHealerBusterMits(PlanContext ctx, FightDefinition fight, HealerDraft draft, TimelineEvent ev)
    {
        var kit = draft.Kit;
        var size = HealerSize(ctx, fight, ev);
        int Shields() => kit.Tools.Count(t => t.Use == HealerUse.Tank && draft.Up(t, ev));
        foreach (var t in kit.Of(HealerUse.Tank, false))
        {
            if (Shields() >= (size >= 0.9f ? 2 : 1)) break;
            draft.Add(t, ev, after: false);
        }
        if (Shields() == 0 && size >= GcdFrom || size >= 1.5f)
            foreach (var t in kit.Of(HealerUse.Tank, true)) draft.Add(t, ev, after: false);
        if (size >= 1f)
            foreach (var t in kit.Of(HealerUse.TankHeal, false)) draft.Add(t, ev, after: true);
        return Shields();
    }
}
