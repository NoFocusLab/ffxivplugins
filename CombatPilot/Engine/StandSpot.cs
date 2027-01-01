using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace CombatPilot.Engine;

/// <summary>What auto-move worked out about the spots around the target.</summary>
public readonly record struct SpotPick(
    Vector3? Spot,
    bool LeftAnchor,   // no spot kept your distance to the anchor, so that rule was dropped
    string Why);       // no spot: how many each rule turned down

/// <summary>
/// The rules auto-move picks a spot by (no game calls, so the simulator checks them). In the owner's Dec 26
/// runs a melee stood 1-4 y out of reach for up to 10 s with safe ground under them: no spot passed.
/// </summary>
public static class StandSpot
{
    /// <summary>
    /// How far from the target's centre to stand: its ring plus the resting distance (and your own radius),
    /// never past your target range. A range under 2.25 y used to put every melee spot outside its own rule.
    /// </summary>
    public static float Radius(float targetRadius, float stand, float ownRadius, float targetRange) =>
        targetRadius + Math.Min(stand + ownRadius, targetRange - 0.05f);

    /// <summary>
    /// The nearest spot to you that passes. The anchor distance gives way when it leaves no spot at all
    /// (the anchor is off on something else): being on the target counts for more. Safety never does.
    /// </summary>
    public static SpotPick Pick(IEnumerable<Vector3> spots, Vector3 me, Func<Vector3, bool> inRange,
        Func<Vector3, bool> nearAnchor, Func<Vector3, bool> safeSpot, Func<Vector3, bool> safeWay)
    {
        Vector3? best = null, loose = null;
        int total = 0, far = 0, unsafeSpot = 0, unsafeWay = 0;
        foreach (var p in spots.OrderBy(p => Vector2.Distance(new(p.X, p.Z), new(me.X, me.Z))))
        {
            total++;
            if (!inRange(p)) { far++; continue; }
            if (!safeSpot(p)) { unsafeSpot++; continue; }
            if (!safeWay(p)) { unsafeWay++; continue; }
            if (nearAnchor(p)) { best = p; break; }
            loose ??= p;
        }
        if (best != null) return new(best, false, "");
        if (loose != null) return new(loose, true, "");
        var why = new List<string>();
        if (far > 0) why.Add($"{far} past target range");
        if (unsafeSpot > 0) why.Add($"{unsafeSpot} in an AoE or off the floor");
        if (unsafeWay > 0) why.Add($"{unsafeWay} behind an AoE");
        return new(null, false, $"{total} spots: {string.Join(", ", why)}");
    }
}
