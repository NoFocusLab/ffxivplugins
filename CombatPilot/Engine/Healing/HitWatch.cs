using System;
using System.Collections.Generic;
using System.Linq;

namespace CombatPilot.Engine.Healing;

/// <summary>
/// Enemy casts as coming hits, weighed by how hard that action landed before (the owner: all heals and mits
/// weighted by how hard the hit lands). Dungeon trash and bosses without a Mit Planner timeline give the heal
/// planner no warning; their cast bars do. Pure code: the plugin feeds it the casts it sees and the party's
/// HP, the replay feeds it Combat Recorder's casts and snapshots, and both get the same hits back.
///
/// How it learns: when a cast ends, each member's HP is watched for <see cref="Watch"/> seconds; the drop
/// (start minus lowest, as a share of max HP, barriers counted) is what that action took off whoever it hit.
/// [Estimate]: other damage in the same window counts too, and parries, blocks and mitigation vary, so the
/// larger of the last two drops is kept. The next cast of that action then shows up as a hit coming at the
/// end of its cast bar, on the cast's target or on whoever it hit last time.
///
/// It also covers the second or so between a hit landing and the party's HP showing it (seen in the owner's Dec 23
/// WHM run: the damage packet, then the HP 1 s later, and a damage GCD started in between): a cast that just
/// ended stays a hit "landing now" until the HP drop shows or <see cref="LandedHold"/> passes.
/// </summary>
public sealed class HitWatch
{
    /// <summary>Seconds of HP watched after a cast ends to learn its size.</summary>
    public const double Watch = 2.0;
    /// <summary>A landed hit counts as still coming for this long, until its HP drop shows.</summary>
    public const double LandedHold = HealPlanner.LandedHold;
    /// <summary>A member counts as hit when they dropped at least this share of max HP.</summary>
    public const double HitLine = 0.08;
    /// <summary>Hits smaller than this aren't passed on (top-ups for chip damage are the reactive rules' job).</summary>
    public const double MinWeight = HealPlanner.HitMinWeight;

    private sealed class Learned
    {
        public double Last, Before;
        public List<string> Targets = new(), TargetsBefore = new();
        /// <summary>Hit the same one or two members the last two times (an untargeted cast can then be read as theirs).</summary>
        public bool SameTargets => Targets.Count > 0 && TargetsBefore.Count == Targets.Count && !Targets.Except(TargetsBefore).Any();
        /// <summary>The last landing was on someone with a mit or shield up: its size reads small.</summary>
        public bool Softened;
        /// <summary>What it took off each member it hit, last time (a raid-wide lands harder on some).</summary>
        public Dictionary<string, double> Each = new();
        public double Weight => Math.Max(Last, Before);
    }

    private sealed class Cast
    {
        public ulong Enemy;
        public uint Act;
        public string? Target;
        public double EndsAt, SeenAt, StartedAt;
        public bool Boss;
        public string Name = "";
    }

    private sealed class Landing
    {
        public uint Act;
        public string? Target;
        public double At;
        public string Name = "";
        public Dictionary<string, double> Start = new(), Low = new();
        public bool Softened;
        /// <summary>Its HP drop has shown (on the target, or on anyone hit): no longer "coming".</summary>
        public bool Shown;
    }

    private readonly Dictionary<uint, Learned> learned = new();
    private readonly Dictionary<ulong, Cast> casts = new();
    private readonly List<Landing> landings = new();
    private Dictionary<string, double> lastFrac = new();

    /// <summary>How hard this action landed before (share of max HP), or 0 when never seen.</summary>
    public double WeightOf(uint act) => learned.TryGetValue(act, out var l) ? l.Weight : 0;

    /// <summary>
    /// An enemy is casting (call every tick while it does, or once at the start with the full cast time).
    /// <paramref name="target"/>: the party member it targets, or null (an AoE, or someone outside the party).
    /// </summary>
    /// <param name="boss">Not a trash mob: a first cast at a tank is then worth a mit (<see cref="Aimed"/>).</param>
    public void Casting(ulong enemy, uint act, string? target, double left, double now, string name = "", bool boss = false)
    {
        if (casts.TryGetValue(enemy, out var c) && c.Act == act) { c.EndsAt = now + left; c.SeenAt = now; c.Target = target ?? c.Target; return; }
        casts[enemy] = new Cast { Enemy = enemy, Act = act, Target = target, EndsAt = now + left, SeenAt = now, StartedAt = now, Name = name, Boss = boss };
    }

