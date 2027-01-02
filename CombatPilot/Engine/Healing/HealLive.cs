using System;
using System.Collections.Generic;
using System.Linq;

namespace CombatPilot.Engine.Healing;

// Healing Live: which slot a heal takes from the damage rotation, and what's already on its way. Pure code, no
// game access: the simulator's check runs the same rules (HealCases).

/// <summary>What the healer does with this slot instead of damage. Hold: press nothing yet, a hit has to land first.</summary>
public sealed record HealSlot(HealDecision Do, bool Hold, double Wait = 0);

/// <summary>
/// One decision-maker for heals and damage: a heal takes the slot when the heal planner calls one, else damage does.
/// Off-GCD heals go in weave slots and never clip the next GCD, except a single-target heal for someone about to die.
/// </summary>
public static class LiveHealReadiness
{
    public static Func<string,HealMember?,bool> Bind(Jobs.JobBinding job, HealKitDef kit, HealState s, int level,
        Func<uint,int> levelOf, Func<uint,uint> adjusted, Func<Jobs.BoundAction,uint> buttonOf,
        Func<uint,HealMember?,ulong?> targetFor, Func<uint,double> ownRecast, Func<uint,ulong,bool,uint> status)
    {
        var viaTargets=kit.Entries.Where(e=>e.Via!=null).Select(e=>e.Action)
            .Concat(kit.Upkeep.Where(u=>u.Via!=null).Select(u=>u.Action)).ToHashSet();
        var vias=kit.Entries.Select(e=>e.Via).Concat(kit.Upkeep.Select(u=>u.Via)).OfType<string>().ToHashSet();
        var oneShot=kit.Entries.Where(e=>e.Ground||e.PreOnly).Select(e=>e.Action).ToHashSet();
        return (name,who)=>
        {
            if(!job.ByName.TryGetValue(name,out var a)) return false;
            if(vias.Contains(name) && s.Me?.Has(name)==true) return true;
            if(oneShot.Contains(name) && adjusted(a.Id)!=a.Id) return false;
            if(viaTargets.Contains(name)) return level>=levelOf(a.Id) && targetFor(a.Id,who)!=null;
            var id=buttonOf(a);
            if(a.PressId!=a.Id && id!=a.Id) return false;
            if(targetFor(id,who) is not { } target) return false;
            return HealReady.Check(a.IsGcd,a.IsGcd ? ownRecast(id):0,recast=>status(id,target,recast));
        };
    }
}

public static class HealSlotGate
{
    public static HealDecision? Resolve(HealSlot? slot,HealState s,bool forGcd,DateTime utc,ref (HealDecision D,DateTime At)? held,out bool hold)
    {
        hold=false;
        if(slot is {Hold:true})
        {
            held=(slot.Do,utc.AddSeconds(slot.Wait));
            hold=true;return null;
        }
        if(held is { } h)
        {
            if(slot!=null||utc>h.At.AddSeconds(1))held=null;
            else if(h.D.Gcd!=forGcd)return null;
            else if(utc<h.At){hold=true;return null;}
            else
            {
                held=null;
                var target=h.D.Target==null?null:s.Members.FirstOrDefault(m=>m.Key==h.D.Target.Key);
                if((h.D.Target==null||target is {Dead:false})&&s.Ready(h.D.Action,target))return h.D with{Target=target};
            }
        }
        return slot?.Do;
    }
}

public static class HealArbiter
{
    /// <summary>A weave needs this much of the GCD left (s).</summary>
    public const double WeaveRoom = 0.65;
    /// <summary>GCD ready but nothing pressed for this long (moving, no target): an off-GCD heal costs nothing then.</summary>
    public const double Idle = 0.3;
    /// <summary>A held heal goes out this long after its hit lands (s).</summary>
    public const double AfterHit = 0.2;
    /// <summary>Eukrasia's own GCD (s).</summary>
    public const double ViaGcd = 1.0;
    public static bool PlanClaimsGcd(bool forGcd,bool hasKit,Func<bool> claimed)=>forGcd&&hasKit&&claimed();

