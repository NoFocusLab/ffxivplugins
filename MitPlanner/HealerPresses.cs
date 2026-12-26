using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace MitPlanner;

/// <summary>One ability top healers press on a big hit. <paramref name="Share"/>: of the kills looked at.</summary>
public sealed record HealerPress(string Ability, bool Before, float Share);

/// <summary>
/// What top healers press around each big hit (healerpresses.json, built by tools/build_healer_presses.py from FFLogs top
/// kills), by territory, timeline line and job. Healer plans start from it. No game types: MitPlanner.Check links it.
/// </summary>
public sealed class HealerPresses
{
    public static readonly HealerPresses Empty = new();
    private readonly Dictionary<(uint Territory, string Abbr), List<(string Key, HealerPress[] Presses)>> moments = new();

    public IReadOnlyList<(string Key, HealerPress[] Presses)> For(uint territory, string abbr) =>
        moments.TryGetValue((territory, abbr), out var m) ? m : Array.Empty<(string, HealerPress[])>();

    public static HealerPresses Parse(string json)
    {
        var result = new HealerPresses();
        using var doc = JsonDocument.Parse(json);
        foreach (var fight in doc.RootElement.GetProperty("fights").EnumerateObject())
        {
            if (!uint.TryParse(fight.Name, out var territory)) continue;
            foreach (var m in fight.Value.GetProperty("moments").EnumerateArray())
                foreach (var job in m.GetProperty("jobs").EnumerateObject())
                {
                    if (!result.moments.TryGetValue((territory, job.Name), out var list))
                        result.moments[(territory, job.Name)] = list = new();
                    list.Add((m.GetProperty("key").GetString() ?? "", job.Value.GetProperty("press").EnumerateArray()
                        .Select(p => new HealerPress(p.GetProperty("ability").GetString() ?? "",
                            p.GetProperty("when").GetString() == "before", (float)p.GetProperty("share").GetDouble())).ToArray()));
                }
        }
        return result;
    }
}
