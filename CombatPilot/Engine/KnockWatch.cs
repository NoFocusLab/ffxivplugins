using System;
using System.Collections.Generic;
using System.IO;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Shared;

namespace CombatPilot.Engine;

/// <summary>The knockbacks enemies are casting now that would reach you, for <see cref="KnockGuard"/>.</summary>
public sealed class KnockWatch
{
    /// <summary>The push comes this long (s) after the cast bar ends: 0.33-0.35 in the owner's Dec 24 recording.</summary>
    private const double AfterCast = 0.35;
    /// <summary>Surecast, Arm's Length, Inner Strength: no knockback moves you while one is on.</summary>
    private static readonly uint[] Immune = { 160, 1209, 2663 };

    private readonly HashSet<uint> pushes, ignores;
    private readonly Dictionary<uint, bool> marked = new();

    public KnockWatch()
    {
        using var s = typeof(KnockWatch).Assembly.GetManifestResourceStream("CombatPilot.knockbacks.txt");
        (pushes, ignores) = s == null ? (new HashSet<uint>(), new HashSet<uint>()) : KnockGuard.Parse(new StreamReader(s).ReadToEnd());
    }

    /// <summary>Seconds until each one lands, and the names of the casts (log).</summary>
    public (List<double> In, string Names) Coming(IPlayerCharacter me)
    {
        var list = new List<double>();
        var names = new SortedSet<string>();
        var sheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>();
        foreach (var o in Plugin.ObjectTable)
        {
            // Hidden casters (invisible copies of the boss) cast most of them, so hostile or not doesn't matter.
            if (o is not IBattleNpc n || n.IsDead || !n.IsCastingSafe()) continue;
            var id = n.CastActionId;
            if (ignores.Contains(id) || !(pushes.Contains(id) || Marked(id))) continue;
            if (sheet.GetRowOrDefault(id) is not { } row) continue;
            // On one person: only when that's you. Else when you're in reach of where it's cast.
            if (row.CastType == 1 && n.CastTargetObjectId != n.GameObjectId && n.CastTargetObjectId != me.GameObjectId) continue;
            var dx = n.Position.X - me.Position.X;
            var dz = n.Position.Z - me.Position.Z;
            if (row.CastType != 1 && Math.Sqrt(dx * dx + dz * dz) > Math.Max((int)row.EffectRange, (int)row.Range) + n.HitboxRadius + 5) continue;
            list.Add(Math.Max(0, n.TotalCastTime - n.CurrentCastTime) + AfterCast);
            names.Add($"{row.Name.ExtractText()} #{id}");
        }
        return (list, string.Join(", ", names));
    }

    /// <summary>Seconds of immunity left (0: none).</summary>
    public static double ImmuneFor(IPlayerCharacter me)
    {
        var left = 0.0;
        foreach (var s in me.StatusList)
            if (Array.IndexOf(Immune, s.StatusId) >= 0) left = Math.Max(left, Math.Abs(s.RemainingTime));
        return left;
    }

    private bool Marked(uint id)
    {
        if (marked.TryGetValue(id, out var m)) return m;
        var row = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(id);
        return marked[id] = KnockGuard.IsMarker(row?.Omen.ValueNullable?.Path.ExtractText() ?? "");
    }
}
