using System;
using System.Linq;
using System.Numerics;
using CombatPilot.Jobs;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace CombatPilot.Engine.Healing;

/// <summary>
/// Astrologian's Earthly Star: damage and a heal from one ground placement (60 s; 205 potency + 540 heal if
/// set off early, 310 + 720 once charged after 10 s; goes off by itself at 20 s; no enmity when placed).
/// Two uses (the owner):
/// <list type="bullet">
/// <item>Dungeons: burst on trash pulls, placed at the pack's centre once it has settled. Not on dungeon
///   bosses for now (to revisit with data).</item>
/// <item>Raids, trials, EX (a Mit Planner timeline running, or 8+ in the party): at the arena's centre,
///   placed ~10 s before a known raidwide so the charged explosion heals right after the hit; with no
///   raidwide due inside its recast, placed for its damage.</item>
/// </list>
/// Arena centre = the fight map's centre (-offset): (100, 100) for M1, M4 and the Gilded Araya, matching
/// where the party stood in those logs.
/// </summary>
public sealed unsafe class EarthlyStar
{
    public const string Name = "Earthly Star", Detonate = "Stellar Detonation";
    private const double Charge = 10, Lasts = 20, Radius = 20, Range = 30;
    // Raid timing: place when the raidwide lands in this window (charged at +10 s, set off after the hit).
    private const double PreFrom = 9, PreTo = 13;

    private Vector3? placedAt;
    private DateTime placedTime = DateTime.MinValue;
    private double lastRaidwideDue = double.MaxValue;
    private bool raidwideLandedSincePlaced;

    public enum Kind { None, Place, Detonate }
    public sealed record Plan(Kind What, Vector3 Where, string Why);

    /// <summary>What to do with Earthly Star now (weave slots only), or None.</summary>
    public Plan Decide(JobBinding job, PullWatch pull, MitBridge mit, bool inCombat)
    {
        var none = new Plan(Kind.None, default, "");
        if (job.Def.Job != "AST" || !job.ByName.TryGetValue(Name, out var star)) return none;
        var me = Plugin.ObjectTable.LocalPlayer;
        var am = ActionManager.Instance();
        if (me == null || am == null) return none;

        var due = mit.NextRaidwideIn();
        if (lastRaidwideDue < 1.5 && (due == null || due > lastRaidwideDue + 2)) raidwideLandedSincePlaced = true;
        lastRaidwideDue = due ?? double.MaxValue;

        var dominance = me.StatusList.FirstOrDefault(st => st.StatusId != 0 && StatusName(st.StatusId) is "Earthly Dominance" or "Giant Dominance");
        var deployed = dominance != null;
        if (!deployed) { placedAt = null; raidwideLandedSincePlaced = false; }
        var raid = mit.TimelineTime() >= 0 || Plugin.PartyList.Length >= 8;

        if (deployed)
        {
            if (!inCombat) return none;
            var charged = StatusName(dominance!.StatusId) == "Giant Dominance";
            var at = placedAt ?? me.Position;
            var near = Fighting().Where(n => Vector3.Distance(n.Position, at) <= Radius + n.HitboxRadius).ToList();
            // Raid: the charged explosion right after the raidwide it was placed for.
            if (raid && charged && raidwideLandedSincePlaced)
                return new Plan(Kind.Detonate, at, "raidwide landed: charged explosion heals now");
            // Everything in reach about to die: set it off before the damage is lost.
            if (near.Count > 0 && near.All(n => n.CurrentHp < n.MaxHp * 0.03))
                return new Plan(Kind.Detonate, at, charged ? "enemies in reach nearly dead" : "enemies dying before it charges (205 instead of 310)");
            return none;
        }

        if (!inCombat || me.Level < 62) return none;
        if (am->GetActionStatus(ActionType.Action, star.Id, 0xE000_0000) != 0) return none;

        // In Mit Planner's plan before it would be back: that one places it.
        if (HealGame.HeldFor(Name, null, HealGame.Planned(Plugin.PluginInterface), _ => star.Id, _ => 99) != null) return none;

        if (raid)
        {
            // The map's centre is the arena's only in a one-arena fight. An alliance raid's map holds the whole zone, so
            // it was out of reach and the star never went out (the owner's Dec 24 Thaleia run): then on the pack or the boss.
            var centre = ArenaCentre(me.Position);
            if (Vector3.Distance(centre, me.Position) > Range)
            {
                if (pull.Gathering) return none;
                var spot = pull.Settled && pull.Centre is { } p ? p : Fighting().OrderByDescending(n => n.MaxHp).FirstOrDefault()?.Position;
                if (spot is not { } at || Vector3.Distance(at, me.Position) > Range) return none;
                centre = at;
            }
            if (due is { } d && d >= PreFrom && d <= PreTo)
                return Placed(centre, $"pre-heal: raidwide in {d:0.0}s (charged at +10 s)");
            // Held while a raidwide is coming inside the recast (60 s), so it's ready for it.
            if (due is { } d2 && d2 > PreTo && d2 < 60 - Charge) return none;
            return Placed(centre, due == null ? "damage: no raidwide on the timeline" : $"damage: next raidwide in {due:0}s, back by then");
        }

        // Dungeons and the open world: trash packs only, once settled; not on a single enemy (a boss).
        if (!pull.Settled || pull.Centre is not { } pack) return none;
        if (Vector3.Distance(pack, me.Position) > Range) return none;
        var inReach = Fighting().Where(n => Vector3.Distance(n.Position, pack) <= Radius + n.HitboxRadius).ToList();
        if (inReach.Count < 2) return none;
        // Not worth it on a pack that's nearly dead (it wouldn't charge, nor even reach most of them).
        if (inReach.Average(n => (double)n.CurrentHp / Math.Max(1, n.MaxHp)) < 0.35) return none;
        return Placed(pack, $"burst: pack of {inReach.Count} settled");
    }

