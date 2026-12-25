using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using CombatPilot.Jobs;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace CombatPilot.Engine;

public enum PartnerMode { JobOrder, Name }

/// <summary>Who an ally-targeted action (Dancer's Closed Position, Astrologian cards) goes on.</summary>
public sealed class PartnerRule
{
    public PartnerMode Mode { get; set; } = PartnerMode.JobOrder;
    /// <summary>For Name: the party member's name. If they're not there (dead, out of range), the job order is used.</summary>
    public string Name { get; set; } = "";
    /// <summary>
    /// Your own job order, best first; empty: the action's default (PartnerOrder.For). Kept empty by default, since
    /// loading the settings adds the saved list to whatever is here.
    /// </summary>
    public List<string> JobOrder { get; set; } = new();
}

public static unsafe class Partners
{
    /// <summary>
    /// The party member this action should go on now, or null if no one is reachable. With no one else alive
    /// nearby (solo), an action marked allySelfIfAlone goes on yourself; in a party it waits for someone in reach.
    /// </summary>
    public static IBattleChara? Pick(BoundAction a, PartnerRule rule, out string why)
    {
        why = "";
        var me = Plugin.ObjectTable.LocalPlayer;
        var am = ActionManager.Instance();
        if (me == null || am == null) { why = "not logged in"; return null; }
        var candidates = new List<(IBattleChara Who, PartnerCandidate Info)>();
        var alone = true;
        var buff = a.Def.Grants.FirstOrDefault(g => g.Status != null)?.Status;
        foreach (var m in Plugin.PartyList)
        {
            if (m.GameObject is not IBattleChara bc || bc.GameObjectId == me.GameObjectId) continue;
            if (bc.CurrentHp == 0) continue;
            var distance = Vector3.Distance(bc.Position, me.Position);
            if (distance <= 60) alone = false;
            if (distance > 30) continue;
            if (ActionManager.GetActionInRangeOrLoS(a.Id, (GameObjectStruct*)me.Address, (GameObjectStruct*)bc.Address) != 0) continue;
            var statuses = bc.StatusList.Where(st => st.StatusId != 0).Select(st => StatusNames.Of(st.StatusId)).ToHashSet();
            candidates.Add((bc, new PartnerCandidate(m.ClassJob.ValueNullable?.Abbreviation.ExtractText() ?? "",
                statuses.Contains("Weakness") || statuses.Contains("Brink of Death"), buff != null && statuses.Contains(buff))));
        }
        if (alone && a.Def.AllySelfIfAlone) { why = "yourself (no one else here)"; return me; }
        if (candidates.Count == 0) { why = "no party member in range"; return null; }

        if (rule.Mode == PartnerMode.Name && rule.Name.Length > 0)
        {
            var named = candidates.FirstOrDefault(c => string.Equals(c.Who.Name.TextValue, rule.Name, StringComparison.OrdinalIgnoreCase));
            if (named.Who != null) { why = $"{rule.Name} (by name)"; return named.Who; }
            why = $"{rule.Name} not in range, by job order: ";
        }

        var best = candidates[PartnerOrder.Best(candidates.Select(c => c.Info).ToList(), PartnerOrder.For(rule.JobOrder, a.Def.AllyOrder))];
        why += $"{best.Who.Name.TextValue} ({best.Info.Job}{(best.Info.Weak ? ", weakened" : "")})";
        return best.Who;
    }
}
