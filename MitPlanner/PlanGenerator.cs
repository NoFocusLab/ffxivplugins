using System;
using System.Collections.Generic;
using System.Linq;

namespace MitPlanner;

/// <summary>Which healers are in the party, for plans that adapt to them.</summary>
/// <param name="Known">False outside a party / before the party is seen: plans use the defaults.</param>
/// <param name="ShieldHealer">Scholar or Sage present (pre-shields on busters and raid-wides).</param>
/// <param name="RegenHealer">White Mage or Astrologian present.</param>
public sealed record PartyMakeup(bool Known, bool ShieldHealer, bool RegenHealer)
{
    public static readonly PartyMakeup Unknown = new(false, false, false);

    /// <summary>Regen healers and no shield healer: the tanks bring more of the shielding.</summary>
    public bool RegenOnly => Known && RegenHealer && !ShieldHealer;

    public static PartyMakeup FromJobs(IEnumerable<uint> jobs)
    {
        var list = jobs.ToList();
        if (list.Count == 0) return Unknown;
        return new(true, list.Any(j => j is 28 or 40), list.Any(j => j is 6 or 24 or 33));
    }
}

/// <summary>Everything the generator needs that isn't the fight itself (game-free, see <see cref="IPlanEnv"/>).</summary>
/// <param name="TagFor">Mechanic type of a timeline label (your edits > learned > curated > cactbot).</param>
/// <param name="Level">The level the plan is for (duty sync or your level): durations and upgrades.</param>
/// <param name="Hit">How hard a timeline line hits (from hitweights.json), or null: weights then use <see cref="HitWeights.Default"/>.</param>
public sealed record PlanContext(Func<string, MechanicType> TagFor, float HealerLeadSeconds, IPlanEnv Env, int Level, PartyMakeup Party,
    Func<TimelineEvent, HitInfo?>? Hit = null)
{
    /// <summary>Share of max HP the hit takes before mitigation (data, else an [Estimate] by type).</summary>
    public float Weight(TimelineEvent e) => Hit?.Invoke(e)?.Raw ?? HitWeights.Default(TagFor(e.Label));

    public DamageKind Kind(TimelineEvent e) => Hit?.Invoke(e)?.Kind ?? DamageKind.Unknown;
}

/// <summary>
/// Builds a starter plan from rules (agreed with the owner):
///   MT, every tank buster: Short, plus Big if it'll be back in time, otherwise Rampart + Secondary.
///   OT, every tank buster: send the Sent mit to the MT if it isn't on you; if it IS on you
///       (busters on both tanks, swaps), the same set as the MT.
///   Shared tank busters: both tanks use their set, always.
///   Raid-wides: each gets Reprisal from one tank and party mit from the other.
///       #1 MT Reprisal + OT party mit, #2 MT party mit + OT Reprisal, and so on.
///   Invulns are never planned.
/// Added in 0.12 (Dec 2026):
///   - Both tanks' plans are built together (raid-wides first), so the MT's and OT's plans fit each other.
///   - Look-ahead: Big vs Rampart on a buster is picked by playing the rest of the fight out both ways,
///     so Big isn't spent where Rampart would do and the next buster left with neither.
///   - A heavy mit (Big/Rampart) used on a shared buster that's still up at the next buster covers it.
///   - A Reprisal or lasting party mit (Dark Missionary, Heart of Light) still up covers the next raid-wide.
///   - Nothing heavy back for a buster: fillers (DRK Dark Mind) and Reprisal, when that takes nothing
///     from a raid-wide.
///   - Regen healers only (no Scholar/Sage): both tanks' party mits on a raid-wide when the next one
///     won't need them.
/// Availability is decided by the same cooldown QC the Plan tab uses (<see cref="PlanCheck"/>).
/// </summary>
public static partial class PlanGenerator
{
    // Lead times (owner): Short lands 2.0s before the buster; each heavier mit goes
    // 1.25s before the one after it, so presses don't collide on animation lock.
    //   Big available:  Big 3.25s -> Short 2.0s
    //   Big not back:   Secondary 4.0s -> Rampart 3.25s -> Short 2.0s
    //                   (Rampart takes Big's slot; Secondary goes 0.75s ahead of Rampart)
    //   Raid-wides:     Reprisal 5.0s -> party mit 3.75s
    //   Nothing heavy:  Secondary 4.0s, filler 3.25s (Big's slot), Reprisal 5.0s
    private const float Spacing = 1.25f;
    private const float SecondaryAhead = 0.75f;
    private const float ShortLead = 2f;
    private const float BigLead = ShortLead + Spacing;            // 3.25
    private const float RampartLead = BigLead;                    // 3.25
    private const float SecondaryLead = RampartLead + SecondaryAhead; // 4.0
    private const float ReprisalLead = 5f;
    private const float PartyMitLead = ReprisalLead - Spacing;    // 3.75

    public sealed record Result(List<PlanEntry> Plan, List<string> Notes);

    /// <summary>Both tanks' plans (index 0 = MT, 1 = OT) built together, with notes for each.</summary>
    public sealed record PairResult(List<PlanEntry>[] Plans, List<string>[] Notes);

