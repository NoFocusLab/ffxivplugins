using System;
using System.IO;
using System.Numerics;
using CombatPilot.Engine;

namespace CombatPilot.Sim;

/// <summary>When a turn away from the target holds attacks (part of <c>check</c>).</summary>
public static class TurnCases
{
    public static bool Run(TextWriter o)
    {
        var fails = 0;
        void Is(string name, bool got, bool want)
        {
            o.WriteLine($"  {(got == want ? "ok  " : "FAIL")} turn case: {name}");
            if (got != want) fails++;
        }
        // Standing at the Eighth Circle's gaze (Dec 26 log): facing -1.814, then 2.205 (130 degrees off).
        var at = new Vector3(108.006f, 0, 101.985f);
        TurnHold Standing(double seconds = 1)
        {
            var h = new TurnHold();
            for (var t = 0.0; t < seconds; t += 0.02) h.Update(t, at, -1.814f, 0, 0);
            return h;
        }
        var gaze = Standing();
        Is("turned away while standing still", gaze.Update(1.02, at, 2.205f, 130, 0), true);
        Is("held through the gaze 0.2 s later", gaze.Held(1.22), true);
        Is("released after", gaze.Held(1.02 + TurnHold.HoldSeconds + 0.01), false);
        Is("turned towards the target", Standing().Update(1.02, at, 2.205f, 0, 0), false);
        Is("a small turn", Standing().Update(1.02, at, -1.5f, 60, 0), false);
        Is("no target", Standing().Update(1.02, at, 2.205f, null, 0), false);
        Is("walking away", Standing().Update(1.02, at + new Vector3(0.2f, 0, 0), 2.205f, 130, 0), false);
        Is("just stopped walking", Standing(0.1).Update(0.12, at, 2.205f, 130, 0), false);
        Is("a heal on an ally turned you", Standing().Update(1.02, at, 2.205f, 130, 0.6), false);
        var wrap = new TurnHold();
        for (var t = 0.0; t < 1; t += 0.02) wrap.Update(t, at, 3.13f, 50, 0);
        Is("facing across the +/-180 line isn't a turn", wrap.Update(1.02, at, -3.13f, 51, 0), false);
        return fails > 0;
    }
}
