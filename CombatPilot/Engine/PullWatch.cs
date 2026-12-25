using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;

namespace CombatPilot.Engine;

/// <summary>
/// Is the pull still being gathered? (the owner, Dec 2026: no 2-minute burst or potion while the tank is
/// still walking the pack in; anything that boosts an AoE combo waits for the AoE.)
/// Judged by the enemies, not by who's moving (a fidgety tank or one dodging AoEs shouldn't hold the
/// burst): the pull has settled when the centre of the fighting enemies moved less than
/// <see cref="SettleMove"/> y over the last <see cref="SettleWindow"/> s and no enemy joined in that time.
/// Never more than <see cref="MaxHold"/> s from the start of the pull. One enemy (a boss) never holds.
/// [Estimate] thresholds, to tune from dungeon logs.
/// </summary>
public sealed class PullWatch
{
    public const double SettleMove = 1.5, SettleWindow = 1.0, MaxHold = 10.0;

    private readonly Queue<(DateTime At, Vector3 Centre)> samples = new();
    private readonly HashSet<ulong> seen = new();
    private DateTime pullStart = DateTime.MinValue, lastJoin = DateTime.MinValue;

    public bool Gathering { get; private set; }
    /// <summary>Centre of the fighting enemies (ground height included), null when nothing is fighting.</summary>
    public Vector3? Centre { get; private set; }
    public int Fighting { get; private set; }
    /// <summary>A pack (2+) that has stopped moving: the moment for ground-placed damage (Earthly Star).</summary>
    public bool Settled => Fighting >= 2 && !Gathering && Centre != null;
    public string Why { get; private set; } = "";

    private DateTime nextSample = DateTime.MinValue;

    /// <summary>Called every frame; samples the fighting enemies every 0.1 s.</summary>
    public void Update(bool inCombat)
    {
        var now = DateTime.UtcNow;
        if (now < nextSample) return;
        nextSample = now.AddSeconds(0.1);
        var me = Plugin.ObjectTable.LocalPlayer;
        var targetId = Plugin.TargetManager.Target?.GameObjectId ?? 0;
        var fighting = new List<(ulong Id, Vector3 Position)>();
        if (me != null)
            foreach (var o in Plugin.ObjectTable)
                if (o is IBattleNpc n && n.CurrentHp > 0 && n.IsTargetable && Vector3.Distance(n.Position, me.Position) <= 30 &&
                    ((n.StatusFlags & StatusFlags.InCombat) != 0 && (n.StatusFlags & StatusFlags.Hostile) != 0 || n.GameObjectId == targetId && (byte)n.BattleNpcKind == 5))
                    fighting.Add((n.GameObjectId, n.Position));
        Fighting = inCombat ? fighting.Count : 0;
        Centre = inCombat && fighting.Count > 0
            ? new Vector3(fighting.Average(e => e.Position.X), fighting.Average(e => e.Position.Y), fighting.Average(e => e.Position.Z))
            : null;
        if (!inCombat || fighting.Count == 0)
        {
            samples.Clear(); seen.Clear();
            pullStart = lastJoin = DateTime.MinValue;
            Gathering = false; Why = "";
            return;
        }
        if (pullStart == DateTime.MinValue) pullStart = now;
        foreach (var e in fighting)
            if (seen.Add(e.Id)) lastJoin = now;

        var centre = new Vector3(fighting.Average(e => e.Position.X), 0, fighting.Average(e => e.Position.Z));
        samples.Enqueue((now, centre));
        while (samples.Count > 0 && (now - samples.Peek().At).TotalSeconds > SettleWindow) samples.Dequeue();

        var held = (now - pullStart).TotalSeconds;
        if (fighting.Count <= 1) { Gathering = false; Why = ""; return; }
        if (held >= MaxHold) { Gathering = false; Why = ""; return; }
        var moved = samples.Count > 0 ? Vector3.Distance(samples.Peek().Centre, centre) : 0;
        var joinedAgo = (now - lastJoin).TotalSeconds;
        Gathering = joinedAgo < SettleWindow || moved >= SettleMove || (now - pullStart).TotalSeconds < SettleWindow;
        Why = Gathering ? $"pack gathering ({fighting.Count} enemies, centre moved {moved:0.0} y/1 s, last joined {joinedAgo:0.0} s ago, {held:0.0}/{MaxHold:0} s)" : "";
    }
}