    public static Result Generate(PlanContext ctx, FightDefinition fight, Timeline timeline,
        uint jobId, TankRole role, IReadOnlyList<CatalogEntry> catalog)
    {
        if (HealerKits.For(jobId) is { } healer) return GenerateHealer(ctx, fight, timeline, healer, catalog);
        if (DpsKits.For(jobId) is { } dps) return GenerateDps(ctx, fight, timeline, dps, catalog);

        var kit = TankKits.For(jobId);
        if (kit == null) return new(new List<PlanEntry>(), new List<string> { "Starter plans are for combat jobs." });

        var pair = GenerateTankPair(ctx, fight, timeline, kit, catalog);
        var me = role == TankRole.MainTank ? 0 : 1;
        return new(pair.Plans[me], pair.Notes[me]);
    }

    // ================================================================ tanks

    /// <summary>
    /// The MT's and the OT's plans, built together. The co-tank is assumed to have the same recasts
    /// for Reprisal (role action) and party mit (all four are 90s), so the split dovetails whoever it is.
    /// </summary>
    public static PairResult GenerateTankPair(PlanContext ctx, FightDefinition fight, Timeline timeline, TankKit kit,
        IReadOnlyList<CatalogEntry> catalog)
    {
        var plans = new[] { new List<PlanEntry>(), new List<PlanEntry>() };
        var notes = new[] { new List<string>(), new List<string>() };
        var shared = new List<string>(); // notes for both

        var missing = new HashSet<uint>();
        bool Has(uint id, string what)
        {
            if (catalog.Any(c => c.ActionId == id)) return true;
            if (missing.Add(id)) shared.Add($"{what} (action {id}) isn't available on this job at your level, or the ID is wrong; skipped.");
            return false;
        }

        var tools = new BusterTools(kit,
            Has(kit.Short, "Short mit"), Has(kit.Big, "Big mit"), Has(kit.Rampart, "Rampart"),
            Has(kit.Secondary, "Secondary mit"), Has(kit.Sent, "OT Sent Mit"),
            kit.Fillers.Where(f => Has(f, "Filler mit")).ToArray(), Has(TankKits.ReprisalId, "Reprisal"));

        // ---- Raid-wides first: party protection gets Reprisal before any buster fallback does.
        var hasParty = Has(kit.PartyMit, "Party mit");
        var stacksCount = StacksCount(fight);
        var raidwides = FirstPass(ctx, timeline, MechanicType.Raidwide)
            .Concat(stacksCount ? FirstPass(ctx, timeline, MechanicType.Stack) : Enumerable.Empty<TimelineEvent>())
            .OrderBy(e => e.FightTime).ThenBy(e => e.Index).ToList();
        PlanRaidwides(ctx, timeline, catalog, kit, plans, shared, raidwides, tools.Reprisal, hasParty);
        if (raidwides.Count > 0)
            shared.Add($"Raid-wides{(stacksCount ? " and stacks" : "")}: {raidwides.Count}, each with one tank's Reprisal and the other's party mit (MT Reprisal first, then they swap).");

        // ---- Busters, per tank, with look-ahead.
        var busters = FirstPass(ctx, timeline, MechanicType.TankBuster)
            .Concat(FirstPass(ctx, timeline, MechanicType.SharedTankBuster))
            .OrderBy(e => e.FightTime).ToList();
        if (busters.Count == 0) shared.Add("This fight has no mechanics tagged as tank busters (yet: head-marker busters are learned in the first pull).");

        for (var r = 0; r < 2; r++)
        {
            var role = r == 0 ? TankRole.MainTank : TankRole.OffTank;
            for (var i = 0; i < busters.Count; i++)
            {
                var ev = busters[i];
                var isShared = ctx.TagFor(ev.Label) == MechanicType.SharedTankBuster;
                var choice = ChooseHeavy(ctx, timeline, catalog, plans[r], tools, role, busters, i);
                AddBusterMits(ctx, plans[r], timeline, catalog, notes[r], tools, role, ev, isShared, choice);
            }
        }

        for (var r = 0; r < 2; r++) SpareFromShakeItOff(ctx, plans[r], timeline, catalog, notes[r]);

        // Far past what any set of mits survives (Double Sobat 1 in the last Heavyweight savage: about 440% of max HP,
        // on one tank in the top kills). Invulns are never planned, so say it.
        foreach (var ev in busters.Where(b => ctx.Hit?.Invoke(b) is { Raw: >= InvulnRaw }))
            shared.Add($"{Label(ev)} hits for about {ctx.Weight(ev) * 100:0}% of max HP before mits: decide who uses an invulnerability on it (never planned for you).");

        if (kit.ShortUsesResource)
            shared.Add($"{kit.Job}'s Short mit costs a resource (gauge/MP) that the cooldown check can't see; make sure you'll have it.");
        if (ctx.Party.RegenOnly)
            shared.Add("No Scholar or Sage in the party: both tanks' party mits go on a raid-wide when the next one won't need them.");

        for (var r = 0; r < 2; r++) notes[r].InsertRange(0, shared);
        return new(plans, notes);
    }

