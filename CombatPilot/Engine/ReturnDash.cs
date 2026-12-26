using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using CombatPilot.Jobs;

namespace CombatPilot.Engine;

/// <summary>What the game and BossMod say about a dash back to the target right now.</summary>
public readonly record struct ReturnCheck(
    bool Melee,          // tank or melee DPS (others: only in the middle of a melee combo)
    double Toward,       // your own speed toward the target, y/s
    bool DangerKnown,    // BossMod is loaded and answered
    bool PathSafe,       // floor at the landing spot, and no danger zone on the way or around it
    bool MechanicAway,   // BossMod wants you somewhere that isn't at the target, or a special mechanic is close
    double? KnockIn);    // seconds until a knockback lands (null: none coming)

/// <summary>
/// Dash back (bar toggle): the job's dash to its target, with or without damage, to close the gap after a
/// mechanic. It only shortens a walk already under way: standing out or walking away means you, or BossMod,
/// want to be out there. This file has the rules; Pilot.DashBack reads the game and presses it.
/// </summary>
public sealed class ReturnDash
{
    /// <summary>Closer than this (ring to ring) the walk is as quick. [Assumption] about 0.5 s of running to melee range.</summary>
    public const double MinRing = 6;
    /// <summary>Slower than this toward the target isn't heading back; faster isn't walking (a pull, a dash).</summary>
    public const double MinToward = 2.5, MaxToward = 12;
    /// <summary>A knockback landing sooner than this: wherever you stand for it, stay.</summary>
    public const double KnockHold = 4;
    private const double Window = 0.3, MinSpan = 0.15;

    private readonly List<(double At, Vector3 Pos)> walk = new();

    /// <summary>Your position, every frame.</summary>
    public void Track(double now, Vector3 me)
    {
        if (walk.Count > 0 && now - walk[^1].At > Window) walk.Clear();
        walk.Add((now, me));
        walk.RemoveAll(w => now - w.At > Window);
    }

    /// <summary>Your own speed toward a spot over the last moment (the target's own movement doesn't count).</summary>
    public double Toward(Vector3 target)
    {
        if (walk.Count < 2 || walk[^1].At - walk[0].At is var span && span < MinSpan) return 0;
        var step = Flat(walk[^1].Pos - walk[0].Pos);
        var dir = Flat(target - walk[^1].Pos);
        return dir.Length() < 0.01f ? 0 : Vector2.Dot(step, Vector2.Normalize(dir)) / span;
    }

    private static Vector2 Flat(Vector3 v) => new(v.X, v.Z);

    /// <summary>The job's dash, when it could go out: known at this level, a charge up, affordable, target in its range.</summary>
    public static BoundAction? Ready(JobBinding job, GameState g) =>
        job.Def.Travel is { } t && job.ByName.TryGetValue(t.Action, out var a) && a.Def.MovesToTarget && !a.IsGcd &&
        g.InRange.Contains(a.Id) && a.Def.GaugeCost <= g.Gauge &&
        (a.CooldownGroup < 0 || !g.Cooldowns.TryGetValue(a.CooldownGroup, out var cd) || cd.Charges > 0) ? a : null;

    /// <summary>In a combo whose next step needs melee range (Red Mage after Enchanted Riposte).</summary>
    public static bool MidMelee(JobBinding job, GameState g) =>
        g.Combo != null && g.ComboRemaining > 0 &&
        job.Actions.Any(a => a.IsGcd && !a.Def.Ranged && !a.Def.RangedOk && a.Def.Follows(g.Combo));

    /// <summary>
    /// A melee GCD of a ranged job is ready but for the distance (job file "stepInFor": Red Mage with 50/50 mana,
    /// or partway through the combo). In the owner's Dec 26 run auto-move called 5-9 y from the boss "in range" for
    /// 60 s of a 10-minute fight with the combo ready.
    /// </summary>
    public static bool StepIn(JobBinding job, GameState g)
    {
        if (job.Def.StepInFor.Count == 0 || !g.HasTarget || !g.InCombat) return false;
        var now = Sim.From(g);
        return job.Def.StepInFor.Any(n => job.ByName.TryGetValue(n, out var a) && now.Allowed(a, job));
    }

    /// <summary>
    /// The GCD is ready and this is the plan for it: true when dashing first beats pressing it (nothing
    /// reaches, or only a plain ranged attack). Something worth more goes out first; the dash fits after it.
    /// </summary>
    public static bool BeforeGcd(BoundAction? planned, GameState g) =>
        planned == null || (planned.Def.Ranged && planned.Def.Requires.Count == 0 &&
                            !planned.Def.Boosts.Any(b => g.Statuses.ContainsKey(b.Status)));

    /// <summary>Why the dash waits (null: press it).</summary>
    public static string? Hold(JobBinding job, GameState g, ReturnCheck c)
    {
        if (!g.HasTarget || !g.InCombat || !g.TargetEngaged) return "no target in the fight";
        if (g.TargetRing < MinRing) return "close enough to walk";
        if (!c.Melee && !MidMelee(job, g)) return "not in a melee combo";
        if (c.Toward is < MinToward or > MaxToward) return "not walking back to the target";
        if (!c.DangerKnown) return "BossMod isn't loaded, AoEs unknown";
        if (c.MechanicAway) return "a mechanic wants you elsewhere";
        if (c.KnockIn < KnockHold) return "knockback coming";
        if (!c.PathSafe) return "AoE or no floor on the way";
        return null;
    }
}