    /// <param name="gcdLeft">Seconds until the next GCD can go out.</param>
    /// <param name="idleFor">Seconds the GCD has been ready without anything pressed.</param>
    /// <param name="weaves">Off-GCD slots left before the next GCD, without the ones Mit Planner needs.</param>
    /// <param name="cast">Cast time of an action (s).</param>
    public static double PreventionLead(double gcdRemaining, string? via, bool gcd, double cast) =>
        gcd ? Math.Max(0, gcdRemaining) + (via != null ? 1.0 : 0) + cast + 0.65 : 0.65;

    public static HealSlot? Choose(HealState s, HealKitDef kit, bool gcdSlot, double gcdLeft, double idleFor, int weaves, Func<string, double> cast)
    {
        var danger = InDanger(s, kit);
        if (!gcdSlot)
        {
            if (gcdLeft < WeaveRoom || (weaves <= 0 && !danger)) return null;
            if (HealPlanner.Decide(s, kit, false) is not { } o) return null;
            var wait = o.After > 0 ? o.After + AfterHit : 0;
            // It lands too late for this window: leave the slot to damage, the next one answers it.
            return wait > gcdLeft - WeaveRoom ? null : new HealSlot(o, wait > 0.05, wait);
        }
        // Someone about to die: the instant heal now, even if it pushes the GCD back a little.
        if (danger && HealPlanner.Decide(s, kit, false) is { Target: { } who } save && save.After <= 0 && who.Frac <= kit.Rules.Emergency &&
            kit.Entries.Any(e => e.Saves && e.Action == save.Action))
            return new HealSlot(save, false);
        if (HealPlanner.Decide(s, kit, true) is { } g)
        {
            // Started so that it finishes just after the hit, not before it.
            var setup=g.Via!=null&&!(s.NativeViaUp?.Invoke(g)??s.Me?.Has(g.Via)==true)?ViaGcd:0;
            var wait=g.After<=0?0:g.After+AfterHit-gcdLeft-cast(g.Action)-setup;
            return new HealSlot(g, wait > 0.05, Math.Max(0, wait));
        }
        return idleFor >= Idle && HealPlanner.Decide(s, kit, false) is { After: <= 0 } free ? new HealSlot(free, false) : null;
    }

    public static bool InDanger(HealState s, HealKitDef kit) =>
        s.Members.Any(m => !m.Dead && m.MaxHp > 0 && m.Distance <= kit.Rules.Range && m.Frac <= kit.Rules.Emergency);

    /// <summary>Lucid Dreaming gives 3850 MP over 21 s: from here on some of it would be lost.</summary>
    public const double LucidKeep = 8000;

    /// <summary>A Swiftcast pressed for a raise keeps the GCD for it this long (s), while the game refuses the raise.</summary>
    public const double SwiftcastKept = 3;

    /// <summary>
    /// Swiftcast is up for a raise that can't go out this instant (the body a step out of reach, say): any other cast would
    /// use it up. In the owner's Dec 24 run a refused Ascend gave its Swiftcast to Malefic. Someone in danger still comes first.
    /// </summary>
    public static bool KeepsSwiftcast(HealState s, HealKitDef kit) =>
        kit.Raise is { } rz && s.Me?.Has(rz.Swiftcast) == true && !InDanger(s, kit) &&
        s.Members.Any(m => m.Dead && !m.IsMe && m.MaxHp > 0 && m.Distance <= kit.Rules.Range + 5 &&
                           !rz.Pending.Split('|').Any(m.Has));