    /// <summary>[Estimate] A buster this many times max HP kills through Big + Short + Reprisal (0.6 x 0.7 x 0.9 = 38% left).</summary>
    private const float InvulnRaw = 2.5f;

    /// <summary>
    /// Shake It Off strips the Warrior's own Vengeance, Thrill of Battle and Bloodwhetting. Where a planned one
    /// falls between such a mit and the buster it's for, it moves: to just after that buster if it still lands
    /// before the raid-wide, else to just before the mit (its barrier lasts 30 s).
    /// </summary>
    private static void SpareFromShakeItOff(PlanContext ctx, List<PlanEntry> plan, Timeline timeline, IReadOnlyList<CatalogEntry> catalog, List<string> notes)
    {
        const float after = 0.5f, atLeast = 1.5f, atMost = 25f;
        TimelineEvent? At(PlanEntry e) => timeline.Events.FirstOrDefault(x => x.Key == e.EventKey);
        var mits = plan.Where(e => TankMits.ShakenOff(e.ActionId)).Select(e => (Entry: e, Event: At(e))).Where(x => x.Event != null)
            .Select(x => (From: x.Event!.FightTime - ctx.Env.PressBefore(x.Entry), Until: x.Event!.FightTime)).ToList();
        foreach (var shake in plan.Where(e => e.ActionId == TankMits.ShakeItOff).ToList())
        {
            if (At(shake) is not { } ev) continue;
            bool Strips(float at) => mits.Any(m => m.From <= at && at < m.Until);
            var press = ev.FightTime - shake.LeadSeconds;
            if (!Strips(press)) continue;
            var hit = mits.Where(m => m.From <= press && press < m.Until).ToList();
            var was = shake.LeadSeconds;
            var moved = false;
            foreach (var lead in new[] { ev.FightTime - (hit.Max(m => m.Until) + after), ev.FightTime - (hit.Min(m => m.From) - Spacing) })
            {
                if (lead < atLeast || lead > atMost || Strips(ev.FightTime - lead)) continue;
                shake.LeadSeconds = lead;
                if (PlanCheck.Run(timeline, plan, catalog, ctx.Env).Count == 0) { moved = true; break; }
                shake.LeadSeconds = was;
            }
            notes.Add(moved
                ? $"{Label(ev)}: Shake It Off goes {shake.LeadSeconds:0.#}s before it, so it doesn't take off your own mits for the buster next to it."
                : $"{Label(ev)}: Shake It Off takes off your own mits for the buster next to it; no better moment found.");
        }
    }

    /// <summary>
    /// Raid-wide split for both tanks: Reprisal from one, party mit from the other (#1 MT Reprisal + OT party
    /// mit, then they swap). Planned hardest-hitting first (then in fight order), so when recasts can't cover
    /// every raid-wide the heavy ones keep theirs; each addition must leave everything already planned intact.
    /// A Reprisal, or a Dark Missionary / Heart of Light, already up at a hit covers it.
    /// Regen healers only: the other tank's party mit too, when that takes nothing from another raid-wide.
    /// </summary>
    private static void PlanRaidwides(PlanContext ctx, Timeline timeline, IReadOnlyList<CatalogEntry> catalog, TankKit kit,
        List<PlanEntry>[] plans, List<string> notes, List<TimelineEvent> raidwides, bool hasReprisal, bool hasParty)
    {
        var repInfo = TankMits.For(TankKits.ReprisalId, ctx.Level) ?? new MitInfo(10, 0.1f);
        var partyInfo = TankMits.For(kit.PartyMit, ctx.Level) ?? new MitInfo(15, 0.07f, Lasting: false);
        var repCount = new[] { 0, 0 };

        bool Up(uint id, MitInfo info, float lead, TimelineEvent ev) => info.Lasting && plans.Any(p => p.Any(e =>
            e.ActionId == id && timeline.Events.FirstOrDefault(x => x.Key == e.EventKey) is { } src &&
            src.FightTime - lead <= ev.FightTime && src.FightTime - lead + info.Duration >= ev.FightTime));

        foreach (var ev in raidwides.OrderByDescending(ctx.Weight).ThenBy(e => e.FightTime))
        {
            int? rep = null;
            if (hasReprisal && !Up(TankKits.ReprisalId, repInfo, ReprisalLead, ev))
            {
                // Whoever has done fewer Reprisals so far (MT on a tie), so the two alternate.
                var first = repCount[1] < repCount[0] ? 1 : 0;
                foreach (var t in new[] { first, 1 - first })
                    if (TryAddClean(ctx, plans[t], timeline, catalog, Entry(ev, TankKits.ReprisalId, ReprisalLead, TargetCondition.Always)))
                    { rep = t; repCount[t]++; break; }
            }
            if (hasParty && !Up(kit.PartyMit, partyInfo, PartyMitLead, ev))
            {
                var first = rep is { } r ? 1 - r : repCount[0] <= repCount[1] ? 1 : 0;
                int? party = null;
                foreach (var t in new[] { first, 1 - first })
                    if (TryAddClean(ctx, plans[t], timeline, catalog, Entry(ev, kit.PartyMit, PartyMitLead, TargetCondition.Always)))
                    { party = t; break; }
                if (party is { } pt && ctx.Party.RegenOnly)
                    TryAddClean(ctx, plans[1 - pt], timeline, catalog, Entry(ev, kit.PartyMit, PartyMitLead, TargetCondition.Always));
            }
        }

        // Notes, in fight order.
        var gaps = new List<string>();
        var carried = 0;
        foreach (var ev in raidwides)
        {
            bool Planned(uint id, int tank) => plans[tank].Any(e => e.ActionId == id && e.EventKey == ev.Key);
            var repHere = Planned(TankKits.ReprisalId, 0) || Planned(TankKits.ReprisalId, 1);
            var partyHere = Planned(kit.PartyMit, 0) || Planned(kit.PartyMit, 1);
            var repUp = !repHere && Up(TankKits.ReprisalId, repInfo, ReprisalLead, ev);
            var partyUp = !partyHere && Up(kit.PartyMit, partyInfo, PartyMitLead, ev);
            if (repUp || partyUp) carried++;
            var missing = new List<string>();
            if (hasReprisal && !repHere && !repUp) missing.Add("no Reprisal");
            if (hasParty && !partyHere && !partyUp) missing.Add("no party mit");
            for (var t = 0; t < 2; t++)
                if (Planned(TankKits.ReprisalId, t) && Planned(kit.PartyMit, t) && !Planned(kit.PartyMit, 1 - t))
                    missing.Add($"{RoleCode(t)} covers both");
            if (missing.Count > 0) gaps.Add($"{Label(ev)}: {string.Join(", ", missing)}");
        }
        if (ctx.Hit != null)
            notes.Add("Raid-wides are weighed by how hard they hit (hit-size table): where recasts can't cover them all, the heaviest keep their mits.");
        if (carried > 0)
            notes.Add($"{carried} raid-wide(s) are covered by a Reprisal or party mit still up from the one before.");
        if (gaps.Count > 0)
            notes.Add("Raid-wides too close together for full cover: " + string.Join("; ", gaps) + ".");
    }

