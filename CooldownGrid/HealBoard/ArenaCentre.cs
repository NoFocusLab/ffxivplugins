using System;
using System.IO;
using System.Numerics;
using System.Text.Json;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Ipc;

namespace CooldownGrid.HealBoard;

/// <summary>
/// Where "arena centre" is for ground heals, the same sources Mit Planner uses, best first:
///   1. BossMod Reborn's arena centre (IPC "BossMod.Hints.ArenaCenter"), trusted only once it has
///      been seen 7+ y from you this pull (without a real module BossMod reports a point near you).
///   2. The centre you saved in Mit Planner for this zone ("Set arena center here"), read from
///      Mit Planner's own settings file (read only; Cooldown Grid never writes it).
/// Nothing known: the caller falls back to the tank and labels it.
/// </summary>
public static class ArenaCentre
{
    private const float ProvenDistance = 7f;

    private static ICallGateSubscriber<Vector2>? bmCenter;
    private static ICallGateSubscriber<bool>? bmActive;
    private static Vector2? lastBm;
    private static bool bmTrusted;
    private static bool wasInCombat;
    private static uint lastTerritory;
    private static DateTime nextPoll = DateTime.MinValue;

    private static DateTime mitFileStamp = DateTime.MinValue;
    private static JsonElement? mitCentres;
    private static DateTime nextFileCheck = DateTime.MinValue;

    public static string Source { get; private set; } = "unknown";

    /// <summary>Call every frame (cheap: BossMod is polled 4 times a second).</summary>
    public static void Update()
    {
        var territory = (uint)Plugin.ClientState.TerritoryType;
        var inCombat = Plugin.Condition[ConditionFlag.InCombat];
        if (territory != lastTerritory || (inCombat && !wasInCombat))
        {
            bmTrusted = false;
            lastBm = null;
        }
        lastTerritory = territory;
        wasInCombat = inCombat;

        if (DateTime.UtcNow < nextPoll) return;
        nextPoll = DateTime.UtcNow.AddSeconds(0.25);
        lastBm = ReadBossMod();
        if (!bmTrusted && lastBm is { } c && Plugin.ObjectTable.LocalPlayer is { } me &&
            Vector2.Distance(c, new Vector2(me.Position.X, me.Position.Z)) > ProvenDistance)
            bmTrusted = true;
    }

    private static Vector2? ReadBossMod()
    {
        try
        {
            bmActive ??= Plugin.PluginInterface.GetIpcSubscriber<bool>("BossMod.HasActiveModule");
            bmCenter ??= Plugin.PluginInterface.GetIpcSubscriber<Vector2>("BossMod.Hints.ArenaCenter");
            if (!bmActive.InvokeFunc()) return null;
            var c = bmCenter.InvokeFunc();
            return c == Vector2.Zero ? null : c;
        }
        catch
        {
            return null;   // BossMod Reborn not loaded
        }
    }

    /// <summary>The arena centre, or null if nothing knows it. Height is yours (the game drops it to the floor).</summary>
    public static Vector3? Get()
    {
        var y = Plugin.ObjectTable.LocalPlayer?.Position.Y ?? 0f;
        if (bmTrusted && lastBm is { } c) { Source = "BossMod Reborn"; return new Vector3(c.X, y, c.Y); }
        if (MitPlannerSaved((uint)Plugin.ClientState.TerritoryType) is { } saved) { Source = "saved in Mit Planner"; return saved; }
        Source = "unknown";
        return null;
    }

    /// <summary>Mit Planner's saved centre for this zone: pluginConfigs/MitPlanner.json, "ArenaCenters".</summary>
    private static Vector3? MitPlannerSaved(uint territory)
    {
        try
        {
            if (DateTime.UtcNow >= nextFileCheck)
            {
                nextFileCheck = DateTime.UtcNow.AddSeconds(5);
                var dir = Directory.GetParent(Plugin.PluginInterface.GetPluginConfigDirectory())?.FullName;
                var path = dir == null ? null : Path.Combine(dir, "MitPlanner.json");
                if (path != null && File.Exists(path))
                {
                    var stamp = File.GetLastWriteTimeUtc(path);
                    if (stamp != mitFileStamp)
                    {
                        mitFileStamp = stamp;
                        using var doc = JsonDocument.Parse(File.ReadAllText(path));
                        mitCentres = doc.RootElement.TryGetProperty("ArenaCenters", out var ac) ? ac.Clone() : null;
                        Plugin.Log.Information($"[HealBoard] Read Mit Planner's saved arena centres ({Count(mitCentres)} zones).");
                    }
                }
                else mitCentres = null;
            }
            if (mitCentres is not { ValueKind: JsonValueKind.Object } all) return null;
            if (!all.TryGetProperty(territory.ToString(), out var p) || p.ValueKind != JsonValueKind.Object) return null;
            return new Vector3(Num(p, "X"), Num(p, "Y"), Num(p, "Z"));
        }
        catch (Exception e)
        {
            Plugin.Log.Warning($"[HealBoard] Couldn't read Mit Planner's saved arena centres: {e.Message}");
            nextFileCheck = DateTime.UtcNow.AddSeconds(60);
            return null;
        }
    }

    private static float Num(JsonElement p, string name) =>
        p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : 0f;

    private static int Count(JsonElement? e)
    {
        if (e is not { ValueKind: JsonValueKind.Object } o) return 0;
        var n = 0;
        foreach (var p in o.EnumerateObject()) if (uint.TryParse(p.Name, out _)) n++;
        return n;
    }
}