    /// <summary>
    /// Damage-planner actions left alone now because healing needs what they spend (job file "heals.keep"), given the
    /// healing gauge counts and seconds until an action's cooldown is back.
    /// </summary>
    /// <param name="mp">Your MP: the damage planner's Lucid Dreaming waits until it's under <see cref="LucidKeep"/>.</param>
    /// <param name="planned">Mit Planner's plan would go without if this one spent its gauge now.</param>
    public static IEnumerable<string> Kept(HealKitDef kit, Func<string, double> gauge, Func<string, double> readyIn, double mp = 0, Func<HealKeep, bool>? planned = null)
    {
        // Pressed at 9858 MP in the owner's Dec 24 run: the death 6 s later left 2000 MP, with Lucid Dreaming gone for 54 s.
        if (kit.Lucid != null && mp >= LucidKeep) yield return kit.Lucid;
        foreach (var k in kit.Keep)
        {
            if (planned?.Invoke(k) == true) { yield return k.Action; continue; }
            if (k.Gauge != null && k.UnlessAt > 0 && gauge(k.Gauge) >= k.UnlessAt) continue;
            // About one a GCD: what would be lost when the refill comes back is free to spend.
            if (k.Gauge != null && k.UnlessRefill != null && readyIn(k.UnlessRefill) <= 2.5 * (gauge(k.Gauge) + 1)) continue;
            yield return k.Action;
        }
    }
}

/// <summary>
/// Heals pressed whose HP doesn't show yet. The game's HP follows a press by about a second (longer for a cast);
/// without this the next slot would see the same low HP and spend a second heal on it. The same goes for its regen or
/// barrier: in the owner's Dec 24 run a second Aspected Helios went out 2.4 s after the first, whose regen wasn't showing yet.
/// </summary>
public sealed class HealCredits
{
    /// <summary>A pressed heal shows within this (s) after its cast, or it didn't land.</summary>
    public const double Shows = 1.5;
    /// <summary>After a group tool, no other off-GCD group tool for this long (s): most have no direct heal to count.</summary>
    public const double GroupGap = 2;

    /// <summary>After this many heals in a row that gave a member nothing, they're left out of healing...</summary>
    public const int MissesToSkip = 2;
    /// <summary>...for this long (s), then one heal tries again.</summary>
    public const double SkipFor = 6;

    private sealed class Credit
    {
        public string Key = "";
        public double Hp, From, Until;
        /// <summary>Their HP since the press: the lowest seen, and the biggest climb from it.</summary>
        public double Low = double.MaxValue, Rise;
    }

    private readonly List<Credit> credits = new();
    private readonly Dictionary<string, int> misses = new();
    private readonly Dictionary<string, double> skipUntil = new();
    private readonly List<(string Key, string Status, double Until)> effects = new();
    private double groupUntil = double.MinValue;

    public void Pressed(HealDecision d, HealKitDef kit, HealState s, double cast, double now)
    {
        if (d.Aoe && !d.Gcd) groupUntil = now + GroupGap;
        if (d.Action == kit.Raise?.Action) return;
        var hp = s.HealHp(d.Action);
        var entry = kit.Entries.FirstOrDefault(e => e.Action == d.Action);
        var radius = entry?.Radius ?? 15;
        var on = d.Target != null ? new List<HealMember> { d.Target } : d.Aoe ? s.Members.Where(m => !m.Dead && (m.IsMe || m.Distance <= radius)).ToList() : new();
        var lasting = kit.Entries.FirstOrDefault(e => e.Action == d.Action && e.SkipIfStatus != null)?.SkipIfStatus!.Split('|')[0]
            ?? kit.Upkeep.FirstOrDefault(u => u.Action == d.Action)?.Status;
        foreach (var m in on)
        {
            if (hp > 0) credits.Add(new Credit { Key = m.Key, Hp = hp, From = m.Hp, Until = now + cast + Shows });
            if (lasting != null) effects.Add((m.Key, lasting, now + cast + Shows));
        }
    }