    private enum Heavy { Big, Rampart, None }

    private sealed record BusterTools(TankKit Kit, bool Short, bool Big, bool Rampart, bool Secondary, bool Sent,
        uint[] Fillers, bool Reprisal);

    /// <summary>
    /// Big, Rampart or nothing heavy for busters[i], for one tank: whichever gives the most busters a
    /// heavy mit over the rest of the fight (then the most mitigation), playing the rest out greedily
    /// (Big if back, else Rampart). Ties keep the owner's rule: Big first, then Rampart.
    /// Each buster counts by how hard it hits (<see cref="PlanContext.Weight"/>). For the OT, a plain buster
    /// (normally on the MT; the OT's set is only for a swap) counts a quarter of a shared one, which certainly
    /// hits it: the OT keeps its heavy mits for those.
    /// Big and Rampart are used only on busters, so a plain recast model is exact for them.
    /// </summary>
    private static Heavy ChooseHeavy(PlanContext ctx, Timeline timeline, IReadOnlyList<CatalogEntry> catalog,
        List<PlanEntry> plan, BusterTools t, TankRole role, List<TimelineEvent> busters, int i)
    {
        if (!t.Big && !t.Rampart) return Heavy.None;
        var bigRecast = catalog.FirstOrDefault(c => c.ActionId == t.Kit.Big)?.RecastSeconds ?? 120f;
        var rampRecast = catalog.FirstOrDefault(c => c.ActionId == t.Kit.Rampart)?.RecastSeconds ?? 90f;
        var bigInfo = TankMits.For(t.Kit.Big, ctx.Level) ?? new MitInfo(15, 0.3f);
        var rampInfo = TankMits.For(t.Kit.Rampart, ctx.Level) ?? new MitInfo(20, 0.2f);

        // State from what's already planned (earlier busters, and anything a learned buster added).
        float bigReady = float.MinValue, rampReady = float.MinValue;
        float? upUntil = null; // an "Always" heavy (shared buster) active until this fight time
        foreach (var e in plan)
        {
            if (e.ActionId != t.Kit.Big && e.ActionId != t.Kit.Rampart) continue;
            var ev = timeline.Events.FirstOrDefault(x => x.Key == e.EventKey);
            if (ev == null) continue;
            var at = ev.FightTime - ctx.Env.PressBefore(e);
            if (e.ActionId == t.Kit.Big) bigReady = Math.Max(bigReady, at + bigRecast);
            else rampReady = Math.Max(rampReady, at + rampRecast);
            if (e.Condition == TargetCondition.Always)
                upUntil = Math.Max(upUntil ?? float.MinValue, at + (e.ActionId == t.Kit.Big ? bigInfo.Duration : rampInfo.Duration));
        }

        (float Heavies, float Value) Rollout(Heavy first)
        {
            var big = bigReady; var ramp = rampReady; var up = upUntil;
            var heavies = 0f; var value = 0f;
            for (var k = i; k < busters.Count; k++)
            {
                var ev = busters[k];
                var shared = ctx.TagFor(ev.Label) == MechanicType.SharedTankBuster;
                var weight = (role == TankRole.OffTank && !shared ? 0.25f : 1f) * ctx.Weight(ev);
                if (up is { } u && u >= ev.FightTime) { heavies += weight; continue; }
                var bigAt = ev.FightTime - BigLead;
                var rampAt = ev.FightTime - RampartLead;
                var bigOk = t.Big && big <= bigAt;
                var rampOk = t.Rampart && ramp <= rampAt;
                var pick = k == i ? first : bigOk ? Heavy.Big : rampOk ? Heavy.Rampart : Heavy.None;
                if ((pick == Heavy.Big && !bigOk) || (pick == Heavy.Rampart && !rampOk)) return (-1, 0); // not possible now
                if (pick == Heavy.Big)
                {
                    big = bigAt + bigRecast; heavies += weight; value += weight * bigInfo.Reduction;
                    if (shared) up = bigAt + bigInfo.Duration;
                }
                else if (pick == Heavy.Rampart)
                {
                    ramp = rampAt + rampRecast; heavies += weight; value += weight * rampInfo.Reduction;
                    if (shared) up = rampAt + rampInfo.Duration;
                }
            }
            return (heavies, value);
        }

        var best = Heavy.None;
        (float Heavies, float Value) bestScore = (-1, 0);
        foreach (var option in new[] { Heavy.Big, Heavy.Rampart, Heavy.None })
        {
            var s = Rollout(option);
            if (s.Heavies > bestScore.Heavies + 0.001f || (Math.Abs(s.Heavies - bestScore.Heavies) <= 0.001f && s.Value > bestScore.Value + 0.001f))
            {
                best = option;
                bestScore = s;
            }
        }
        return best;
    }

