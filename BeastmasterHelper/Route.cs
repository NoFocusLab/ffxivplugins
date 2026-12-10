using System;
using System.Collections.Generic;
using System.Text.Json;

namespace BeastmasterHelper;

/// <summary>
/// One beast to capture: the monster's in-game name, which Master's Bestiary entry it fills (XBMPet row),
/// where it lives (territory, map coordinates and the world X/Z they convert to) and its level.
/// Order follows the Beastmaster quests' own levelling tour (Questionable's "The Wilds Call" notes).
/// Positions: Teamcraft's monster spawns, or Icy Veins' bestiary where Teamcraft has none (Central Shroud).
/// </summary>
public sealed class RouteStop
{
    public string Name { get; set; } = "";
    public uint Pet { get; set; }
    public uint Territory { get; set; }
    public string Zone { get; set; } = "";
    public uint Map { get; set; }
    public float MapX { get; set; }
    public float MapY { get; set; }
    public float WorldX { get; set; }
    public float WorldZ { get; set; }
    public int Level { get; set; }
    public string Source { get; set; } = "";
}

public static class Route
{
    public static List<RouteStop> Load() => Read("BeastmasterHelper.Data.BeastRoute.json");

    /// <summary>One levelling spot per level (mobs 0-3 below it), from Teamcraft's spawn data.</summary>
    public static List<RouteStop> LoadGrindSpots() => Read("BeastmasterHelper.Data.GrindSpots.json");

    private static List<RouteStop> Read(string name)
    {
        try
        {
            using var s = typeof(Route).Assembly.GetManifestResourceStream(name);
            if (s == null) return new();
            return JsonSerializer.Deserialize<List<RouteStop>>(s, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Beastmaster Helper: couldn't read the route");
            return new();
        }
    }
}
