using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel.Sheets;

namespace CombatRecorder;

/// <summary>
/// Examines each other player in the party once per duty, while out of combat, and turns their gear
/// and melded materia into stats (Jay, 2026-11-30: automatic, before the first pull).
///
/// Stats = job/level base + race/clan bonus + gear and materia (the game's own per-item sum,
///         InventoryItem.GetParameterValue, which applies HQ and materia caps) + food (Well Fed).
/// [Assumption] base: main stats = MAIN x job modifier %, Determination and Piety = MAIN, other
/// substats = SUB (level 100: MAIN 440, SUB 420). [Assumption] Well Fed's param = ItemFood row,
/// +10000 when HQ. Both are checked every file against your own character sheet ("statcheck").
/// [Assumption] Level sync isn't applied: examined stats are the gear's own (unsynced) values.
/// </summary>
public sealed unsafe class Examiner
{
    public sealed record Result(string Json);

    private readonly Dictionary<ulong, Result> done = new();     // content id -> result (this zone)
    private readonly HashSet<ulong> failed = new();
    private uint territory;
    private ulong current;
    private uint currentEntity;
    private DateTime started, nextTry = DateTime.MinValue;
    private bool weOpened;

    /// <summary>Results not yet written to the log.</summary>
    public readonly Queue<(ulong ContentId, uint EntityId, Result R)> Pending = new();

    public bool Enabled { get; set; } = true;

    // BaseParam ids recorded.
    internal static readonly (string Name, uint Id)[] Params =
    {
        ("str", 1), ("dex", 2), ("vit", 3), ("int", 4), ("mnd", 5), ("pie", 6), ("ten", 19), ("dh", 22),
        ("crit", 27), ("det", 44), ("sks", 45), ("sps", 46), ("wdPhys", 12), ("wdMag", 13),
    };

    public void Tick()
    {
        if (Plugin.ClientState.TerritoryType != territory)
        {
            territory = Plugin.ClientState.TerritoryType;
            done.Clear(); failed.Clear(); Pending.Clear();
            Cancel();
        }
        var me = Plugin.ObjectTable.LocalPlayer;
        if (!Enabled || me == null || !Plugin.Condition[ConditionFlag.BoundByDuty]) { Cancel(); return; }
        if (Plugin.Condition[ConditionFlag.InCombat] || Plugin.Condition[ConditionFlag.OccupiedInCutSceneEvent] ||
            Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.WatchingCutscene])
        {
            Cancel();
            return;
        }

        var agent = AgentInspect.Instance();
        if (agent == null) return;
        var now = DateTime.UtcNow;

        if (current != 0)
        {
            if (agent->CurrentEntityId == currentEntity && agent->FetchCharacterDataStatus == 2)
            {
                if ((now - started).TotalSeconds < 0.5) return; // let the container fill
                var r = Read(currentEntity);
                if (r != null) { done[current] = r; Pending.Enqueue((current, currentEntity, r)); }
                else failed.Add(current);
                Finish(agent);
            }
            else if (agent->FetchCharacterDataStatus == 3 || (now - started).TotalSeconds > 6)
            {
                failed.Add(current);
                Finish(agent);
            }
            return;
        }