    /// <summary>Place it (ground-targeted). True when the game took it.</summary>
    public bool Press(JobBinding job, Plan p)
    {
        var am = ActionManager.Instance();
        if (am == null) return false;
        if (p.What == Kind.Place && job.ByName.TryGetValue(Name, out var star))
        {
            var where = p.Where;
            var ok = am->UseActionLocation(ActionType.Action, am->GetAdjustedActionId(star.Id), 0xE000_0000, &where);
            if (ok) { placedAt = p.Where; placedTime = DateTime.UtcNow; }
            return ok;
        }
        if (p.What == Kind.Detonate && job.ByName.TryGetValue(Name, out var s2))
            return am->UseAction(ActionType.Action, am->GetAdjustedActionId(s2.Id)); // the button is Stellar Detonation now
        return false;
    }

    /// <summary>Shadow mode (party content, healers not Live yet): remember the placement as if made.</summary>
    public void Pretend(Plan p)
    {
        if (p.What == Kind.Place) { placedAt = p.Where; placedTime = DateTime.UtcNow; }
    }

    private Plan Placed(Vector3 where, string why) => new(Kind.Place, where, why);

    private static IBattleNpc[] Fighting()
    {
        var me = Plugin.ObjectTable.LocalPlayer;
        if (me == null) return Array.Empty<IBattleNpc>();
        return Plugin.ObjectTable.OfType<IBattleNpc>().Where(n => !n.IsDead && n.IsTargetable && n.CurrentHp > 0 &&
            (n.StatusFlags & StatusFlags.InCombat) != 0 && (n.StatusFlags & StatusFlags.Hostile) != 0 &&
            Vector3.Distance(n.Position, me.Position) < 50).ToArray();
    }

    /// <summary>The fight map's centre (raid arenas are drawn around it), at your height.</summary>
    public static Vector3 ArenaCentre(Vector3 me)
    {
        var tt = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().GetRowOrDefault(Plugin.ClientState.TerritoryType);
        if (tt?.Map.ValueNullable is not { } map) return me;
        return new Vector3(-map.OffsetX, me.Y, -map.OffsetY);
    }

    private static readonly System.Collections.Generic.Dictionary<uint, string> names = new();
    private static string StatusName(uint id)
    {
        if (names.TryGetValue(id, out var n)) return n;
        n = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Status>().GetRowOrDefault(id)?.Name.ExtractText() ?? "";
        names[id] = n;
        return n;
    }
}
