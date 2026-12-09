using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CombatPilot.Jobs;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace CombatPilot.Engine.Healing;

/// <summary>
/// Healing shadow mode: every few frames, what the heal planner WOULD do right now for your party, written
/// next to what actually went out (you, or RSR while listening). Nothing is pressed. One file per duty
/// (fights/&lt;time&gt;-&lt;JOB&gt;.heal.tsv), lined up later against Combat Recorder's log of the same run.
/// </summary>
public sealed unsafe class HealShadow
{
    private readonly string dir;
    private StreamWriter? file;
    private string fileJob = "";
    private uint fileTerritory;
    private DateTime startedAt, nextEval = DateTime.MinValue, lastFlush = DateTime.MinValue;
    private string lastKey = "";
    private DateTime lastKeyAt = DateTime.MinValue;
    private readonly Dictionary<uint, string> statusNames = new();
    private readonly Dictionary<string, int> levelOf = new();
    public string Status { get; private set; } = "";
    public int Would { get; private set; }
    public int Did { get; private set; }

    public HealShadow()
    {
        dir = Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "fights");
        Directory.CreateDirectory(dir);
    }

    public void Tick(JobBinding job, GameState? g, bool inCombat)
    {
        if (job.Def.Heals is not { } kit) { Close(); return; }
        if (DateTime.UtcNow < nextEval) return;
        nextEval = DateTime.UtcNow.AddMilliseconds(200);
        var me = Plugin.ObjectTable.LocalPlayer;
        var am = ActionManager.Instance();
        if (me == null || am == null) return;
        var inDuty = Plugin.Condition[ConditionFlag.BoundByDuty] || Plugin.Condition[ConditionFlag.BoundByDuty56];
        if (!inCombat && !inDuty) { Close(); return; }
        if (file != null && (fileJob != job.Def.Job || fileTerritory != Plugin.ClientState.TerritoryType)) Close();

        var s = Read(job, kit, g, me, am, inCombat, inDuty);
        var gcdDetail = am->GetRecastGroupDetail(57);
        var gcdLeft = gcdDetail != null && gcdDetail->IsActive ? gcdDetail->Total - gcdDetail->Elapsed : 0;
        var gcdSlot = gcdLeft <= 0.6;
        var d = HealPlanner.Decide(s, kit, gcdSlot);
        // A weave slot with nothing to weave can still have a GCD heal due next: show that too.
        if (d == null && !gcdSlot) d = HealPlanner.Decide(s, kit, true);
        Status = d == null ? "no heal needed" : $"would: {d.Action}{(d.Target != null ? $" on {d.Target}" : "")}";
        if (d == null) return;
        var key = $"{d.Action}|{d.Target?.Key}";
        // The same call repeated is one line (again after 3 s, so a held heal shows as still wanted).
        if (key == lastKey && (DateTime.UtcNow - lastKeyAt).TotalSeconds < 3) return;
        lastKey = key;
        lastKeyAt = DateTime.UtcNow;
        Would++;
        Write("would", d.Gcd ? "gcd" : "ogcd", (d.Via != null ? d.Via + " > " : "") + d.Action, d.Target?.ToString() ?? (d.Aoe ? "party" : ""), d.Reason, s);
    }

    /// <summary>An action went out (seen by the Pilot): logged if it's one of the kit's.</summary>
    public void Used(JobBinding job, string name)
    {
        if (job.Def.Heals is not { } kit || file == null) return;
        // Only the heals themselves: Eukrasia also goes before Eukrasian Dosis (damage), so it says nothing.
        if (!kit.Entries.Any(e => e.Action == name) && !kit.Upkeep.Any(u => u.Action == name) &&
            name is not (EarthlyStar.Name or EarthlyStar.Detonate)) return;
        Did++;
        Write("did", "", name, "", "", null);
    }

    /// <summary>A call from outside the planner (Earthly Star) into the same log.</summary>
    public void Note(string action, string target, string reason)
    {
        Would++;
        Write("would", "ogcd", action, target, reason, null);
    }

    public void Close()
    {
        file?.Flush();
        file?.Dispose();
        file = null;
        lastKey = "";
    }

    private void Write(string kind, string slot, string action, string target, string reason, HealState? s)
    {
        if (file == null)
        {
            startedAt = DateTime.UtcNow;
            fileJob = Plugin.ObjectTable.LocalPlayer?.ClassJob.ValueNullable?.Abbreviation.ExtractText() ?? "";
            fileTerritory = Plugin.ClientState.TerritoryType;
            var path = Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss}-{fileJob}.heal.tsv");
            file = new StreamWriter(path, append: false, Encoding.UTF8);
            file.WriteLine($"# Combat Pilot healing shadow (nothing pressed). territory {fileTerritory}; local start {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            file.WriteLine("local\tt\tkind\tslot\taction\ttarget\treason\tparty");
        }
        var party = s == null ? "" : string.Join(" ", s.Members.Select(m =>
            $"{(m.IsMe ? "me" : m.Job)}:{(m.Dead ? "dead" : $"{m.Frac * 100:0}")}{(m.Distance > 30 ? "(far)" : "")}"));
        file.WriteLine($"{DateTime.Now:HH:mm:ss.fff}\t{(DateTime.UtcNow - startedAt).TotalSeconds:0.00}\t{kind}\t{slot}\t{action}\t{target}\t{reason}\t{party}");
        if ((DateTime.UtcNow - lastFlush).TotalSeconds > 5) { file.Flush(); lastFlush = DateTime.UtcNow; }
    }

    private HealState Read(JobBinding job, HealKitDef kit, GameState? g, IPlayerCharacter me, ActionManager* am, bool inCombat, bool inDuty)
    {
        var s = new HealState
        {
            InCombat = inCombat,
            InDuty = inDuty,
            Mp = me.CurrentMp,
            Moving = g?.PlayerMoving ?? false,
            MinEnemyTtk = g == null ? 999 : g.Enemies.Where(e => e.InCombat).Select(e => e.Ttk).DefaultIfEmpty(g.TargetTtk).Min(),
        };
        var chars = new List<IBattleChara>();
        if (Plugin.PartyList.Length > 0)
        {
            foreach (var p in Plugin.PartyList)
                if (p.GameObject is IBattleChara c) chars.Add(c);
        }
        if (!chars.Any(c => c.GameObjectId == me.GameObjectId)) chars.Insert(0, me);
        foreach (var c in chars)
        {
            var role = c.ClassJob.ValueNullable?.Role ?? 2;
            var m = new HealMember
            {
                Key = c.GameObjectId.ToString("X"),
                ObjectId = c.GameObjectId,
                Job = c.ClassJob.ValueNullable?.Abbreviation.ExtractText() ?? "",
                Role = role == 1 ? HealRole.Tank : role == 4 ? HealRole.Healer : HealRole.Dps,
                IsMe = c.GameObjectId == me.GameObjectId,
                Hp = c.CurrentHp,
                MaxHp = c.MaxHp,
                Shield = c.MaxHp * c.ShieldPercentage / 100.0,
                Dead = c.IsDead || c.CurrentHp == 0,
                Distance = Math.Max(0, System.Numerics.Vector3.Distance(c.Position, me.Position) - c.HitboxRadius),
            };
            foreach (var st in c.StatusList)
            {
                if (st.StatusId == 0) continue;
                m.Statuses[StatusName(st.StatusId)] = st.RemainingTime;
            }
            s.Members.Add(m);
        }
        s.OtherHealer = s.Members.Any(m => !m.IsMe && m.Role == HealRole.Healer);
        // Aggro set: every enemy fighting us is targeting a tank.
        var tanks = s.Members.Where(m => m.Role == HealRole.Tank && !m.Dead).Select(m => m.ObjectId).ToHashSet();
        var fighting = Plugin.ObjectTable.OfType<IBattleNpc>().Where(n => !n.IsDead && n.IsTargetable &&
            (n.StatusFlags & Dalamud.Game.ClientState.Objects.Enums.StatusFlags.InCombat) != 0 &&
            (n.StatusFlags & Dalamud.Game.ClientState.Objects.Enums.StatusFlags.Hostile) != 0 &&
            System.Numerics.Vector3.Distance(n.Position, me.Position) < 50).ToList();
        // Not just targeting the tank (a body pull): the tank has hit every one of them, or the first heal
        // tick pulls them off (Jay). Without Combat Recorder there's no way to tell: held, the safe side.
        s.TankHoldsAggro = tanks.Count > 0 && fighting.Count > 0 && fighting.All(n =>
            tanks.Contains(n.TargetObjectId) && Plugin.ObjectTable.SearchById(n.TargetObjectId) is IBattleChara t &&
            TankHit(n.EntityId, t.EntityId));
        // Eukrasian Diagnosis/Prognosis need Eukrasia up to be usable at all, so the game's status check says
        // "no" before Eukrasia: those are judged on level only (Eukrasia itself on the real check).
        var viaTargets = kit.Entries.Where(e => e.Via != null).Select(e => e.Action)
            .Concat(kit.Upkeep.Where(u => u.Via != null).Select(u => u.Action)).ToHashSet();
        s.Ready = (name, who) =>
        {
            if (!job.ByName.TryGetValue(name, out var a)) return false;
            if (viaTargets.Contains(name)) return me.Level >= LevelOf(a.Id);
            var target = who?.ObjectId ?? me.GameObjectId;
            return am->GetActionStatus(ActionType.Action, am->GetAdjustedActionId(a.Id), target) == 0;
        };
        return s;
    }

    private readonly Dalamud.Plugin.Ipc.ICallGateSubscriber<uint, uint, double> lastHit =
        Plugin.PluginInterface.GetIpcSubscriber<uint, uint, double>("CombatRecorder.LastHit");

    private bool TankHit(uint enemy, uint tank)
    {
        try { var ago = lastHit.InvokeFunc(enemy, tank); return ago >= 0 && ago < 60; }
        catch (Exception) { return false; }
    }

    private string StatusName(uint id)
    {
        if (statusNames.TryGetValue(id, out var n)) return n;
        n = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Status>().GetRowOrDefault(id)?.Name.ExtractText() ?? $"#{id}";
        statusNames[id] = n;
        return n;
    }

    private int LevelOf(uint id)
    {
        var k = id.ToString();
        if (levelOf.TryGetValue(k, out var l)) return l;
        l = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(id)?.ClassJobLevel ?? 1;
        levelOf[k] = l;
        return l;
    }
}