    /// <summary>Count what's on its way into the state (before planning), and hold a second group tool for a moment.</summary>
    public void Apply(HealState s, HealKitDef kit, double now)
    {
        SkipUnhealable(s, now);
        credits.RemoveAll(c => now > c.Until || s.Members.FirstOrDefault(m => m.Key == c.Key) is not { Dead: false } m || m.Hp >= c.From + 0.5 * c.Hp);
        foreach (var m in s.Members)
            m.Hp = Math.Min(m.MaxHp, m.Hp + credits.Where(c => c.Key == m.Key).Sum(c => c.Hp));
        effects.RemoveAll(e => now > e.Until);
        foreach (var e in effects) s.Members.FirstOrDefault(m => m.Key == e.Key)?.OnTheWay.Add(e.Status);
        if (now >= groupUntil) return;
        var tools = kit.Entries.Where(e => e.Kind == "aoe" && !e.Gcd).Select(e => e.Action).ToHashSet();
        var ready = s.Ready;
        s.Ready = (n, w) => !tools.Contains(n) && ready(n, w);
    }

    /// <summary>
    /// Someone the game lets you target but not heal: swallowed or held by a boss. In the owner's Dec 26 White Mage run
    /// (Abyssos: The Fifth Circle, Devour) four Regens and a Tetragrammaton went out on a swallowed Samurai and did nothing.
    /// No status says so, so it goes by the HP: two heals in a row without the HP climbing, and they're left out for a while.
    /// </summary>
    private void SkipUnhealable(HealState s, double now)
    {
        foreach (var c in credits)
        {
            if (s.Members.FirstOrDefault(m => m.Key == c.Key) is not { Dead: false, IsMe: false } m) continue;
            c.Rise = Math.Max(c.Rise, m.Hp - c.Low);
            c.Low = Math.Min(c.Low, m.Hp);
            // What it could give at most (they may be nearly full): any clear part of that means it landed.
            var could = Math.Min(c.Hp, m.MaxHp - c.Low);
            if (c.Rise >= 0.25 * could && c.Rise > 0) misses.Remove(c.Key);
            else if (now > c.Until && could > 0.1 * m.MaxHp && (misses[c.Key] = misses.GetValueOrDefault(c.Key) + 1) >= MissesToSkip)
            {
                skipUntil[c.Key] = now + SkipFor;
                misses[c.Key] = MissesToSkip - 1; // the next try alone decides
            }
        }
        foreach (var m in s.Members.Where(m => m.Dead)) { misses.Remove(m.Key); skipUntil.Remove(m.Key); }
        s.Members.RemoveAll(m => !m.IsMe && skipUntil.TryGetValue(m.Key, out var until) && now < until);
    }

    /// <summary>
    /// A group heal, regen or barrier of yours that something else pressed (Mit Planner's plan, or you): counted the same.
    /// In the owner's Dec 26 run a second Helios Conjunction went out 2.5 s after the plan's, whose regen wasn't showing yet.
    /// </summary>
    public void Other(HealEntry e, HealKitDef kit, HealState s, double cast, double now)
    {
        if (e.Kind == "aoe") Pressed(new HealDecision(e.Action, null, null, "", e.Gcd, true), kit, s, cast, now);
    }

    public void Clear() { credits.Clear(); effects.Clear(); misses.Clear(); skipUntil.Clear(); groupUntil = double.MinValue; }
}

/// <summary>
/// Heals someone else in the party is casting right now. Another healer being there is no reason to hold back (the owner,
/// Dec 24): only a heal on its cast bar that covers the damage is. Its HP counts as landed for the members it reaches, so
/// ours goes out only when that isn't enough. Off-GCD and instant heals can't be seen coming, so they never count, and
/// neither does a cast on someone in danger: they get our heal as well.
/// </summary>
public sealed class HealCasts
{
    /// <summary>The HP shows about this long (s) after the cast ends.</summary>
    public const double Shows = 1.0;

    private sealed class Cast
    {
        public uint Action;
        public string Name = "", Display = "";
        public double Hp, EndsAt, SeenAt;
        /// <summary>Who it reaches, with their HP when it was first seen.</summary>
        public Dictionary<string, double> On = new();
    }
    private readonly Dictionary<string, Cast> casts = new();