    /// <summary>
    /// Mits for one tank buster, for one tank.
    ///   MT: Short + (Big, or Rampart + Secondary), if targeted.
    ///   OT: send the Sent mit to the MT if not targeted; the same set as the MT if targeted
    ///       (many busters hit both tanks, or swap).
    ///   Shared buster (both tanks take it): both tanks use their set, always; no send.
    ///   A heavy mit from an earlier shared buster that's still up covers this one (no new heavy).
    ///   Nothing heavy chosen/back: Secondary, fillers, and Reprisal if it takes nothing from a raid-wide.
    /// <paramref name="choice"/>: the look-ahead's pick; null = plain rule (Big if back, else Rampart).
    /// </summary>
    private static void AddBusterMits(PlanContext ctx, List<PlanEntry> plan, Timeline timeline, IReadOnlyList<CatalogEntry> catalog,
        List<string>? notes, BusterTools t, TankRole role, TimelineEvent ev, bool shared, Heavy? choice)
    {
        var self = shared ? TargetCondition.Always : TargetCondition.IfTargeted;

        if (role == TankRole.OffTank && !shared && t.Sent)
        {
            var sent = Entry(ev, t.Kit.Sent, ShortLead, TargetCondition.IfNotTargeted);
            sent.SendToTarget = true;
            TryAdd(ctx, plan, timeline, catalog, notes, sent, ev, "OT Sent Mit");
        }

        if (t.Short) TryAdd(ctx, plan, timeline, catalog, notes, Entry(ev, t.Kit.Short, ShortLead, self), ev, "Short");

        if (HeavyStillUp(ctx, plan, timeline, t.Kit, ev) is { } covering)
        {
            notes?.Add($"{Label(ev)}: {covering} from the shared buster before is still up; no new heavy mit.");
            return;
        }

        if (choice is null or Heavy.Big && t.Big &&
            TryAdd(ctx, plan, timeline, catalog, null, Entry(ev, t.Kit.Big, BigLead, self), ev, "Big"))
            return;
        var rampartOk = choice != Heavy.None && t.Rampart &&
            TryAdd(ctx, plan, timeline, catalog, null, Entry(ev, t.Kit.Rampart, RampartLead, self), ev, "Rampart");
        // The look-ahead said Rampart but the cooldown check disagrees: Big if it's back.
        if (choice == Heavy.Rampart && !rampartOk && t.Big &&
            TryAdd(ctx, plan, timeline, catalog, null, Entry(ev, t.Kit.Big, BigLead, self), ev, "Big"))
            return;
        if (t.Secondary) TryAdd(ctx, plan, timeline, catalog, notes, Entry(ev, t.Kit.Secondary, SecondaryLead, self), ev, "Secondary");
        if (rampartOk) return;

        // Nothing heavy: whatever else helps, without taking a cooldown a raid-wide (or later buster) needs.
        var extras = new List<string>();
        foreach (var f in t.Fillers)
            if (TryAddClean(ctx, plan, timeline, catalog, Entry(ev, f, BigLead, self)))
                extras.Add(catalog.FirstOrDefault(c => c.ActionId == f)?.Name ?? f.ToString());
        if (t.Reprisal && TryAddClean(ctx, plan, timeline, catalog, Entry(ev, TankKits.ReprisalId, ReprisalLead, self)))
            extras.Add("Reprisal");
        var why = choice == Heavy.None && (t.Big || t.Rampart)
            ? "Big and Rampart are kept for later busters that need them more"
            : "neither Big nor Rampart will be back in time";
        notes?.Add($"{Label(ev)}: {why}{(extras.Count > 0 ? $"; {string.Join(" + ", extras)} instead" : "")}.");
    }

