using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using LuminaStatus = Lumina.Excel.Sheets.Status;

namespace CooldownGrid.HealBoard;

/// <summary>A small status icon on a party bar.</summary>
public readonly record struct BarStatus(uint StatusId, uint Icon, float Remaining, bool Mine, string Name);

/// <summary>One party member as the Heal Board shows them, read fresh each frame.</summary>
public sealed class BoardMember
{
    public ulong ObjectId;
    public uint EntityId;
    public string Name = "";
    public string Job = "";
    public uint JobId;
    public bool IsTank;
    public bool IsMe;
    public uint Hp;
    public uint MaxHp;
    public byte ShieldPercent;
    public bool Dead;
    /// <summary>Not loaded (another zone, too far for the game to send) or past 30 y + hitbox.</summary>
    public bool OutOfRange;
    public Vector3 Position;
    public IBattleChara? Chara;
    public List<BarStatus> Statuses = new();

    public float HpFraction => MaxHp > 0 ? (float)Hp / MaxHp : 0f;
}

/// <summary>
/// Reads the party for the Heal Board: who's there, HP, shields, key statuses; which tank is
/// tanking; and the "lowest" rule. Pure reads, nothing is pressed here.
/// </summary>
public static unsafe class PartyView
{
    private static readonly HashSet<uint> TankJobs = new() { 1, 19, 3, 21, 32, 37 };

    /// <summary>[Estimate] Tank wins a near-tie for "lowest" when within this many points of the lowest HP %.</summary>
    public const float TankTieWindow = 0.05f;

    /// <summary>[Assumption] Range for "out of range" dimming when no action is given: 30 y, the range of
    /// every single-target heal in the starter layouts (Action sheet), measured to the hitbox edge.</summary>
    private const float DefaultRange = 30f;

    /// <summary>Tank box (MT first, then the other tank) and everyone else (you included) in party order.</summary>
    public static (List<BoardMember> Tanks, List<BoardMember> Others) Read()
    {
        var tanks = new List<BoardMember>();
        var others = new List<BoardMember>();
        var me = Plugin.ObjectTable.LocalPlayer;
        if (me == null) return (tanks, others);

        var members = new List<BoardMember>();
        if (Plugin.PartyList.Length > 0)
        {
            foreach (var p in Plugin.PartyList)
            {
                var chara = Plugin.ObjectTable.SearchByEntityId(p.EntityId) as IBattleChara;
                var m = new BoardMember
                {
                    EntityId = p.EntityId,
                    ObjectId = chara?.GameObjectId ?? 0,
                    Name = p.Name.TextValue,
                    JobId = p.ClassJob.RowId,
                    Job = p.ClassJob.ValueNullable?.Abbreviation.ExtractText() ?? "",
                    IsMe = p.EntityId == me.EntityId,
                    Hp = chara?.CurrentHp ?? p.CurrentHP,
                    MaxHp = chara?.MaxHp ?? p.MaxHP,
                    Chara = chara,
                };
                Fill(m, chara, me);
                members.Add(m);
            }
        }
        if (members.All(m => !m.IsMe))
        {
            var m = new BoardMember
            {
                EntityId = me.EntityId,
                ObjectId = me.GameObjectId,
                Name = me.Name.TextValue,
                JobId = me.ClassJob.RowId,
                Job = me.ClassJob.ValueNullable?.Abbreviation.ExtractText() ?? "",
                IsMe = true,
                Hp = me.CurrentHp,
                MaxHp = me.MaxHp,
                Chara = me,
            };
            Fill(m, me, me);
            members.Insert(0, m);
        }

        var mt = ActionState.Tank();
        foreach (var m in members)
            (m.IsTank ? tanks : others).Add(m);
        if (mt is { } t)
        {
            var i = tanks.FindIndex(x => x.ObjectId == t.Id);
            if (i > 0) { var x = tanks[i]; tanks.RemoveAt(i); tanks.Insert(0, x); }
        }
        return (tanks, others);
    }