    /// <summary>Someone is casting a heal (call every tick while they do). The key is a stable actor
    /// identifier, not a job name; display stays an anonymized job label.</summary>
    public void Casting(string by, uint action, string name, double hp, IEnumerable<HealMember> on, double left, double now, string? display = null)
    {
        if (hp <= 0 || !double.IsFinite(hp) || left < -0.05 || !double.IsFinite(left)) { casts.Remove(by); return; }
        left = Math.Max(0, left);
        if (!casts.TryGetValue(by, out var c) || c.Action != action || now > c.EndsAt + 0.3 || now + left > c.EndsAt + 0.35)
            casts[by] = c = new Cast { Action = action, Name = name, Display = display ?? by, Hp = hp };
        // Recipients can move in or out of range while a cast is still on the bar; preserve only
        // the first observed HP of members still reached. Do not credit the initial group blindly.
        c.On = on.GroupBy(m => m.Key).ToDictionary(g => g.Key, g => c.On.GetValueOrDefault(g.Key, g.First().Hp));
        c.EndsAt = now + left;
        c.SeenAt = now;
    }

    /// <summary>Cast bar disappeared early: don't wait for the old forecast to time out.</summary>
    public void Absent(string by, double now, bool dead = false)
    {
        if (casts.TryGetValue(by, out var c) && (dead || c.EndsAt > now + 0.6)) casts.Remove(by);
    }

    private static bool BeforeImpact(HealState s, HealMember m, Cast c, double now)
    {
        var horizon = Math.Max(0, c.EndsAt - now) + Shows;
        bool Before(IncomingHit h) => h.In > 0 && h.In <= horizon;
        // Normal incoming damage (timeline or learned cast) uses the existing weight threshold.
        if (s.Incoming.Any(h => Before(h) && h.Weight >= HealPlanner.HitMinWeight &&
            (h.Targets.Count > 0 ? h.Targets.Contains(m.Key) : !h.Buster || m.Role == HealRole.Tank))) return false;
        // HitWatch.Aimed already identifies a worthwhile buster on a known tank, including a boss's
        // first-seen cast with zero learned weight and no Incoming row. Its impact still comes first.
        // Do not extend this uncertainty to other recipients of an AoE heal.
        return !s.Aimed.Any(h => Before(h) && h.Buster && h.Targets.Contains(m.Key));
    }

    /// <summary>Count them into the state (before HealCredits). What they were, for the log.</summary>
    public string Apply(HealState s, HealKitDef kit, double now)
    {
        // Gone from the cast bar well before its end: moved or interrupted, nothing lands.
        foreach (var k in casts.Where(c => now > c.Value.EndsAt + Shows || (c.Value.SeenAt < now - 0.4 && c.Value.EndsAt - c.Value.SeenAt > 0.6)).Select(c => c.Key).ToList()) casts.Remove(k);
        var seen = new List<string>();
        var add = new Dictionary<HealMember, double>();
        foreach (var (by, c) in casts)
            foreach (var m in s.Members)
            {
                if (m.Dead || !c.On.TryGetValue(m.Key, out var from) || m.Frac < kit.Rules.Emergency || !BeforeImpact(s, m, c, now)) continue;
                // The cast may already be showing partly or somebody else healed them. Only count
                // the still-missing portion once its cast ends; unknown overheal counts as zero.
                var pending = now > c.EndsAt ? Math.Max(0, c.Hp - Math.Max(0, m.Hp - from)) : c.Hp;
                if (pending <= 0) continue;
                add[m] = add.GetValueOrDefault(m) + pending;
                if (!seen.Contains($"{c.Display} {c.Name}")) seen.Add($"{c.Display} {c.Name}");
            }
        foreach (var (m, hp) in add) m.Hp = Math.Min(m.MaxHp, m.Hp + hp);
        return string.Join(", ", seen);
    }

    public void Clear() => casts.Clear();
}
