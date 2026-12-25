using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace CombatPilot.Engine;

/// <summary>
/// Dancer: choose and keep a dance partner (Closed Position).
/// - By job order (Configuration.DancePartnerPriority: Viper first).
/// - Or, with "follow damage" on, whoever has done at least DancePartnerMargin (5%) more damage than
///   every other party DPS over the last DancePartnerWindow (45 s, so a burst window alone doesn't
///   decide it). Damage comes from Combat Recorder's meter (IPC "CombatRecorder.Damage").
/// Out of combat it partners the best by job order; in combat it only switches for the damage rule
/// (at most once a minute) or when the partner is gone (dead, left, out of range).
/// </summary>
public sealed unsafe class DancePartner
{
    private const uint ClosedPosition = 16006, Ending = 18073;
    private const float Range = 30f;
    private readonly Configuration config;
    private readonly Dictionary<uint, List<(DateTime At, double Damage)>> samples = new();
    private DateTime lastSample = DateTime.MinValue, lastPress = DateTime.MinValue, lastSwitch = DateTime.MinValue;
    private uint pendingPartner;
    public string Status { get; private set; } = "";

    public DancePartner(Configuration config) { this.config = config; }

    /// <summary>Returns true if it pressed something this frame.</summary>
    public bool Update(IPlayerCharacter me, bool inCombat, double gcdRemaining, Action<string> note)
    {
        if (!config.DancePartnerAuto || me.ClassJob.RowId != 38 || me.Level < 60) return false;
        if (!inCombat) samples.Clear();
        else Sample();

        var party = Plugin.PartyList.Select(p => p.GameObject).OfType<IBattleChara>()
            .Where(c => c.EntityId != me.EntityId && !c.IsDead && Vector(me, c) <= Range).ToList();
        if (party.Count == 0) { Status = "no party member in range"; return false; }

        var current = party.FirstOrDefault(c => c.StatusList.Any(s => s.StatusId is 1824 or 2027 && s.SourceId == me.EntityId));
        var hasClosed = me.StatusList.Any(s => s.StatusId is 1823 or 2026);
        var (best, why) = Choose(party);
        Status = current == null ? $"partner: none (best {Name(best)}, {why})" : $"partner: {Name(current)} (best {Name(best)}, {why})";

        if ((DateTime.UtcNow - lastPress).TotalSeconds < 1.5) return false;
        // Only between GCDs in combat (it's an oGCD); any time out of combat.
        if (inCombat && gcdRemaining < 0.8) return false;
        var am = ActionManager.Instance();
        if (am == null) return false;

        if (!hasClosed)
        {
            var target = pendingPartner != 0 ? party.FirstOrDefault(c => c.EntityId == pendingPartner) ?? best : best;
            if (am->GetActionStatus(ActionType.Action, ClosedPosition, target.GameObjectId) != 0) return false;
            lastPress = DateTime.UtcNow;
            if (!am->UseAction(ActionType.Action, ClosedPosition, target.GameObjectId)) return false;
            pendingPartner = 0;
            note($"dance partner: {Name(target)} ({why})");
            return true;
        }
        if (current == null || current.EntityId == best.EntityId) return false;
        // Switch: out of combat for the job order; in combat only for the damage rule, once a minute.
        var damageSwitch = why.StartsWith("damage");
        if (inCombat && (!damageSwitch || (DateTime.UtcNow - lastSwitch).TotalSeconds < 60)) return false;
        if (am->GetActionStatus(ActionType.Action, Ending, 0xE000_0000) != 0) return false;
        lastPress = lastSwitch = DateTime.UtcNow;
        if (!am->UseAction(ActionType.Action, Ending, 0xE000_0000)) return false;
        pendingPartner = best.EntityId;
        note($"dance partner: ending {Name(current)} for {Name(best)} ({why})");
        return true;
    }

    private (IBattleChara Best, string Why) Choose(List<IBattleChara> party)
    {
        if (config.DancePartnerFollowDamage)
        {
            var dps = party.Where(c => Role(c) == "dps").Select(c => (c, Dps(c.EntityId))).Where(x => x.Item2 > 0).OrderByDescending(x => x.Item2).ToList();
            if (dps.Count >= 2 && dps[0].Item2 >= dps[1].Item2 * (1 + config.DancePartnerMargin))
                return (dps[0].c, $"damage: {dps[0].Item2 / Math.Max(1, dps[1].Item2) - 1:P0} ahead over {config.DancePartnerWindow:0} s");
        }
        var order = config.DancePartnerPriority;
        var pick = party.OrderBy(c => { var i = order.IndexOf(Abbr(c)); return i < 0 ? 99 : i; }).First();
        return (pick, "job order");
    }

    /// <summary>Damage per second over the window, or 0 without a full window of samples.</summary>
    private double Dps(uint id)
    {
        if (!samples.TryGetValue(id, out var list) || list.Count < 2) return 0;
        var now = list[^1];
        var from = list.LastOrDefault(s => (now.At - s.At).TotalSeconds >= config.DancePartnerWindow);
        if (from.At == default) return 0;
        return (now.Damage - from.Damage) / Math.Max(1, (now.At - from.At).TotalSeconds);
    }

    private void Sample()
    {
        if ((DateTime.UtcNow - lastSample).TotalSeconds < 3) return;
        lastSample = DateTime.UtcNow;
        try
        {
            var ipc = Plugin.PluginInterface.GetIpcSubscriber<uint, double[]>("CombatRecorder.Damage");
            foreach (var p in Plugin.PartyList)
            {
                var id = p.EntityId;
                if (ipc.InvokeFunc(id) is not { Length: 2 } d) continue;
                if (!samples.TryGetValue(id, out var list)) samples[id] = list = new();
                list.Add((DateTime.UtcNow, d[0]));
                list.RemoveAll(s => (DateTime.UtcNow - s.At).TotalSeconds > config.DancePartnerWindow * 3);
            }
        }
        catch (Exception) { /* Combat Recorder not loaded: job order only */ }
    }

    private static float Vector(IGameObject a, IGameObject b) =>
        System.Numerics.Vector3.Distance(a.Position, b.Position) - b.HitboxRadius;

    private static string Abbr(IBattleChara c) => c.ClassJob.ValueNullable?.Abbreviation.ExtractText() ?? "";
    private static string Name(IBattleChara c) => $"{c.Name.TextValue} ({Abbr(c)})";

    private static string Role(IBattleChara c) => (c.ClassJob.ValueNullable?.Role ?? 0) switch
    {
        1 => "tank",
        4 => "healer",
        _ => "dps",
    };
}
