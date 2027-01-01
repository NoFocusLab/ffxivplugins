using System;
using System.Numerics;

namespace CombatPilot.Engine;

/// <summary>
/// Notices when something else (BossMod avoiding a gaze, or you) turns you away from the target while you
/// stand still, and holds our own turning and attacks for a moment, so they don't face you back into the gaze.
/// BossMod shares no gaze information with other plugins, so the turn itself is the sign.
/// </summary>
public sealed class TurnHold
{
    /// <summary>Seconds to stay turned away. BossMod turned 0.2 s before the gaze in the log this came from.</summary>
    public const double HoldSeconds = 0.7;
    private const float MinTurn = 45f, MinOff = 45f, StillYalms = 0.05f;
    private const double StillFor = 0.25, ActionTurn = 0.15;

    private Vector3 lastPos;
    private float lastRot;
    private double lastLock, movedAt = double.NegativeInfinity, actedAt = double.NegativeInfinity, until = double.NegativeInfinity;
    private bool seen;

    public bool Held(double now) => now < until;

    /// <summary>
    /// Every frame. <paramref name="offTarget"/>: degrees between where you face and the target (null: no target).
    /// <paramref name="animationLock"/>: a rise means an action just went out, and the game turns you for those
    /// (a heal on an ally). Returns true on the frame a hold starts.
    /// </summary>
    public bool Update(double now, Vector3 pos, float rotation, float? offTarget, double animationLock)
    {
        var turned = Degrees(rotation - lastRot);
        if (!seen || Vector3.Distance(pos, lastPos) > StillYalms) movedAt = now;
        if (animationLock > lastLock + 0.01) actedAt = now;
        var first = !seen;
        (seen, lastPos, lastRot, lastLock) = (true, pos, rotation, animationLock);
        if (first || offTarget is not { } off || turned < MinTurn || off < MinOff) return false;
        if (now - movedAt < StillFor || now - actedAt < ActionTurn) return false;
        until = now + HoldSeconds;
        return true;
    }

    private static float Degrees(float radians)
    {
        var d = MathF.Abs(radians) % (2 * MathF.PI);
        return (d > MathF.PI ? 2 * MathF.PI - d : d) * 180f / MathF.PI;
    }
}