    /// <summary>The name of a heavy mit (Big/Rampart) planned "Always" for an earlier buster that's still up at this one.</summary>
    private static string? HeavyStillUp(PlanContext ctx, List<PlanEntry> plan, Timeline timeline, TankKit kit, TimelineEvent ev)
    {
        foreach (var e in plan)
        {
            if (e.Condition != TargetCondition.Always || (e.ActionId != kit.Big && e.ActionId != kit.Rampart)) continue;
            if (e.EventKey == ev.Key) continue;
            var src = timeline.Events.FirstOrDefault(x => x.Key == e.EventKey);
            if (src == null || src.FightTime >= ev.FightTime) continue;
            var info = TankMits.For(e.ActionId, ctx.Level);
            if (info == null) continue;
            var at = src.FightTime - ctx.Env.PressBefore(e);
            if (at + info.Duration >= ev.FightTime) return e.ActionId == kit.Big ? "Big" : "Rampart";
        }
        return null;
    }

    // ================================================================ DPS

    /// <summary>First DPS party mit goes this long before the raid-wide; each next one 1.25s later (animation lock).</summary>
    private const float DpsLead = 4f;

    /// <summary>
    /// DPS starter plan (the owner, Dec 20 2026: "plan for non-tank mits"): every raid-wide (and stack in raids)
    /// gets the job's party mits: Feint / Addle / the physical ranged 15%, then the job's extra (Arcane Crest,
    /// Dismantle, Magick Barrier, Mantra, Radiant Aegis, Tempera Coat). A one-charge cooldown goes on the set of
    /// raid-wides worth the most by how hard they hit (see PickUses); one with charges on the hardest-hitting
    /// ones first. A use still up covers the next hit. Busters are left to tanks and healers.
    /// Debuffs (Feint, Addle, Dismantle) go on your target, normally the boss.
    /// </summary>
    private static Result GenerateDps(PlanContext ctx, FightDefinition fight, Timeline timeline, DpsKit kit,
        IReadOnlyList<CatalogEntry> catalog)
    {
        var plan = new List<PlanEntry>();
        var notes = new List<string>();
        var tools = kit.Raidwide.Where(id => catalog.Any(c => c.ActionId == id)).ToList();
        foreach (var id in kit.Raidwide.Except(tools))
            notes.Add($"Action {id} isn't available on {kit.Job} at this level (or the ID is wrong); skipped.");

        var stacksCount = StacksCount(fight);
        var raidwides = FirstPass(ctx, timeline, MechanicType.Raidwide)
            .Concat(stacksCount ? FirstPass(ctx, timeline, MechanicType.Stack) : Enumerable.Empty<TimelineEvent>())
            .OrderBy(e => e.FightTime).ThenBy(e => e.Index).ToList();
        if (raidwides.Count == 0)
        {
            notes.Add("This fight has no mechanics tagged as raid-wides, so there's nothing to plan for a DPS job.");
            return new(plan, notes);
        }

        var counts = tools.ToDictionary(id => id, _ => 0);
        for (var k = 0; k < tools.Count; k++)
        {
            var id = tools[k];
            var lead = DpsLead - k * Spacing;
            var info = DpsKits.Info(id, ctx.Level) ?? new MitInfo(10, 0.05f);
            var recast = catalog.First(c => c.ActionId == id).RecastSeconds;
            // One charge: the best set of raid-wides (weighted, see PickUses). Charges: as often as it's back.
            var picks = ctx.Env.MaxCharges(id) <= 1 ? PickUses(ctx, raidwides, id, lead, info, recast)
                : raidwides.Select((e, i) => (e, i)).OrderByDescending(x => ctx.Weight(x.e)).Select(x => x.i).ToList();
            float? lastAt = null;
            foreach (var i in picks)
            {
                var ev = raidwides[i];
                if (info.Lasting && lastAt is { } at && at <= ev.FightTime && at + info.Duration >= ev.FightTime) continue; // still up
                if (TryAddClean(ctx, plan, timeline, catalog, Entry(ev, id, lead, TargetCondition.Always)))
                    lastAt = ev.FightTime - lead;
            }
            // Count what it covers (planned ones, and the ones a lasting use is still up for).
            foreach (var ev in raidwides)
                if (plan.Any(e => e.ActionId == id && timeline.Events.FirstOrDefault(x => x.Key == e.EventKey) is { } src &&
                                  src.FightTime - lead <= ev.FightTime &&
                                  src.FightTime - lead + info.Duration >= ev.FightTime && (info.Lasting || e.EventKey == ev.Key)))
                    counts[id]++;
        }

        notes.Add($"Raid-wides{(stacksCount ? " and stacks" : "")}: {raidwides.Count}. " + string.Join("; ", tools.Select(id =>
            $"{catalog.FirstOrDefault(c => c.ActionId == id)?.Name ?? id.ToString()} on {counts[id]}")) +
            " (on the hardest-hitting ones; one use also covers what lands while it's still up).");
        notes.Add("Feint, Addle and the ranged party mits don't stack with another player's of the same kind; agree with your party who covers which.");
        return new(plan, notes);
    }

