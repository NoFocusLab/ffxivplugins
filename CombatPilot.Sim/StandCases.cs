using System;
using System.IO;
using System.Linq;
using System.Numerics;
using CombatPilot.Engine;

namespace CombatPilot.Sim;

/// <summary>Where auto-move stands around the target (part of <c>check</c>).</summary>
public static class StandCases
{
    public static bool Run(TextWriter o)
    {
        var fails = 0;
        void Is(string name, bool ok)
        {
            o.WriteLine($"  {(ok ? "ok  " : "FAIL")} stand case: {name}");
            if (!ok) fails++;
        }
        // Target of radius 3 at the centre, you 8 y south of it.
        var me = new Vector3(0, 0, -8);
        var ring = Enumerable.Range(0, 16).Select(i => Math.PI * i / 8)
            .Select(a => new Vector3(5.25f * (float)Math.Sin(a), 0, 5.25f * (float)Math.Cos(a))).ToList();
        bool Yes(Vector3 p) => true;
        bool No(Vector3 p) => false;

        foreach (var range in new[] { 1f, 2f, 3f })
            Is($"a {range:0} y target range has spots inside it", StandSpot.Radius(3, 1.75f, 0.5f, range) - 3 < range);
        Is("a 3 y range stands at the resting distance", Math.Abs(StandSpot.Radius(3, 1.75f, 0.5f, 3) - 5.25f) < 0.001f);
        Is("the nearest spot", StandSpot.Pick(ring, me, Yes, Yes, Yes, Yes) is { Spot.Z: < -5, LeftAnchor: false });
        Is("the anchor's side wins over the nearest", StandSpot.Pick(ring, me, Yes, p => p.Z > 0, Yes, Yes) is { Spot.Z: > 0, LeftAnchor: false });
        Is("an anchor out of reach gives way", StandSpot.Pick(ring, me, Yes, No, Yes, Yes) is { Spot.Z: < -5, LeftAnchor: true });
        Is("an AoE never gives way", StandSpot.Pick(ring, me, Yes, No, No, Yes) is { Spot: null });
        Is("an AoE on the way never gives way", StandSpot.Pick(ring, me, Yes, Yes, Yes, No) is { Spot: null });
        Is("says which rule turned the spots down",
            StandSpot.Pick(ring, me, Yes, Yes, p => p.Z > 0, No).Why is var why && why.Contains("in an AoE") && why.Contains("behind an AoE"));
        return fails > 0;
    }
}