    private static void Fill(BoardMember m, IBattleChara? chara, IBattleChara me)
    {
        m.IsTank = TankJobs.Contains(m.JobId);
        if (chara == null)
        {
            m.OutOfRange = true;
            m.Dead = m.MaxHp > 0 && m.Hp == 0;
            return;
        }
        m.Position = chara.Position;
        m.ShieldPercent = chara.ShieldPercentage;
        m.Dead = chara.IsDead || chara.CurrentHp == 0;
        m.OutOfRange = !m.IsMe && Vector3.Distance(chara.Position, me.Position) - chara.HitboxRadius > DefaultRange;
        m.Statuses = KeyStatuses(chara, me);
    }

    /// <summary>
    /// Small icons: beneficial, timed statuses from you or a party member (mits, shields, HoTs, Kardion...).
    /// [Assumption] "key mits/HoTs" read as: Status sheet StatusCategory 1 (beneficial), not permanent,
    /// with 60 s or less left, or anything you put on them. That leaves out food, Squadron/FC buffs and
    /// stances. Yours first, then the soonest to run out; six at most.
    /// </summary>
    private static List<BarStatus> KeyStatuses(IBattleChara chara, IBattleChara me)
    {
        var result = new List<BarStatus>();
        var sheet = Plugin.DataManager.GetExcelSheet<LuminaStatus>();
        var party = new HashSet<uint>(Plugin.PartyList.Select(p => p.EntityId)) { me.EntityId };
        foreach (var st in chara.StatusList)
        {
            if (st.StatusId == 0) continue;
            if (sheet.GetRowOrDefault(st.StatusId) is not { } row) continue;
            if (row.StatusCategory != 1 || row.IsPermanent || row.Icon == 0) continue;
            var mine = st.SourceId == me.EntityId;
            if (!mine && !party.Contains(st.SourceId)) continue;
            if (!mine && (st.RemainingTime <= 0 || st.RemainingTime > 60)) continue;
            result.Add(new BarStatus(st.StatusId, row.Icon, st.RemainingTime, mine, row.Name.ExtractText()));
        }
        return result.OrderByDescending(s => s.Mine).ThenBy(s => s.Remaining <= 0 ? 999 : s.Remaining).Take(6).ToList();
    }

    /// <summary>The game's own range/line-of-sight check for this action from you to them (0 = fine).</summary>
    public static bool InRange(uint actionId, BoardMember m)
    {
        var me = Plugin.ObjectTable.LocalPlayer;
        if (me == null || m.Chara == null) return false;
        if (m.IsMe) return true;
        if (actionId == 0) return !m.OutOfRange;
        var am = ActionManager.Instance();
        var id = am != null ? am->GetAdjustedActionId(actionId) : actionId;
        return ActionManager.GetActionInRangeOrLoS(id, (GameObjectStruct*)me.Address, (GameObjectStruct*)m.Chara.Address) == 0;
    }

    /// <summary>
    /// "Lowest": lowest HP % among living party members in range of the action; a tank wins when
    /// within <see cref="TankTieWindow"/> of the lowest (the lowest such tank).
    /// </summary>
    public static BoardMember? Lowest(IEnumerable<BoardMember> all, uint actionId)
    {
        var living = all.Where(m => !m.Dead && m.MaxHp > 0 && InRange(actionId, m)).ToList();
        if (living.Count == 0) return null;
        var lowest = living.MinBy(m => m.HpFraction)!;
        var tank = living.Where(m => m.IsTank && m.HpFraction <= lowest.HpFraction + TankTieWindow).MinBy(m => m.HpFraction);
        return tank ?? lowest;
    }

    /// <summary>The other tank: a party tank who isn't the one tanking right now.</summary>
    public static BoardMember? OffTank(List<BoardMember> tanks) => tanks.Count > 1 ? tanks[1] : null;

    public static IEnumerable<BoardMember> All((List<BoardMember> Tanks, List<BoardMember> Others) p) => p.Tanks.Concat(p.Others);

    /// <summary>Short reason text for a game refusal, for the log. Codes vary by patch, so the raw number is kept.</summary>
    public static string Refusal(uint code) => code == 0 ? "ok" : $"game refused (status code {code})";

    public static string Describe(BoardMember? m) =>
        m == null ? "nobody" : $"{m.Name} ({m.Job}, {m.HpFraction * 100:0}% HP{(m.ShieldPercent > 0 ? $", {m.ShieldPercent}% shield" : "")})";
}