    /// <summary>A cast at a tank gets a mit or shield when that action took this much before...</summary>
    public const double GuardLine = 0.25;
    /// <summary>...or this much through a mit or shield, or with the tank pressing their own for it [Estimate].</summary>
    public const double GuardLineSoft = MinWeight;
    /// <summary>A tank's mit pressed this long before the cast bar shows still counts as for it (s) [Estimate].</summary>
    public const double PressedBefore = 1.5;

    private readonly Dictionary<string, double> mitSince = new();
    private readonly HashSet<string> softened = new();

    /// <summary>Which mitigation a tank has up (call every tick, before <see cref="Tick"/>).</summary>
    /// <param name="own">Their own personal mits up now (names).</param>
    /// <param name="any">Anything that makes a hit read smaller: those, or a healer's mit or shield.</param>
    public void Mitigation(string tank, IReadOnlyCollection<string> own, bool any, double now)
    {
        foreach (var k in mitSince.Keys.Where(k => k.StartsWith(tank + "|", StringComparison.Ordinal) && !own.Contains(k[(tank.Length + 1)..])).ToList()) mitSince.Remove(k);
        foreach (var o in own) mitSince.TryAdd($"{tank}|{o}", now);
        if (any) softened.Add(tank); else softened.Remove(tank);
    }

    /// <summary>
    /// Casts at a tank worth one mit or shield before they land: known to hit hard; or a boss's first one, whose size
    /// isn't known yet. The tank pressing a mit of their own during the cast says it's a buster: then a smaller known
    /// one and a trash mob's first one count too. Hits known to be small, or on the whole party, don't.
    /// </summary>
    public void Merge(HealState s, double now, ICollection<string> tanks, ICollection<string> party)
    {
        if (!s.InCombat) return;
        s.Aimed = Aimed(now, tanks);
        foreach (var h in Incoming(now, party))
        {
            var owner = h.Buster && h.Targets.Count == 1 ? HealPlanner.OwnerForBuster(s, h, h.Targets[0]) : null;
            if (!s.Incoming.Any(x => !x.FromCast && (h.Buster && x.EventKey.Length > 0 ?
                x == owner && Math.Abs(x.In - h.In) <= 1 : x.Buster == h.Buster && Math.Abs(x.In - h.In) < 1))) s.Incoming.Add(h);
        }
    }

    public List<IncomingHit> Aimed(double now, ICollection<string> tanks)
    {
        var list = new List<IncomingHit>();
        foreach (var c in casts.Values)
        {
            if (c.Target == null || !tanks.Contains(c.Target)) continue;
            var own = mitSince.Any(kv => kv.Key.StartsWith(c.Target + "|", StringComparison.Ordinal) && kv.Value >= c.StartedAt - PressedBefore);
            var seen = learned.TryGetValue(c.Act, out var le);
            if (seen ? le!.Targets.Count >= 3 || le.Weight < (own || le.Softened ? GuardLineSoft : GuardLine) : !c.Boss && !own) continue;
            list.Add(new IncomingHit
            {
                In = c.EndsAt - now, Buster = true, Weight = seen ? le!.Weight : 0, Taken = true, Unseen = !seen, FromCast = true,
                CastActor = c.Enemy.ToString("X"), CastAction = c.Act,
                Targets = new() { c.Target }, Name = c.Name.Length > 0 ? c.Name : $"#{c.Act}",
            });
        }
        return list;
    }

