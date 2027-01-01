using System.IO;
using CombatPilot.Engine;

namespace CombatPilot.Sim;

/// <summary>When Sprint goes out to get you out of an AoE (part of <c>check</c>).</summary>
public static class SprintCases
{
    public static bool Run(TextWriter o)
    {
        var fails = 0;
        void Is(string name, double distance, double? left, SprintEscape.Verdict want, bool ready = true, double? planned = null, bool moving = false)
        {
            var (got, why) = SprintEscape.Decide(distance, 6, left, moving, ready, planned);
            var ok = got == want;
            o.WriteLine($"  {(ok ? "ok  " : "FAIL")} sprint case: {name}{(ok ? "" : $" (got: {got}, {why})")}");
            if (!ok) fails++;
        }
        Is("plenty of time", 8, 4, SprintEscape.Verdict.Walk);
        Is("walking is too slow, Sprint makes it", 12, 2.2, SprintEscape.Verdict.Sprint);
        Is("not even Sprint", 20, 2, SprintEscape.Verdict.TooLate);
        Is("BossMod gives no time", 12, null, SprintEscape.Verdict.Unknown);
        Is("already going off", 12, 0, SprintEscape.Verdict.Unknown);
        Is("the plan wants it soon", 12, 2.2, SprintEscape.Verdict.Held, planned: 40);
        Is("the plan wants it after it's back", 12, 2.2, SprintEscape.Verdict.Sprint, planned: 75);
        Is("on cooldown", 12, 2.2, SprintEscape.Verdict.NotReady, ready: false);
        Is("already on the way, walking makes it", 9, 2.1, SprintEscape.Verdict.Walk, moving: true);
        return fails > 0;
    }
}
