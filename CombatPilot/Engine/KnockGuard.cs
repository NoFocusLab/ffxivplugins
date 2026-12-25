using System;
using System.Collections.Generic;
using System.Linq;

namespace CombatPilot.Engine;

// Surecast / Arm's Length against knockbacks. Pure code, no game access: the simulator's check runs the same rules.

/// <summary>
/// When to press knockback immunity (the owner, Dec 24): for a single knockback, or for a chain when one press covers it all.
/// A longer chain: the first one is taken on purpose, to get into position, then one press covers the rest, if it can.
/// Checked against the last boss of Thaleia (0, 2.9 and 6.0 s; a Samurai did exactly this).
/// </summary>
public sealed class KnockGuard
{
    /// <summary>How long Surecast and Arm's Length last (s): measured in the owner's Dec 24 recording.</summary>
    public const double Lasts = 6;
    /// <summary>The press must be out this long (s) before the hit to count, and the last hit this long before it ends.</summary>
    public const double Lead = 0.4, Tail = 0.4;
    /// <summary>Pressed at most this long (s) ahead: always one weave slot in it, and a boss that dies first costs nothing.</summary>
    public const double Early = 3.5;
    /// <summary>Knockbacks closer than this (s) are one; further apart than <see cref="Lasts"/> they aren't a chain.</summary>
    public const double Same = 0.5;

    private readonly List<double> taken = new();
    private List<double> due = new();

    /// <summary>What <see cref="Press"/> decided last (log, status).</summary>
    public string Why { get; private set; } = "";

    /// <param name="hits">When each knockback now being cast lands (s, on the same clock as <paramref name="now"/>).</param>
    /// <param name="ready">Surecast / Arm's Length can be pressed.</param>
    /// <returns>Press now.</returns>
    public bool Press(IEnumerable<double> hits, double now, bool ready)
    {
        // What was due and has landed since: taken (a cast that was interrupted isn't).
        foreach (var d in due.Where(d => d <= now && !taken.Any(t => Math.Abs(t - d) < Same))) taken.Add(d);
        taken.RemoveAll(t => now - t > 2 * Lasts);
        // The cast bar ends a moment before the push: still due until then.
        var pushing = due.Where(d => d > now && d - now < 0.6).ToList();
        due = new();
        foreach (var h in hits.Concat(pushing).OrderBy(h => h))
            if (h > now && (due.Count == 0 || h - due[^1] >= Same)) due.Add(h);
        if (due.Count == 0) { Why = ""; return false; }

        // The chain the next one belongs to: before it, those already taken; after it, those still to come.
        var chain = new List<double> { due[0] };
        foreach (var h in due.Skip(1)) if (h - chain[^1] <= Lasts) chain.Add(h); else break;
        var before = 0;
        var at = due[0];
        foreach (var t in taken.OrderByDescending(t => t)) if (at - t <= Lasts) { before++; at = t; } else break;

        var first = due[0] - now;
        var last = chain[^1] - now;
        var span = chain[^1] - chain[0];
        if (span > Lasts - Lead - Tail)
        {
            Why = before == 0 ? $"{chain.Count} knockbacks over {span:0.0} s: one press can't cover them, taking the first" : "too many knockbacks for one press";
            return false;
        }
        if (before > 1) { Why = "too many knockbacks for one press"; return false; }
        if (!ready) { Why = "on cooldown"; return false; }
        if (first < Lead || first > Early || last > Lasts - Tail) { Why = $"knockback in {first:0.0} s"; return false; }
        Why = (chain.Count == 1 ? "knockback" : $"{chain.Count} knockbacks") + $" in {first:0.0} s" + (before == 1 ? ", after taking the first" : "");
        return true;
    }

    public void Clear() { taken.Clear(); due.Clear(); Why = ""; }

    /// <summary>The list of casts (knockbacks.txt): an id, or "-id" for one that ignores immunity.</summary>
    public static (HashSet<uint> Pushes, HashSet<uint> Ignores) Parse(string text)
    {
        var pushes = new HashSet<uint>();
        var ignores = new HashSet<uint>();
        foreach (var line in text.Split('\n'))
        {
            if (line.StartsWith('#')) continue;
            foreach (var w in line.Split(new[] { ' ', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                if (w[0] == '-') { if (uint.TryParse(w.AsSpan(1), out var i)) ignores.Add(i); }
                else if (uint.TryParse(w, out var p)) pushes.Add(p);
        }
        return (pushes, ignores);
    }

    /// <summary>A knockback ground marker, by its file name ("nockback_omen02t", "m0532_hukitobashi_o0w").</summary>
    public static bool IsMarker(string omen) =>
        omen.Contains("nockback", StringComparison.OrdinalIgnoreCase) || omen.Contains("hukitobashi", StringComparison.OrdinalIgnoreCase);
}