    /// <summary>
    /// Which raid-wides one single-charge cooldown should go on: the set worth the most, where each hit is worth
    /// how hard it hits times how much of it this mit takes off (Feint on a magical hit: half), a use also
    /// covers what lands while it's still up, and uses are a recast apart. Ties go to the earlier use.
    /// Weighted interval scheduling, solved backwards over the raid-wides (they're few, so it's instant).
    /// </summary>
    private static List<int> PickUses(PlanContext ctx, List<TimelineEvent> events, uint actionId, float lead, MitInfo info, float recast)
    {
        var n = events.Count;
        float Weight(TimelineEvent e) => ctx.Weight(e) * HitWeights.Effect(actionId, ctx.Kind(e), info.Reduction);
        var best = new float[n + 1];
        var take = new bool[n];
        var next = new int[n];
        for (var i = n - 1; i >= 0; i--)
        {
            var press = events[i].FightTime - lead;
            // A lasting mit covers every hit until it wears off; a barrier (non-lasting) only the one it's for.
            var value = Weight(events[i]);
            var j = i + 1;
            if (info.Lasting)
                for (; j < n && events[j].FightTime <= press + info.Duration + 0.001f; j++)
                    value += Weight(events[j]);
            var k = j;
            while (k < n && events[k].FightTime - lead < press + recast - 0.001f) k++;
            next[i] = k;
            var use = value + best[k];
            take[i] = value > 0.0001f && use >= best[i + 1] - 0.0001f;
            best[i] = take[i] ? use : best[i + 1];
        }
        var picks = new List<int>();
        for (var i = 0; i < n;)
        {
            if (take[i]) { picks.Add(i); i = next[i]; }
            else i++;
        }
        return picks;
    }

    // ================================================================ healers

    /// <summary>A second shield on the same buster goes this much earlier (animation lock).</summary>
    private const float HealerStagger = 0.75f;

    /// <summary>
    /// Healer starter plan (agreed with the owner; picks are a first cut, see <see cref="HealerKits"/>):
    ///   Tank busters: up to two off-GCD shields/mits on the tank, only when the buster targets a
    ///     tank (any tank, for shared busters). None back in time: the GCD shield, as a callout.
    ///   Raid-wides (and stacks in raids): one party mit each, the first in the kit's order that's
    ///     back; ground heals at the arena center. None back: the GCD party shield, as a callout.
    ///   Everything finishes HealerLeadSeconds (Settings: Display) before the hit.
    /// </summary>
    private static Result GenerateHealer(PlanContext ctx, FightDefinition fight, Timeline timeline, HealerKit kit,
        IReadOnlyList<CatalogEntry> catalog)
    {
        var plan = new List<PlanEntry>();
        var notes = new List<string>();
        var missing = new HashSet<uint>();
        bool Has(uint id)
        {
            if (catalog.Any(c => c.ActionId == id)) return true;
            if (missing.Add(id)) notes.Add($"Action {id} isn't available on {kit.Job} at this level (or the ID is wrong); skipped.");
            return false;
        }

        var busters = FirstPass(ctx, timeline, MechanicType.TankBuster)
            .Concat(FirstPass(ctx, timeline, MechanicType.SharedTankBuster))
            .OrderBy(e => e.FightTime).ToList();
        if (busters.Count == 0) notes.Add("This fight has no mechanics tagged as tank busters (yet: head-marker busters are learned in the first pull).");
        foreach (var ev in busters)
            AddHealerBusterMits(ctx, plan, timeline, catalog, notes, kit, Has, ev);

        var stacksCount = StacksCount(fight);
        var raidwides = FirstPass(ctx, timeline, MechanicType.Raidwide)
            .Concat(stacksCount ? FirstPass(ctx, timeline, MechanicType.Stack) : Enumerable.Empty<TimelineEvent>())
            .OrderBy(e => e.FightTime).ThenBy(e => e.Index).ToList();
        var gaps = new List<string>();
        var gcdOnly = 0;
        // Hardest-hitting first (then fight order), each taking only what leaves the ones already planned intact.
        foreach (var ev in raidwides.OrderByDescending(ctx.Weight).ThenBy(e => e.FightTime))
        {
            var added = false;
            foreach (var id in kit.Raidwide.Where(Has))
                if (TryAddClean(ctx, plan, timeline, catalog, HealerEntry(ctx, ev, id, catalog, TargetCondition.Always, EntryPlacement.ArenaCenter)))
                { added = true; break; }
            if (added) continue;
            foreach (var id in kit.RaidwideGcd.Where(Has))
                if (TryAddClean(ctx, plan, timeline, catalog, HealerEntry(ctx, ev, id, catalog, TargetCondition.Always, EntryPlacement.Default)))
                { added = true; gcdOnly++; break; }
            if (!added) gaps.Add(Label(ev));
        }
        if (raidwides.Count > 0)
            notes.Add($"Raid-wides{(stacksCount ? " and stacks" : "")}: {raidwides.Count}, each with one party mit (ground heals at the arena center).");
        if (gcdOnly > 0)
            notes.Add($"{gcdOnly} raid-wide(s) only get the GCD party shield (no off-GCD mit back in time); GCD spells are callouts unless you tick 'GCD auto' on them.");
        if (gaps.Count > 0)
            notes.Add("Nothing back in time for: " + string.Join("; ", gaps) + ".");
        if (kit.ResourceNote != null) notes.Add(kit.ResourceNote);

        notes.Insert(0, $"Everything is timed to finish {ctx.HealerLeadSeconds:0.#}s before the hit (Settings: Display); cast times and Eukrasia are added automatically.");
        return new(plan, notes);
    }