    /// <summary>
    /// Advance to <paramref name="now"/> with the party's current fractions (key -> HP + barrier share).
    /// <paramref name="live"/>: casts are refreshed every tick, so one not seen this tick has ended (early
    /// is an interrupt or a cancel: nothing lands). Replay: a cast ends when its cast time is up.
    /// </summary>
    public void Tick(double now, IReadOnlyDictionary<string, double> frac, bool live)
    {
        foreach (var c in casts.Values.ToList())
        {
            var ended = live ? c.SeenAt < now - 0.001 : now >= c.EndsAt;
            if (!ended) continue;
            casts.Remove(c.Enemy);
            // Live: gone more than half a second early means it was cut off.
            if (live && c.EndsAt - c.SeenAt > 0.5) continue;
            landings.Add(new Landing
            {
                Act = c.Act, Target = c.Target, At = live ? c.SeenAt : c.EndsAt, Name = c.Name,
                Softened = c.Target != null && softened.Contains(c.Target),
                Start = (lastFrac.Count > 0 ? lastFrac : frac).ToDictionary(kv => kv.Key, kv => kv.Value),
            });
        }
        foreach (var l in landings.ToList())
        {
            foreach (var (k, f) in frac)
            {
                if (!l.Start.ContainsKey(k)) l.Start[k] = f;
                l.Low[k] = Math.Min(l.Low.GetValueOrDefault(k, f), f);
            }
            var drops = l.Start.Where(kv => l.Low.ContainsKey(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value - l.Low[kv.Key]);
            var known = WeightOf(l.Act);
            // The HP drop is in: half the size it hit for before (or a clear hit on the target the first time).
            if (!l.Shown && (l.Target != null ? drops.GetValueOrDefault(l.Target) : drops.Values.DefaultIfEmpty(0).Max()) >= Math.Max(HitLine, known * 0.5))
                l.Shown = true;
            if (now - l.At < Watch) continue;
            landings.Remove(l);
            var hit = drops.Where(kv => kv.Value >= HitLine).ToList();
            if (!learned.TryGetValue(l.Act, out var le)) learned[l.Act] = le = new Learned();
            le.Before = le.Last;
            le.Softened = l.Softened;
            le.Last = hit.Count == 0 ? 0 : hit.Max(kv => kv.Value);
            if (hit.Count > 0)
            {
                le.TargetsBefore = le.Targets;
                le.Targets = hit.Select(kv => kv.Key).ToList();
                // Everyone it could have reached: a member it missed this time took nothing.
                le.Each = drops.ToDictionary(kv => kv.Key, kv => Math.Max(0, kv.Value));
            }
        }
        lastFrac = frac.ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    /// <summary>
    /// The hits coming (casts in progress) and landing (ended, HP not showing it yet) whose action hit for at
    /// least <see cref="MinWeight"/> before. <paramref name="party"/>: current member keys.
    /// </summary>
    public List<IncomingHit> Incoming(double now, ICollection<string> party)
    {
        var list = new List<IncomingHit>();
        foreach (var c in casts.Values)
            if (Hit(c.Act, c.Target, c.EndsAt - now, c.Name, party) is { } h) { h.CastActor = c.Enemy.ToString("X"); h.CastAction = c.Act; list.Add(h); }
        foreach (var l in landings)
            if (!l.Shown && now - l.At <= LandedHold && Hit(l.Act, l.Target, l.At - now, l.Name, party) is { } h) list.Add(h);
        return list;
    }

    private IncomingHit? Hit(uint act, string? target, double inS, string name, ICollection<string> party)
    {
        if (!learned.TryGetValue(act, out var le) || le.Weight < MinWeight) return null;
        // Who it hits: the cast's own target; else, for a hit on one or two, the same ones as the last two times
        // (seen in replay: an untargeted cone hit the bard, then a viper: guessing the bard again spent the
        // heal the viper needed); else nobody can tell, so no hit. Three or more: the whole party.
        List<string> targets;
        if (target != null && party.Contains(target)) targets = new() { target };
        else if (le.Targets.Count >= 3) targets = new();
        else if (le.SameTargets) targets = le.Targets.Where(party.Contains).ToList();
        else return null;
        if (targets.Count == 0 && le.Targets.Count < 3) return null; // whoever it hit is gone
        var label = name.Length > 0 ? name : $"#{act}";
        return new IncomingHit
        {
            In = inS, Weight = le.Weight, Taken = true, Targets = targets, Buster = targets.Count == 1, Name = label,
            FromCast = true,
            // A raid-wide: each member's own share from last time (scaled up when this action hit harder before).
            Each = targets.Count == 0 && le.Each.Count > 0 && le.Last > 0
                ? le.Each.ToDictionary(kv => kv.Key, kv => kv.Value * le.Weight / le.Last) : null,
        };
    }
}
