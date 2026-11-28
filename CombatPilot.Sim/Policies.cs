using System;
using System.Collections.Generic;
using System.Linq;
using CombatPilot.Jobs;
using SimState = CombatPilot.Engine.Sim;

namespace CombatPilot.Sim;

/// <summary>
/// Fixed priority rotations (the way RSR and the guides write them), used as references: the
/// simulator scores them on the same model as the planner. If a reference beats the planner, the
/// planner's search is what's missing; if the planner can't be matched by a published rotation,
/// the model is suspect.
/// </summary>
public static class Policies
{
    public static Func<SimState, bool, string?>? For(string job, JobBinding b) => job switch
    {
        "NIN" => (w, gcd) => BalanceNin(w, gcd, b),
        _ => null,
    };

    private static bool Has(SimState w, string s) => w.Statuses.TryGetValue(s, out var v) && v.Until > w.T && v.Stacks > 0;
    private static double Left(SimState w, string s) => w.Statuses.TryGetValue(s, out var v) && v.Until > w.T ? v.Until - w.T : 0;
    private static int Stacks(SimState w, string s) => Has(w, s) ? w.Statuses[s].Stacks : 0;

    /// <summary>Seconds until the action's cooldown has a charge (0 = ready).</summary>
    private static double ReadyIn(SimState w, JobBinding b, string a) =>
        b.ByName.TryGetValue(a, out var x) && x.CooldownGroup >= 0 && w.Cd.TryGetValue(x.CooldownGroup, out var c) && c.Charges == 0 ? c.NextChargeIn : 0;

    private static (int Charges, double Next) Charges(SimState w, JobBinding b, string a) =>
        b.ByName.TryGetValue(a, out var x) && w.Cd.TryGetValue(x.CooldownGroup, out var c) ? (c.Charges, c.NextChargeIn) : (0, 99);

    /// <summary>The Balance's Ninja basic guide (7.05), single target, as a priority list.</summary>
    private static string? BalanceNin(SimState w, bool gcd, JobBinding b)
    {
        var inKb = Has(w, "Kunai's Bane");
        var kbIn = ReadyIn(w, b, "Kunai's Bane");
        var (mudra, nextMudra) = Charges(w, b, "Ten");
        var kaz = Stacks(w, "Kazematoi");
        if (gcd)
        {
            // Kassatsu's Hyosho inside Kunai's Bane (or before Kassatsu runs out).
            if (Has(w, "Kassatsu") && (inKb || Left(w, "Kassatsu") < 3)) return "Hyosho Ranryu";
            if (inKb)
            {
                if (mudra > 0 && Left(w, "Kunai's Bane") > 2.6) return "Raiton";
                if (ReadyIn(w, b, "Ten Chi Jin") == 0 && !Has(w, "Kassatsu") && Left(w, "Kunai's Bane") > 3.1) return "Ten Chi Jin";
            }
            // Raiju before the next melee GCD drops it.
            if (Has(w, "Raiju Ready")) return "Fleeting Raiju";
            // Phantom Kamaitachi in the window, or before it runs out.
            if (Has(w, "Phantom Kamaitachi Ready") && (inKb || Left(w, "Phantom Kamaitachi Ready") < 6)) return "Phantom Kamaitachi";
            // Suiton for the next Kunai's Bane (prepare when it's under ~20 s away).
            if (!Has(w, "Shadow Walker") && !inKb && kbIn < 18 && mudra > 0 && !Has(w, "Kassatsu")) return "Suiton";
            // Outside the window, Raiton only to avoid sitting at 2 charges until the window.
            if (!inKb && mudra > 0 && (mudra == 2 || nextMudra < 2.5) && kbIn > 24 && !(mudra == 1 && kbIn < 40)) return "Raiton";
            // Combo, Kazematoi: build before the window, spend in it, never overcap.
            if (w.Combo == "Gust Slash" && w.ComboUntil > w.T)
            {
                if (kaz >= 4) return "Aeolian Edge";
                if (kaz == 0) return "Armor Crush";
                if (!inKb && kaz <= 2 && kbIn < 20) return "Armor Crush";
                return "Aeolian Edge";
            }
            if (w.Combo == "Spinning Edge" && w.ComboUntil > w.T) return "Gust Slash";
            return "Spinning Edge";
        }
        // Weaves.
        if (ReadyIn(w, b, "Kunai's Bane") == 0 && Has(w, "Shadow Walker")) return "Kunai's Bane";
        if (ReadyIn(w, b, "Dokumori") == 0 && (inKb || kbIn < 4)) return "Dokumori";
        if (ReadyIn(w, b, "Kassatsu") == 0 && (inKb || (kbIn < 4 && Has(w, "Shadow Walker")))) return "Kassatsu";
        if (Has(w, "Tenri Jindo Ready")) return "Tenri Jindo";
        if (ReadyIn(w, b, "Dream Within a Dream") == 0 && (inKb || kbIn > 30)) return "Dream Within a Dream";
        if (ReadyIn(w, b, "Bunshin") == 0 && w.Gauge >= 50) return "Bunshin";
        if (Has(w, "Higi") && w.Gauge >= 50 && inKb) return "Zesho Meppo";
        if (Has(w, "Shadow Walker") && !inKb && kbIn > Left(w, "Shadow Walker") && ReadyIn(w, b, "Meisui") == 0) return "Meisui";
        if (w.Gauge >= 50 && (inKb || w.Gauge >= 85)) return Has(w, "Higi") && inKb ? "Zesho Meppo" : "Bhavacakra";
        return null;
    }
}
