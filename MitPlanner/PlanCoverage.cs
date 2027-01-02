using System;
using System.Collections.Generic;
using System.Linq;

namespace MitPlanner;

/// <summary>Conservative observable proof a completed healer plan press still covers all known
/// recipients through its hit. Unknown status or recipient is not proof or a guarantee of survival.</summary>
public static class PlanCoverage
{
    public static bool KnownProtection(uint action) => Effects(action).Length > 0;
    public static bool MatchesEffect(uint action,string status) => Effects(action).Contains(status,StringComparer.OrdinalIgnoreCase);

    private static string[] Effects(uint action) => action switch
    {
        16536 => new[] { "Temperance" },
        7432 => new[] { "Divine Benison" },
        25861 => new[] { "Aquaveil" },
        185 or 186 => new[] { "Galvanize" },
        188 => new[] { "Sacred Soil" },
        16538 => new[] { "Fey Illumination" },
        25867 => new[] { "Protraction" },
        25868 => new[] { "Desperate Measures" },
        3613 => new[] { "Collective Unconscious" },
        37031 => new[] { "Sun Sign" },
        25873 => new[] { "Exaltation" },
        16556 => new[] { "Intersection" },
        24298 => new[] { "Kerachole" },
        24310 => new[] { "Holos" },
        24311 => new[] { "Panhaima" },
        24305 => new[] { "Haima" },
        24303 => new[] { "Taurochole" },
        24291 => new[] { "Eukrasian Diagnosis" },
        24292 => new[] { "Eukrasian Prognosis" },
        _ => Array.Empty<string>(), // no speculative coverage from healing, regenerations or unknown effects
    };

    /// <summary>Return the actual still-lasting observed effect name, never a planned action name.</summary>
    public static string? ObservedEffect(uint action, bool done, float secondsToHit, IEnumerable<(string Name, float Left)> statuses)
    {
        var names = Effects(action);
        if (!done || secondsToHit < 0 || names.Length == 0) return null;
        return statuses.Where(s => s.Left > secondsToHit && names.Contains(s.Name, StringComparer.OrdinalIgnoreCase))
            .Select(s => s.Name).FirstOrDefault();
    }

    public static bool Confirmed(uint action, bool done, float secondsToHit,
        IEnumerable<IEnumerable<(string Name, float Left)>> observed)
    {
        var members = observed.ToList();
        return members.Count > 0 && members.All(statuses => ObservedEffect(action, done, secondsToHit, statuses) != null);
    }
}
