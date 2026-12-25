using System;
using System.Collections.Generic;
using System.Linq;
using CombatPilot.Engine.Healing;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Ipc;

namespace CooldownGrid.HealBoard;

/// <summary>One hit expected on a member within the look-ahead.</summary>
public readonly record struct ExpectedHit(float InSeconds, bool Buster, float Amount, bool TimingOnly, float Raw);

/// <summary>What a bar's incoming-damage strip shows.</summary>
public sealed class Forecast
{
    public float Expected;          // HP expected to be lost over the look-ahead (hits + steady damage)
    public float Steady;            // part of it from the rolling damage rate
    public List<ExpectedHit> Hits = new();
    public bool Lethal;             // HP drops to 0 at some point in the look-ahead, heals and shield counted
    public List<ExpectedHeal> Heals = new();
    public float HealTotal;         // HoT ticks + faerie over the look-ahead
    public float Shield;            // barrier on them now
    public float? ShieldEndsIn;     // when the first of their barriers runs out (null: lasts the look-ahead)
    public float MinHp;             // lowest HP (shield not counted) expected in the look-ahead
    public float LowestAt;          // when
}

/// <summary>
/// Expected damage on each party member over the next N seconds (Heal Board stage 2).
/// Bosses: busters and raid-wides from Mit Planner's running timeline (IPC "MitPlanner.UpcomingHits"),
/// each sized by its hit table (median share of max HP from FFLogs top kills) times the share usually taken after mitigation:
/// a hit the table doesn't know shows as timing only. Every fight, trash included: a rolling damage
/// rate per member from their HP drops over the last few seconds.
/// All of it is an [Estimate]: hit sizes assume the usual mitigation (low when nothing is up), and the
/// rolling rate is net of heals landing in the same window (low under heavy healing).
/// </summary>
public static class IncomingDamage
{
    /// <summary>[Estimate] Window for the rolling damage rate.</summary>
    private const float RateWindow = 4f;

    /// <summary>[Estimate] While a timeline runs, a single drop bigger than this share of max HP is a
    /// timeline hit, not steady damage, so it's kept out of the rate (it's already forecast by timing).</summary>
    private const float SpikeShare = 0.2f;

    /// <summary>[Estimate] Raw hit -> HP taken with usual mitigation (Combat Pilot's medians from top FFLogs healers).</summary>
    private static readonly HealRules Taken = new();

    private static ICallGateSubscriber<float[]>? upcomingIpc;
    private static float[] upcoming = Array.Empty<float>();
    private static DateTime nextPoll = DateTime.MinValue;
    private static bool loggedTimeline;

    private sealed class History
    {
        public uint LastHp;
        public readonly Queue<(DateTime At, uint Lost)> Drops = new();
    }

    private static readonly Dictionary<uint, History> histories = new();

    public static bool TimelineRunning => upcoming.Length > 0;

    /// <summary>Every frame while the board is wanted.</summary>
    public static void Update(IEnumerable<BoardMember> members)
    {
        var now = DateTime.UtcNow;
        if (now >= nextPoll)
        {
            nextPoll = now.AddSeconds(0.2);
            upcoming = Ask();
            if (upcoming.Length > 0 != loggedTimeline)
            {
                loggedTimeline = upcoming.Length > 0;
                Plugin.Log.Information(loggedTimeline
                    ? $"[HealBoard] Incoming: Mit Planner timeline hits in view ({upcoming.Length / 5} in the next 15 s)."
                    : "[HealBoard] Incoming: no Mit Planner timeline; rolling damage rate only.");
            }
        }

        if (!Plugin.Condition[ConditionFlag.InCombat])
        {
            histories.Clear();
            return;
        }
        foreach (var m in members)
        {
            if (m.MaxHp == 0) continue;
            if (!histories.TryGetValue(m.EntityId, out var h)) { histories[m.EntityId] = new History { LastHp = m.Hp }; continue; }
            if (m.Hp < h.LastHp)
            {
                var lost = h.LastHp - m.Hp;
                var spike = TimelineRunning && lost > m.MaxHp * SpikeShare;
                if (!spike && !m.Dead) h.Drops.Enqueue((now, lost));
            }
            h.LastHp = m.Hp;
            while (h.Drops.Count > 0 && (now - h.Drops.Peek().At).TotalSeconds > RateWindow) h.Drops.Dequeue();
        }
    }

    private static float[] Ask()
    {
        try
        {
            upcomingIpc ??= Plugin.PluginInterface.GetIpcSubscriber<float[]>("MitPlanner.UpcomingHits");
            return upcomingIpc.InvokeFunc() ?? Array.Empty<float>();
        }
        catch
        {
            return Array.Empty<float>();   // Mit Planner not loaded, or older than 0.12.2
        }
    }