        if (now < nextTry) return;
        // Don't take over a window you opened yourself.
        if (((AgentInterface*)agent)->IsAgentActive()) return;
        foreach (var m in Plugin.PartyList)
        {
            if (m.EntityId == me.EntityId || m.ContentId == 0 || done.ContainsKey((ulong)m.ContentId) || failed.Contains((ulong)m.ContentId))
                continue;
            if (Plugin.ObjectTable.SearchByEntityId(m.EntityId) is not IPlayerCharacter) continue;
            current = (ulong)m.ContentId;
            currentEntity = m.EntityId;
            started = now;
            weOpened = true;
            agent->ExamineCharacter(m.EntityId);
            return;
        }
    }

    private void Finish(AgentInspect* agent)
    {
        if (weOpened && ((AgentInterface*)agent)->IsAgentActive()) ((AgentInterface*)agent)->Hide();
        weOpened = false;
        current = 0;
        currentEntity = 0;
        nextTry = DateTime.UtcNow.AddSeconds(1.5); // gentle on the server
    }

    private void Cancel()
    {
        if (current == 0) return;
        var agent = AgentInspect.Instance();
        if (agent != null) Finish(agent);
    }

    private static Result? Read(uint entityId)
    {
        if (Plugin.ObjectTable.SearchByEntityId(entityId) is not IPlayerCharacter pc) return null;
        var c = InventoryManager.Instance()->GetInventoryContainer(InventoryType.Examine);
        if (c == null || c->Size == 0) return null;
        var items = new List<string>();
        var gear = new Dictionary<uint, long>();
        for (var i = 0; i < c->Size; i++)
        {
            var it = c->GetInventorySlot(i);
            if (it == null || it->ItemId == 0) continue;
            var mats = new List<string>();
            for (byte k = 0; k < 5; k++)
            {
                var id = it->GetMateriaId(k);
                if (id != 0) mats.Add($"[{id},{it->GetMateriaGrade(k)}]");
            }
            items.Add($"{{\"slot\":{i},\"item\":{it->ItemId},\"hq\":{(it->IsHighQuality() ? "true" : "false")},\"mat\":[{string.Join(",", mats)}]}}");
            foreach (var p in Params)
                gear[p.Id] = gear.GetValueOrDefault(p.Id) + InventoryItem.GetParameterValue(p.Id, it, true, true, false, false);
        }
        if (items.Count == 0) return null;
        var stats = Compute(pc.ClassJob.RowId, pc.Level, pc.Customize[4], gear, FoodOf(pc));
        var job = Plugin.DataManager.GetExcelSheet<ClassJob>().GetRowOrDefault(pc.ClassJob.RowId)?.Abbreviation.ExtractText() ?? "";
        return new Result($"\"job\":\"{job}\",\"lvl\":{pc.Level},\"tribe\":{pc.Customize[4]},\"food\":{FoodOf(pc)},\"stats\":{StatsJson(stats)},\"gear\":[{string.Join(",", items)}]");
    }

    /// <summary>Well Fed's food row (+10000 if HQ), 0 if none.</summary>
    internal static uint FoodOf(Dalamud.Game.ClientState.Objects.Types.IBattleChara c)
    {
        foreach (var s in c.StatusList)
            if (s.StatusId == 48) return s.Param;
        return 0;
    }

    internal static string StatsJson(Dictionary<string, long> s) =>
        "{" + string.Join(",", s.Select(kv => $"\"{kv.Key}\":{kv.Value}")) + "}";

    private static (int Main, int Sub) LevelMods(int level) => level switch
    {
        >= 100 => (440, 420), >= 90 => (390, 400), >= 80 => (340, 380), >= 70 => (292, 364),
        _ => (0, 0),
    };

    /// <summary>Character-sheet stats from base + clan + gear + food. Empty for levels below 70 (no modifiers known).</summary>
    internal static Dictionary<string, long> Compute(uint classJob, int level, byte tribe, Dictionary<uint, long> gear, uint food)
    {
        var (main, sub) = LevelMods(level);
        var cj = Plugin.DataManager.GetExcelSheet<ClassJob>().GetRowOrDefault(classJob);
        var tr = Plugin.DataManager.GetExcelSheet<Tribe>().GetRowOrDefault(tribe);
        var s = new Dictionary<string, long>();
        if (main == 0 || cj == null) return s;
        var j = cj.Value;
        long Main(int modifier) => (long)Math.Floor(main * modifier / 100.0);
        s["str"] = Main(j.ModifierStrength) + (tr?.STR ?? 0);
        s["dex"] = Main(j.ModifierDexterity) + (tr?.DEX ?? 0);
        s["vit"] = Main(j.ModifierVitality) + (tr?.VIT ?? 0);
        s["int"] = Main(j.ModifierIntelligence) + (tr?.INT ?? 0);
        s["mnd"] = Main(j.ModifierMind) + (tr?.MND ?? 0);
        s["pie"] = main + (tr?.PIE ?? 0);
        s["ten"] = sub; s["dh"] = sub; s["crit"] = sub; s["det"] = main; s["sks"] = sub; s["sps"] = sub;
        s["wdPhys"] = 0; s["wdMag"] = 0;
        foreach (var p in Params)
            s[p.Name] = s.GetValueOrDefault(p.Name) + gear.GetValueOrDefault(p.Id);

        // Food: +value% of the stat, up to max (relative), or a flat +value.
        if (food != 0)
        {
            var hq = food >= 10000;
            var f = Plugin.DataManager.GetExcelSheet<ItemFood>().GetRowOrDefault(food % 10000);
            if (f != null)
                foreach (var p in f.Value.Params)
                {
                    var id = p.BaseParam.RowId;
                    var name = Params.FirstOrDefault(x => x.Id == id).Name;
                    if (name == null || !s.ContainsKey(name)) continue;
                    var val = (long)(hq ? p.ValueHQ : p.Value);
                    var max = (long)(hq ? p.MaxHQ : p.Max);
                    s[name] += p.IsRelative ? Math.Min(s[name] * val / 100, max) : val;
                }
        }
        return s;
    }

    /// <summary>Your own stats worked out the same way, against the character sheet. Line for the log.</summary>
    public static string? SelfCheck(IPlayerCharacter me)
    {
        var ps = PlayerState.Instance();
        var c = InventoryManager.Instance()->GetInventoryContainer(InventoryType.EquippedItems);
        if (ps == null || c == null) return null;
        var gear = new Dictionary<uint, long>();
        for (var i = 0; i < c->Size; i++)
        {
            var it = c->GetInventorySlot(i);
            if (it == null || it->ItemId == 0) continue;
            foreach (var p in Params)
                gear[p.Id] = gear.GetValueOrDefault(p.Id) + InventoryItem.GetParameterValue(p.Id, it, true, true, false, false);
        }
        var calc = Compute(me.ClassJob.RowId, me.Level, me.Customize[4], gear, FoodOf(me));
        if (calc.Count == 0) return null;
        var diffs = new List<string>();
        foreach (var p in Params)
        {
            if (p.Id is 12 or 13) continue; // weapon damage isn't on the character sheet
            var real = ps->Attributes[(int)p.Id];
            var d = real - calc[p.Name];
            if (d != 0) diffs.Add($"\"{p.Name}\":{d}");
        }
        return $"\"e\":\"statcheck\",\"calc\":{StatsJson(calc)},\"diff\":{{{string.Join(",", diffs)}}}";
    }
}
