using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel.Sheets;

namespace CombatPilot.Engine.Healing;

/// <summary>
/// What the heal rules need from the running game: your stats (heal sizes) and which cooldowns Mit Planner's plan
/// still needs. Shared: Combat Pilot's shadow log and Cooldown Grid's Heal Board both compile this file, so
/// they size heals and hold cooldowns the same way.
/// </summary>
public static unsafe class HealGame
{
    private static HealStats? stats;
    private static DateTime statsAt = DateTime.MinValue;

    /// <summary>
    /// Your Mind, Determination and weapon damage as they count now (level and item level sync included), or null
    /// when they can't be read. A duty that lists no item level syncs gear to the level's own cap (ParamGrow: 130 at
    /// level 50, 400 at 70).
    /// </summary>
    /// <param name="level">Your level now (synced).</param>
    public static HealStats? Stats(IDataManager data, int level)
    {
        if ((DateTime.UtcNow - statsAt).TotalSeconds < 1) return stats;
        statsAt = DateTime.UtcNow;
        stats = null;
        var ps = PlayerState.Instance();
        var inv = InventoryManager.Instance();
        if (ps == null || inv == null) return null;
        var gear = inv->GetInventoryContainer(InventoryType.EquippedItems);
        var weapon = gear == null ? null : gear->GetInventorySlot(0);
        if (weapon == null || weapon->ItemId == 0) return null;
        double wd = InventoryItem.GetParameterValue(13, weapon, true, true, false, false);
        // A failed item lookup returns -1, which reads as 4294967295 (seen in Combat Recorder's logs). No weapon is
        // near 1000, so treat it as unreadable rather than size heals from it.
        if (wd > 1000) return null;
        var gm = GameMain.Instance();
        var duty = gm == null ? 0u : gm->CurrentContentFinderConditionId;
        var sync = duty == 0 ? 0u : data.GetExcelSheet<ContentFinderCondition>().GetRowOrDefault(duty)?.ItemLevelSync ?? 0u;
        if (sync == 0 && ps->IsLevelSynced) sync = data.GetExcelSheet<ParamGrow>().GetRowOrDefault((uint)level)?.ItemLevelSync ?? 0u;
        if (sync > 0)
        {
            if (data.GetExcelSheet<ItemLevel>().GetRowOrDefault(sync) is not { } cap) return null;
            wd = Math.Min(wd, cap.MagicalDamage);
        }
        else if (ps->IsLevelSynced) return null;
        if (wd <= 0) return null;
        return stats = new HealStats(ps->Attributes[5], ps->Attributes[44], wd);
    }

    private static ICallGateSubscriber<float[]>? plannedIpc;
    private static List<PlannedUse> planned = new();
    private static DateTime plannedAt = DateTime.MinValue;

    /// <summary>Cooldowns Mit Planner's plan still has to press this fight (IPC "MitPlanner.PlannedUses"); empty: no plan running.</summary>
    public static List<PlannedUse> Planned(IDalamudPluginInterface pi)
    {
        if ((DateTime.UtcNow - plannedAt).TotalMilliseconds < 150) return planned;
        plannedAt = DateTime.UtcNow;
        planned = new();
        try
        {
            plannedIpc ??= pi.GetIpcSubscriber<float[]>("MitPlanner.PlannedUses");
            var a = plannedIpc.InvokeFunc();
            for (var i = 0; i + 1 < a.Length; i += 2) planned.Add(new PlannedUse((uint)a[i], a[i + 1]));
        }
        catch (Exception) { /* not loaded, or older than 0.12.3: nothing held */ }
        return planned;
    }

    /// <summary>
    /// Seconds until the planned use that pressing this heal now would leave without its cooldown (or its Lily,
    /// Aetherflow or Addersgall), or null when the plan isn't in the way.
    /// </summary>
    public static double? HeldFor(string action, HealKitDef? kit, List<PlannedUse> plan, Func<string, uint?> idOf, Func<string, double> gauge)
    {
        if (plan.Count == 0 || idOf(action) is not { } raw) return null;
        var am = ActionManager.Instance();
        if (am == null) return null;
        var id = am->GetAdjustedActionId(raw);
        var own = plan.Where(p => p.Id == raw || am->GetAdjustedActionId(p.Id) == id).Select(p => p.In).ToList();
        if (own.Count > 0)
        {
            var recast = ActionManager.GetAdjustedRecastTime(ActionType.Action, id) / 1000.0;
            var max = Math.Max(1, (int)ActionManager.GetMaxCharges(id, 0));
            if (recast > 3)
            {
                var active = am->IsRecastTimerActive(ActionType.Action, id);
                var elapsed = active ? am->GetRecastTimeElapsed(ActionType.Action, id) : 0;
                var charges = max > 1 ? (int)am->GetCurrentCharges(id) : active ? 0 : 1;
                if (CooldownReserve.Short(max, charges, recast, active ? recast - elapsed % recast : recast, false, own) is { } s) return s;
            }
        }
        // The same healing gauge: a Lustrate now can cost the Sacred Soil the plan needs.
        if (kit?.Entries.FirstOrDefault(e => e.Action == action)?.Gauge is not { } g || kit.Gauges.FirstOrDefault(x => x.Name == g) is not { } def) return null;
        var spenders = kit.Entries.Where(e => e.Gauge == g).Select(e => idOf(e.Action)).OfType<uint>().Select(x => am->GetAdjustedActionId(x)).ToHashSet();
        var uses = plan.Where(p => spenders.Contains(am->GetAdjustedActionId(p.Id))).Select(p => p.In).ToList();
        // The gauge's own timer isn't read: the next one counts as a full interval away (the safe side).
        return uses.Count == 0 ? null : CooldownReserve.Short(def.Max, (int)gauge(g), def.Every, def.Every, def.RefillAll, uses);
    }

    /// <summary>
    /// The plan needs the gauge a damage action (Energy Drain) would spend now, before it's back. In the owner's Dec 26 run the
    /// last Aetherflow went to Energy Drain half a second before a planned Sacred Soil.
    /// </summary>
    public static bool PlanNeedsGauge(HealKitDef kit, HealKeep keep, List<PlannedUse> plan, Func<string, uint?> idOf, Func<string, double> gauge, Func<string, double> readyIn)
    {
        if (plan.Count == 0 || keep.Gauge is not { } g || kit.Gauges.FirstOrDefault(x => x.Name == g) is not { } def) return false;
        var am = ActionManager.Instance();
        if (am == null) return false;
        var spenders = kit.Entries.Where(e => e.Gauge == g).Select(e => idOf(e.Action)).OfType<uint>().Select(x => am->GetAdjustedActionId(x)).ToHashSet();
        var uses = plan.Where(p => spenders.Contains(am->GetAdjustedActionId(p.Id))).Select(p => p.In).ToList();
        return CooldownReserve.ShortGauge(def, (int)gauge(g), keep.UnlessRefill != null ? readyIn(keep.UnlessRefill) : null, uses);
    }
}