    /// <summary>
    /// The forecast for one member over <paramref name="horizon"/> seconds.
    /// UpcomingHits rows: [seconds until it lands, kind (1 buster, 2 raid-wide/stack), raw share of max HP,
    /// how many it hit in the table (0 = not in the table: timing only), planned (unused here)].
    /// Busters land on the tank who's tanking; one the table saw hit 2+ players lands on both tanks.
    /// </summary>
    public static Forecast For(BoardMember m, bool mainTank, float horizon)
    {
        var f = new Forecast();
        if (m.Dead || m.MaxHp == 0) return f;

        for (var i = 0; i + 4 < upcoming.Length; i += 5)
        {
            var t = upcoming[i];
            if (t < 0 || t > horizon) continue;
            var buster = upcoming[i + 1] == 1;
            var targets = upcoming[i + 3];
            if (buster && !(mainTank || (m.IsTank && targets >= 2))) continue;
            var timingOnly = targets <= 0;
            // What usually lands, not the raw hit: Combat Pilot's taken shares (raw, over half the tank busters are
            // 100%+ of max HP, so "would die" showed on them whatever was up).
            var raw = timingOnly ? 0f : upcoming[i + 2] * m.MaxHp;
            var amount = raw * (float)(buster ? Taken.BusterTaken : Taken.RaidwideTaken);
            f.Hits.Add(new ExpectedHit(t, buster, amount, timingOnly, raw));
            f.Expected += amount;
        }

        if (histories.TryGetValue(m.EntityId, out var h) && h.Drops.Count > 0)
        {
            var rate = h.Drops.Sum(d => (float)d.Lost) / RateWindow;
            f.Steady = rate * horizon;
            f.Expected += f.Steady;
        }

        // Heals and shield (the owner, Dec 21): HoT ticks until they end, the faerie's Embrace, barrier until it runs out.
        var (heals, shieldEnds) = IncomingHeals.For(m, horizon);
        f.Heals = heals;
        f.HealTotal = heals.Sum(x => x.Amount);
        f.Shield = m.MaxHp * m.ShieldPercent / 100f;
        f.ShieldEndsIn = shieldEnds;
        Simulate(f, m, horizon, h != null && h.Drops.Count > 0 ? h.Drops.Sum(d => (float)d.Lost) / RateWindow : 0f);
        return f;
    }

    /// <summary>
    /// Step through the look-ahead (0.25 s steps): steady damage and hits come off the shield first while it
    /// lasts, then HP; HoT/faerie ticks add HP (capped at max). Records the lowest HP and whether it hits 0.
    /// </summary>
    private static void Simulate(Forecast f, BoardMember m, float horizon, float rate)
    {
        const float step = 0.25f;
        float hp = m.Hp, shield = f.Shield, maxHp = m.MaxHp;
        f.MinHp = hp;
        f.LowestAt = 0;
        var hits = f.Hits.Where(x => !x.TimingOnly).OrderBy(x => x.InSeconds).ToList();
        var nextHit = 0;
        for (var t = step; t <= horizon + 0.001f; t += step)
        {
            if (f.ShieldEndsIn is { } end && t >= end) shield = 0;
            var dmg = rate * step;
            while (nextHit < hits.Count && hits[nextHit].InSeconds <= t) dmg += hits[nextHit++].Amount;
            var absorbed = Math.Min(shield, dmg);
            shield -= absorbed;
            hp -= dmg - absorbed;
            foreach (var heal in f.Heals)
            {
                if (heal.Ticks == 0 || heal.Amount <= 0) continue;
                var tickAt = Math.Round(t / heal.Every) * heal.Every;
                if (Math.Abs(t - tickAt) < step / 2 && tickAt >= heal.Every && tickAt <= heal.EndsIn + 0.001f && tickAt / heal.Every <= heal.Ticks)
                    hp = Math.Min(maxHp, hp + heal.Amount / heal.Ticks);
            }
            if (hp < f.MinHp) { f.MinHp = hp; f.LowestAt = t; }
            if (hp <= 0) { f.Lethal = true; f.MinHp = 0; f.LowestAt = t; break; }
        }
    }

    public static string Describe(Forecast f, BoardMember m, float horizon)
    {
        if (f.Hits.Count == 0 && f.Steady <= 0 && f.Heals.Count == 0 && f.Shield <= 0) return $"Next {horizon:0} s: nothing expected.";
        var lines = new List<string>
        {
            f.Lethal ? $"Next {horizon:0} s [Estimate]: would die at about {f.LowestAt:0.0} s without another heal"
                     : $"Next {horizon:0} s [Estimate]: damage ~{Pct(f.Expected, m)}, heals ~{Pct(f.HealTotal, m)}; lowest ~{Pct(f.MinHp, m)} HP at {f.LowestAt:0.0} s",
        };
        foreach (var hit in f.Hits.OrderBy(x => x.InSeconds))
            lines.Add($"  {(hit.Buster ? "Tank buster" : "Raid-wide")} in {hit.InSeconds:0.0} s: " +
                      (hit.TimingOnly ? "size unknown (timing only)" : $"~{Pct(hit.Amount, m)} with usual mitigation ({Pct(hit.Raw, m)} with none)"));
        if (f.Steady > 0) lines.Add($"  Steady damage: ~{Pct(f.Steady, m)} (last {RateWindow:0} s)");
        if (f.Shield > 0) lines.Add($"  Shield {Pct(f.Shield, m)}{(f.ShieldEndsIn is { } se ? $", falls off in {se:0.0} s" : "")}");
        foreach (var heal in f.Heals)
            lines.Add(heal.SizeKnown
                ? $"  {heal.Name}: {heal.Ticks} tick{(heal.Ticks == 1 ? "" : "s")}, ~{Pct(heal.Amount, m)}{(heal.EndsIn < horizon - 0.01f ? $", ends in {heal.EndsIn:0.0} s" : "")}"
                : $"  {heal.Name}: HoT of unknown size, not counted");
        return string.Join("\n", lines);
    }

    private static string Pct(float amount, BoardMember m) => $"{amount / Math.Max(1, m.MaxHp) * 100:0}%";
}