    /// <summary>Shields for one buster: up to two off-GCDs, else the GCD shield. Returns how many were added.</summary>
    private static int AddHealerBusterMits(PlanContext ctx, List<PlanEntry> plan, Timeline timeline, IReadOnlyList<CatalogEntry> catalog,
        List<string>? notes, HealerKit kit, Func<uint, bool> has, TimelineEvent ev)
    {
        var added = 0;
        foreach (var id in kit.Buster.Where(has))
        {
            var e = HealerEntry(ctx, ev, id, catalog, TargetCondition.IfTankTargeted, EntryPlacement.OnTank);
            e.LeadSeconds += added * HealerStagger;
            if (TryAdd(ctx, plan, timeline, catalog, null, e, ev, "Tank shield")) added++;
            if (added == 2) return added;
        }
        if (added > 0) return added;
        foreach (var id in kit.BusterGcd.Where(has))
            if (TryAdd(ctx, plan, timeline, catalog, null, HealerEntry(ctx, ev, id, catalog, TargetCondition.IfTankTargeted, EntryPlacement.OnTank), ev, "GCD tank shield"))
            {
                notes?.Add($"{Label(ev)}: no off-GCD shield back in time; GCD shield planned (callout unless 'GCD auto').");
                return 1;
            }
        notes?.Add($"{Label(ev)}: nothing back in time to shield the tank.");
        return 0;
    }

    private static PlanEntry HealerEntry(PlanContext ctx, TimelineEvent ev, uint actionId, IReadOnlyList<CatalogEntry> catalog,
        TargetCondition condition, EntryPlacement placement)
    {
        var ability = catalog.FirstOrDefault(c => c.ActionId == actionId);
        var e = Entry(ev, actionId, ctx.HealerLeadSeconds, condition);
        // Placement only means something for ground heals and spells cast on someone.
        e.Placement = ability != null && (ability.IsGround || ability.CanTargetAlly) ? placement : EntryPlacement.Default;
        if (ability is { IsGround: true } && e.Placement == EntryPlacement.Default) e.Placement = EntryPlacement.ArenaCenter;
        return e;
    }

    // ================================================================ shared

    private static bool StacksCount(FightDefinition fight) =>
        fight.Category.Contains("Raid") || fight.Category.Contains("Ultimate");

    private static string RoleCode(int tank) => tank == 0 ? "MT" : "OT";

    private static PlanEntry Entry(TimelineEvent ev, uint actionId, float lead, TargetCondition condition) => new()
    {
        EventKey = ev.Key,
        ActionId = actionId,
        LeadSeconds = lead,
        Condition = condition,
        AutoUse = true, // still needs the Auto: ON switch
    };

    /// <summary>Add the entry only if the cooldown QC says it'll be ready.</summary>
    private static bool TryAdd(PlanContext ctx, List<PlanEntry> plan, Timeline timeline, IReadOnlyList<CatalogEntry> catalog,
        List<string>? notes, PlanEntry entry, TimelineEvent ev, string what)
    {
        plan.Add(entry);
        if (!PlanCheck.Run(timeline, plan, catalog, ctx.Env).ContainsKey(entry.Id)) return true;
        plan.Remove(entry);
        notes?.Add($"{Label(ev)}: {what} won't be back in time; left out.");
        return false;
    }

    /// <summary>Add the entry only if the whole plan still passes QC (it takes nothing from a later use).</summary>
    private static bool TryAddClean(PlanContext ctx, List<PlanEntry> plan, Timeline timeline, IReadOnlyList<CatalogEntry> catalog, PlanEntry entry)
    {
        plan.Add(entry);
        if (PlanCheck.Run(timeline, plan, catalog, ctx.Env).Count == 0) return true;
        plan.Remove(entry);
        return false;
    }

    /// <summary>
    /// Mechanics of one type in fight order, first pass only: lines after a loop's jump-back
    /// are display copies of earlier mechanics, so they're skipped until the next phase.
    /// </summary>
    public static List<TimelineEvent> FirstPass(PlanContext ctx, Timeline timeline, MechanicType type)
    {
        var result = new List<TimelineEvent>();
        var skipping = false;
        TimelineEvent? prev = null;
        foreach (var e in timeline.Events)
        {
            if (prev != null && e.Time - prev.Time > 30) skipping = false; // new phase
            if (!skipping && !e.Hidden && ctx.TagFor(e.Label) == type) result.Add(e);
            if (e.Jump is { } j && j < e.Time) skipping = true;
            prev = e;
        }
        return result;
    }

    private static string Label(TimelineEvent e) => $"{e.Label} #{e.Occurrence}";
}
