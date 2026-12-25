using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using Lumina.Excel.Sheets;
using Action = Lumina.Excel.Sheets.Action;
using LuminaStatus = Lumina.Excel.Sheets.Status;
using ObjectKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;

namespace CombatRecorder;

/// <summary>
/// Writes a JSON-lines file per duty (or per open-world session). One JSON object per line,
/// "e" = event type, "t" = seconds since the file started. Event types:
///   head  zone, duty, level sync, your job/level, your stats (main stats + substats, as the character
///         sheet shows them), party jobs by slot, versions. Other players' stats can't be read; their
///         actions, damage, heals, casts and statuses are all recorded like yours.
///   def   first time an action/status id is seen: name, cooldown group (58 = GCD), cast, recast
///   ent   first time an enemy is seen: id, name, max HP
///   act   an action resolved: who, action, targets with damage/heal amounts (crit/direct hit flags;
///         "self": true = lands on the caster, e.g. Bloodwhetting heals riding on weaponskill hits).
///         For you/party/NPC-party targets also "hp"/"mhp" just before the effect applies, so overheal
///         = max(0, heal - (mhp - hp)) [Assumption: HP updates arrive after the effect packet].
///   cast  someone started a cast: who, action, target, cast time, and its area: shape/range/width/angle/omen,
///         aim point (ax, az), rotation, caster position; "hidden": true for the fight's invisible casters
///   st    status gained (+) or lost (-) on you, your party, or enemies you're fighting
///   snap  every 0.5 s in combat: your HP/MP/position/cast/target/shield; each party member's (and Trust NPC's)
///         HP/MP/position/shield %/target; each enemy's HP/position/target/cast; enemies within 5 / 8 / 10 y
///         of you ("n5","n8","n10") and within 5 y of your target ("t5") for AoE checks
///   tick  a DoT or HoT tick: on whom, status, amount, source (when the game names it)
///   party party make-up changed (someone joined/left): slot, job, level
///   statcheck  your own stats worked out the same way vs your character sheet (diff = sheet - calc)
///   driver what's playing your character: cp (Combat Pilot Live), rsr (RotationSolver on),
///         autoduty (loaded), or manual; written at file start and when it changes
///   tgt   your target changed;   combat  in/out of combat;   death  someone died
///   mark  /crec mark note        end   file closed
///   excluded  why=trust|solo|unsynced: not valid dungeon data. The file name gets "_<why>" and the tools skip
///         it for trash/healing/route analysis. Trust boss fights still count for timelines; solo/unsynced don't.
/// Who: "me", "p1".."p7" (party slot, never names), "n" + hex id (Trust / Duty Support NPCs),
/// "<owner>.<hex id>" for pets/summons of you or a party member (e.g. "me.4001A2B3"),
/// "e" + hex entity id (enemies), "o" + id (other).
/// Files are plain .jsonl while writing (crash-safe) and gzipped when closed.
/// </summary>
public sealed unsafe class Recorder : IDisposable
{
    private readonly Configuration config;
    private readonly Hook<ActionEffectHandler.Delegates.Receive>? hook;
    private StreamWriter? writer;
    private string? path;
    private DateTime started;
    private uint fileTerritory;
    private bool inCombat;
    private DateTime nextSnap = DateTime.MinValue;
    private DateTime nextStatusScan = DateTime.MinValue;
    private ulong lastTarget;
    private string? excluded;

    private readonly HashSet<uint> actionDefs = new();
    private readonly HashSet<uint> statusDefs = new();
    private readonly HashSet<uint> entities = new();
    private readonly Dictionary<uint, Dictionary<uint, int>> statuses = new();  // who -> status -> stacks
    private readonly Dictionary<uint, uint> casting = new();                     // who -> action being cast
    private readonly HashSet<uint> dead = new();
    private string lastParty = "";
    private string lastDriver = "";
    private DateTime nextDriverCheck = DateTime.MinValue;
    private const int NpcPartyMember = 9; // BattleNpcSubKind.NpcPartyMember (Trust / Duty Support)

    /// <summary>One effect of a resolved action: caster, action, target, type (3 damage, 4 heal...), amount, crit, direct hit, lands on the caster.</summary>
    public delegate void EffectHandler(uint caster, uint action, uint target, byte type, long value, bool crit, bool dh, bool onSource);
    /// <summary>Raised for every effect, recording or not (the meter listens).</summary>
    public event EffectHandler? Effect;

    public string Folder { get; } = Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "logs");
    public string? CurrentFile => path;
    public int EventsWritten { get; private set; }

    public Recorder(Configuration config)
    {
        this.config = config;
        try
        {
            hook = Plugin.GameInterop.HookFromAddress<ActionEffectHandler.Delegates.Receive>(
                ActionEffectHandler.MemberFunctionPointers.Receive, OnActionEffect);
            hook.Enable();
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Couldn't hook action effects; actions won't be recorded.");
        }
        Plugin.Framework.Update += OnUpdate;
        Plugin.ClientState.TerritoryChanged += OnTerritoryChanged;
    }

    public void Dispose()
    {
        Plugin.Framework.Update -= OnUpdate;
        Plugin.ClientState.TerritoryChanged -= OnTerritoryChanged;
        hook?.Dispose();
        Close("plugin unloaded");
    }

    // ================================================================ file lifecycle

    private bool ShouldRecord => config.Enabled && Plugin.ObjectTable.LocalPlayer != null &&
                                 (Plugin.Condition[ConditionFlag.BoundByDuty] || config.RecordOutsideDuties);

    private void OnTerritoryChanged(uint territory) => Close("zone change");

    private void EnsureOpen()
    {
        var territory = Plugin.ClientState.TerritoryType;
        if (writer != null && fileTerritory == territory) return;
        Close("zone change");
        if (!ShouldRecord) return;

        try
        {
            Directory.CreateDirectory(Folder);
            var me = Plugin.ObjectTable.LocalPlayer!;
            var tt = Plugin.DataManager.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory);
            var duty = tt?.ContentFinderCondition.ValueNullable;
            var zone = duty?.Name.ExtractText() is { Length: > 0 } d ? d : tt?.PlaceName.ValueNullable?.Name.ExtractText() ?? $"zone{territory}";
            var job = Job(me.ClassJob.RowId);
            var safe = string.Concat(zone.Split(Path.GetInvalidFileNameChars()));
            path = Path.Combine(Folder, $"{DateTime.Now:yyyy-MM-dd_HHmmss}_{safe}_{job}{me.Level}.jsonl");
            writer = new StreamWriter(path, false, new UTF8Encoding(false)) { AutoFlush = false };
            started = DateTime.UtcNow;
            fileTerritory = territory;
            excluded = null;
            actionDefs.Clear(); statusDefs.Clear(); entities.Clear(); statuses.Clear(); casting.Clear(); dead.Clear();
            EventsWritten = 0;

            lastParty = PartyJson(me);
            Write($"\"e\":\"head\",\"zone\":{Q(zone)},\"territory\":{territory},\"cfc\":{duty?.RowId ?? 0}," +
                  $"\"sync\":{duty?.ClassJobLevelSync ?? 0}," +
                  $"\"job\":{Q(job)},\"lvl\":{me.Level},\"stats\":{MyStats()},\"party\":{lastParty}," +
                  $"\"local\":{Q(DateTime.Now.ToString("s"))},\"recorder\":{Q(typeof(Recorder).Assembly.GetName().Version?.ToString())}");
            try { if (StatCheck.SelfCheck(me) is { } sc) Write(sc); } catch (Exception ex) { Plugin.Log.Warning(ex, "Stat self-check failed"); }
            lastDriver = "";
            if (config.ChatNotices) Plugin.ChatGui.Print($"[CombatRecorder] Recording {zone}.");
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Couldn't start a recording");
            writer = null;
            path = null;
        }
    }

    public void Close(string why)
    {
        if (writer == null) return;
        try
        {
            Write($"\"e\":\"end\",\"why\":{Q(why)}");
            writer.Flush();
            writer.Dispose();
        }
        catch (Exception) { }
        var done = path;
        var excludedAs = excluded;
        excluded = null;
        writer = null;
        path = null;
        fileTerritory = 0;
        if (done == null) return;

        if (config.ChatNotices) Plugin.ChatGui.Print($"[CombatRecorder] Saved {Path.GetFileName(done)}.gz ({EventsWritten} events).");
        var keep = config.MaxFiles;
        var folder = Folder;
        Task.Run(() =>
        {
            try
            {
                var gzPath = (excludedAs != null ? done[..^".jsonl".Length] + $"_{excludedAs}.jsonl" : done) + ".gz";
                using (var src = File.OpenRead(done))
                using (var dst = File.Create(gzPath))
                using (var gz = new GZipStream(dst, CompressionLevel.Optimal))
                    src.CopyTo(gz);
                File.Delete(done);

                // Settings Sync sending recordings to a private repository keeps this list: while it exists, a
                // recording that isn't on it yet is never deleted.
                var list = Path.Combine(folder, "..", "..", "SettingsSync", "uploaded-recordings.txt");
                var uploaded = File.Exists(list) ? File.ReadAllLines(list).ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
                foreach (var old in new DirectoryInfo(folder).GetFiles("*.jsonl.gz").OrderByDescending(f => f.Name).Skip(keep))
                    if (uploaded == null || uploaded.Contains(old.Name)) old.Delete();
            }
            catch (Exception ex) { Plugin.Log.Warning(ex, "Couldn't compress a recording"); }
        });
    }

    public void Mark(string note)
    {
        EnsureOpen();
        if (writer == null) { Plugin.ChatGui.Print("[CombatRecorder] Not recording here (enable 'outside duties' to mark in the open world)."); return; }
        Write($"\"e\":\"mark\",\"note\":{Q(note)}");
        writer.Flush();
        Plugin.ChatGui.Print($"[CombatRecorder] Marked at {(DateTime.UtcNow - started).TotalSeconds:0.0}s: {note}");
    }

    // ================================================================ per frame

    private void OnUpdate(IFramework framework)
    {
        try
        {
            var me = Plugin.ObjectTable.LocalPlayer;
            if (me == null) return;

            var combat = Plugin.Condition[ConditionFlag.InCombat];
            if (combat) EnsureOpen();
            if (writer == null) return;

            if (now0() >= nextDriverCheck) { nextDriverCheck = now0().AddSeconds(1); CheckDriver(); }

            if (combat != inCombat)
            {
                inCombat = combat;
                Write($"\"e\":\"combat\",\"on\":{(combat ? "true" : "false")}");
                writer.Flush();
            }

            // Trust can only be spotted once the NPCs appear; solo/unsynced can't turn into a normal run later.
            if (excluded is null or "solo" or "unsynced" && ExcludedRun.Reason() is { } kind && kind != excluded)
            {
                excluded = kind;
                Write($"\"e\":\"excluded\",\"why\":{Q(kind)}");
                if (config.ChatNotices)
                    Plugin.ChatGui.Print(kind == "trust"
                        ? "[CombatRecorder] Trust / Duty Support run: kept for boss fights only, not dungeon data."
                        : $"[CombatRecorder] {(kind == "solo" ? "Solo" : "Unsynced")} run: recorded, but left out of dungeon analysis.");
            }

            var now = DateTime.UtcNow;
            if (me.TargetObjectId != lastTarget)
            {
                lastTarget = me.TargetObjectId;
                var tgt = Plugin.ObjectTable.SearchById(lastTarget);
                Write($"\"e\":\"tgt\",\"who\":{Q(tgt != null ? Who(tgt.EntityId) : "none")}");
            }

            PollCasts();
            if (now >= nextStatusScan) { nextStatusScan = now.AddSeconds(0.25); ScanStatuses(); ScanDeaths(); CheckParty(); }
            if (combat && now >= nextSnap) { nextSnap = now.AddSeconds(config.SnapshotSeconds); Snapshot(me); }
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Combat recorder tick failed");
        }
    }

    private IEnumerable<IBattleChara> Watched()
    {
        var me = Plugin.ObjectTable.LocalPlayer;
        if (me == null) yield break;
        yield return me;
        foreach (var c in Allies(me)) yield return c;
        foreach (var n in Enemies(me)) yield return n;
    }

    /// <summary>Party members (players) and Trust / Duty Support NPCs, not you.</summary>
    private static IEnumerable<IBattleChara> Allies(IBattleChara me)
    {
        foreach (var m in Plugin.PartyList)
            if (m.EntityId != me.EntityId && Plugin.ObjectTable.SearchByEntityId(m.EntityId) is IBattleChara c) yield return c;
        foreach (var o in Plugin.ObjectTable)
            if (o is IBattleNpc n && (int)n.BattleNpcKind == NpcPartyMember && Vector3.Distance(n.Position, me.Position) < 60)
                yield return n;
    }

    private static IEnumerable<IBattleNpc> Enemies(IBattleChara me)
    {
        // Your own target always counts when it's an enemy-type NPC (BattleNpcKind 5): striking dummies
        // carry neither the hostile nor the in-combat flag, so every dummy run logged 0 enemies (0.4.9).
        var mine = me.TargetObjectId;
        foreach (var o in Plugin.ObjectTable)
            if (o is IBattleNpc n && Vector3.Distance(n.Position, me.Position) < 50 && n.CurrentHp > 0 &&
                (((n.StatusFlags & StatusFlags.Hostile) != 0 && (n.StatusFlags & StatusFlags.InCombat) != 0) ||
                 (n.GameObjectId == mine && (byte)n.BattleNpcKind == 5)))
                yield return n;
    }

    /// <summary>
    /// The fight's hidden casters: invisible, untargetable copies of the boss (BattleNpc sub-kind 11, usually
    /// level 1 with a few dozen HP) that cast most of the real area attacks. They carry no in-combat flag, so
    /// Enemies() never saw them (0.4.12). BossMod watches them for the same reason.
    /// </summary>
    private static IEnumerable<IBattleNpc> Hidden(IBattleChara me)
    {
        foreach (var o in Plugin.ObjectTable)
            if (o is IBattleNpc n && (byte)n.BattleNpcKind == 11 && n.IsCasting && Vector3.Distance(n.Position, me.Position) < 80)
                yield return n;
    }

    private void PollCasts()
    {
        var me = Plugin.ObjectTable.LocalPlayer;
        var seen = new HashSet<uint>();
        foreach (var c in me == null ? Watched() : Watched().Concat(Hidden(me)))
        {
            var id = c.EntityId;
            if (!seen.Add(id)) continue;
            if (!c.IsCasting) { casting.Remove(id); continue; }
            if (casting.TryGetValue(id, out var a) && a == c.CastActionId) continue;
            casting[id] = c.CastActionId;
            Entity(c);
            DefAction(c.CastActionId);
            var tgt = Plugin.ObjectTable.SearchById(c.CastTargetObjectId);
            Write($"\"e\":\"cast\",\"who\":{Q(Who(id))},\"act\":{c.CastActionId},\"tgt\":{Q(tgt != null ? Who(tgt.EntityId) : "")},\"time\":{F(c.TotalCastTime)}{Shape(c)}");
        }
    }

    /// <summary>
    /// Where and what shape a cast's area is, as BossMod guesses it for fights it has no script for: CastType
    /// (1 single target, 2/5 circle, 3/13 cone, 4/12 line, 8 charge, 10 donut, 11 cross), EffectRange, XAxisModifier
    /// (line width), the cone's angle from its ground marker's file name ("fan120"), the spot the cast is aimed at
    /// and its rotation (radians, game convention), and whether the caster is a hidden one.
    /// </summary>
    private static string Shape(IBattleChara c)
    {
        var bc = (BattleChara*)c.Address;
        var ci = bc->GetCastInfo();
        var sb = new StringBuilder();
        if (Plugin.DataManager.GetExcelSheet<Action>().GetRowOrDefault(c.CastActionId) is { } row)
        {
            sb.Append($",\"shape\":{row.CastType},\"range\":{row.EffectRange},\"width\":{row.XAxisModifier}");
            var omen = row.Omen.ValueNullable?.Path.ExtractText() ?? "";
            var i = omen.IndexOf("fan", StringComparison.Ordinal);
            if (i >= 0 && i + 6 <= omen.Length && int.TryParse(omen.AsSpan(i + 3, 3), out var deg)) sb.Append($",\"angle\":{deg}");
            if (omen.Length > 0) sb.Append($",\"omen\":{Q(omen)}");
        }
        if (ci != null) sb.Append($",\"ax\":{F(ci->TargetLocation.X)},\"az\":{F(ci->TargetLocation.Z)}");
        sb.Append($",\"rot\":{F(bc->CastRotation)},\"x\":{F(c.Position.X)},\"z\":{F(c.Position.Z)}");
        if (c is IBattleNpc n && (byte)n.BattleNpcKind == 11) sb.Append(",\"hidden\":true");
        return sb.ToString();
    }

    private void ScanStatuses()
    {
        foreach (var c in Watched())
        {
            Entity(c);
            if (!statuses.TryGetValue(c.EntityId, out var before)) { before = new(); statuses[c.EntityId] = before; }
            var now = new Dictionary<uint, int>();
            foreach (var s in c.StatusList)
            {
                if (s.StatusId == 0) continue;
                now[s.StatusId] = s.Param;
                if (!before.TryGetValue(s.StatusId, out var stacks) || stacks != s.Param)
                {
                    DefStatus(s.StatusId);
                    var src = Plugin.ObjectTable.SearchByEntityId(s.SourceId);
                    Write($"\"e\":\"st\",\"who\":{Q(Who(c.EntityId))},\"id\":{s.StatusId},\"op\":\"+\",\"stacks\":{s.Param},\"dur\":{F(s.RemainingTime)},\"src\":{Q(src != null ? Who(src.EntityId) : "")}");
                }
            }
            foreach (var gone in before.Keys.Where(k => !now.ContainsKey(k)))
                Write($"\"e\":\"st\",\"who\":{Q(Who(c.EntityId))},\"id\":{gone},\"op\":\"-\"");
            statuses[c.EntityId] = now;
        }
    }

    private readonly Dictionary<uint, bool> targetable = new();

    private void ScanDeaths()
    {
        // Enemies going untargetable / targetable again (boss jumps, phase changes): used by the
        // timeline builder to mark downtime ("--untargetable--" / "--targetable--").
        var me = Plugin.ObjectTable.LocalPlayer;
        if (me != null)
            foreach (var o in Plugin.ObjectTable)
            {
                if (o is not IBattleNpc n || (n.StatusFlags & StatusFlags.Hostile) == 0 || n.CurrentHp == 0 ||
                    Vector3.Distance(n.Position, me.Position) > 60) continue;
                var t = n.IsTargetable;
                if (targetable.TryGetValue(n.EntityId, out var was) && was != t)
                {
                    Entity(n);
                    Write($"\"e\":\"targ\",\"who\":{Q(Who(n.EntityId))},\"on\":{(t ? "true" : "false")}");
                }
                targetable[n.EntityId] = t;
            }
        foreach (var c in Watched())
        {
            if (c.CurrentHp == 0 && dead.Add(c.EntityId)) Write($"\"e\":\"death\",\"who\":{Q(Who(c.EntityId))}");
            else if (c.CurrentHp > 0) dead.Remove(c.EntityId);
        }
    }

    private void Snapshot(IPlayerCharacter me)
    {
        var sb = new StringBuilder();
        sb.Append($"\"e\":\"snap\",\"hp\":{me.CurrentHp},\"mhp\":{me.MaxHp},\"mp\":{me.CurrentMp},\"sh\":{me.ShieldPercentage},\"x\":{F(me.Position.X)},\"y\":{F(me.Position.Y)},\"z\":{F(me.Position.Z)},\"rot\":{F(me.Rotation)}");
        if (me.IsCasting) sb.Append($",\"casting\":{me.CastActionId}");
        var tgt = Plugin.ObjectTable.SearchById(me.TargetObjectId) as IBattleChara;
        if (tgt != null)
        {
            var dist = Vector3.Distance(me.Position, tgt.Position) - tgt.HitboxRadius - me.HitboxRadius;
            sb.Append($",\"tgt\":{Q(Who(tgt.EntityId))},\"thp\":{F(tgt.MaxHp > 0 ? 100f * tgt.CurrentHp / tgt.MaxHp : 0)},\"tdist\":{F(dist)},\"ttargetable\":{(tgt.IsTargetable ? "true" : "false")}");
        }
        var party = Allies(me).Select(c =>
            $"{{\"who\":{Q(Who(c.EntityId))},\"hp\":{c.CurrentHp},\"mhp\":{c.MaxHp},\"mp\":{c.CurrentMp},\"sh\":{c.ShieldPercentage}," +
            $"\"x\":{F(c.Position.X)},\"z\":{F(c.Position.Z)},\"tgt\":{Q(TargetWho(c))}{(c.IsCasting ? $",\"casting\":{c.CastActionId}" : "")}}}");
        sb.Append($",\"party\":[{string.Join(",", party)}]");
        var enemies = Enemies(me).ToList();
        // Edge-to-edge distance, the way the game measures AoE reach (radius + target hitbox).
        int Near(Vector3 from, float r) => enemies.Count(n => Vector3.Distance(from, n.Position) - n.HitboxRadius <= r);
        sb.Append($",\"enemies\":{enemies.Count},\"n5\":{Near(me.Position, 5)},\"n8\":{Near(me.Position, 8)},\"n10\":{Near(me.Position, 10)}");
        if (tgt is IBattleNpc) sb.Append($",\"t5\":{Near(tgt.Position, 5)}");
        sb.Append($",\"enemyHp\":[{string.Join(",", enemies.Select(n =>
            $"{{\"who\":{Q(Who(n.EntityId))},\"hp\":{F(n.MaxHp > 0 ? 100f * n.CurrentHp / n.MaxHp : 0)},\"x\":{F(n.Position.X)},\"z\":{F(n.Position.Z)}," +
            $"\"tgt\":{Q(TargetWho(n))}{(n.IsCasting ? $",\"casting\":{n.CastActionId}" : "")}}}"))}]");
        Write(sb.ToString());
    }

    private static string TargetWho(IGameObject c)
    {
        var t = c.TargetObjectId;
        if (t == 0 || t == 0xE0000000) return "";
        return Plugin.ObjectTable.SearchById(t) is { } o ? Who(o.EntityId) : "";
    }

    /// <summary>A DoT/HoT tick (from the meter's actor-control hook).</summary>
    public void Tick(uint targetId, uint status, uint amount, uint source, bool dot)
    {
        if (writer == null || amount == 0) return;
        try
        {
            if (status != 0) DefStatus(status);
            var src = source != 0 && source != 0xE0000000 ? Who(source) : "";
            var hp = "";
            if (!dot && Plugin.ObjectTable.SearchByEntityId(targetId) is IBattleChara c)
                hp = $",\"hp\":{c.CurrentHp},\"mhp\":{c.MaxHp}";
            Write($"\"e\":\"tick\",\"k\":\"{(dot ? "dot" : "hot")}\",\"to\":{Q(Who(targetId))},\"st\":{status},\"v\":{amount},\"src\":{Q(src)}{hp}");
        }
        catch (Exception ex) { Plugin.Log.Debug(ex, "Recorder: tick"); }
    }

    private static DateTime now0() => DateTime.UtcNow;

    private void CheckDriver()
    {
        var d = Driver();
        if (d == lastDriver) return;
        lastDriver = d;
        Write($"\"e\":\"driver\",\"is\":{Q(d)}");
    }

    /// <summary>"cp", "rsr", "cp+rsr", "autoduty+rsr", ... or "manual".</summary>
    private static string Driver()
    {
        var parts = new List<string>();
        try { if (Plugin.PluginInterface.GetIpcSubscriber<bool>("CombatPilot.Live").InvokeFunc()) parts.Add("cp"); } catch (Exception) { }
        try { if (Plugin.PluginInterface.GetIpcSubscriber<bool>("RotationSolverReborn.AutorotationActive").InvokeFunc()) parts.Add("rsr"); } catch (Exception) { }
        if (Plugin.PluginInterface.InstalledPlugins.Any(p => p.IsLoaded && p.InternalName.Equals("AutoDuty", StringComparison.OrdinalIgnoreCase)))
            parts.Add("autoduty");
        return parts.Count == 0 ? "manual" : string.Join("+", parts);
    }

    private void CheckParty()
    {
        var me = Plugin.ObjectTable.LocalPlayer;
        if (me == null) return;
        var now = PartyJson(me);
        if (now == lastParty) return;
        lastParty = now;
        Write($"\"e\":\"party\",\"party\":{now}");
    }

    private static string PartyJson(IBattleChara me)
    {
        var players = Plugin.PartyList.Select(m => $"{{\"slot\":\"{SlotOf(m.EntityId)}\",\"job\":{Q(Job(m.ClassJob.RowId))},\"lvl\":{m.Level}}}");
        var npcs = Allies(me).OfType<IBattleNpc>()
            .Select(n => $"{{\"slot\":{Q(Who(n.EntityId))},\"job\":{Q(Job(n.ClassJob.RowId))},\"lvl\":{n.Level},\"npc\":true}}");
        return $"[{string.Join(",", players.Concat(npcs))}]";
    }

    /// <summary>Your stats by BaseParam id, as the character sheet shows them (level sync included).</summary>
    private static unsafe string MyStats()
    {
        var ps = FFXIVClientStructs.FFXIV.Client.Game.UI.PlayerState.Instance();
        if (ps == null) return "{}";
        (string Name, int Id)[] ids =
        {
            ("str", 1), ("dex", 2), ("vit", 3), ("int", 4), ("mnd", 5), ("pie", 6), ("ten", 19), ("dh", 22),
            ("crit", 27), ("det", 44), ("sks", 45), ("sps", 46),
        };
        return "{" + string.Join(",", ids.Select(i => $"\"{i.Name}\":{ps->Attributes[i.Id]}")) + "}";
    }

    // ================================================================ action effects

    /// <summary>
    /// [Assumption] TargetEffects = 8 effects x 8 bytes per target:
    /// type, param0 (flags: 0x20 crit, 0x40 direct hit for damage), param1 (heals: 0x20 crit), param2, param3, param4, value (u16).
    /// Big numbers: if param4 &amp; 0x40, value += param3 &lt;&lt; 16. Types: 3 damage, 4 heal, 5 blocked, 6 parried, 1 miss.
    /// </summary>
    private void OnActionEffect(uint casterEntityId, Character* casterPtr, Vector3* targetPos,
        ActionEffectHandler.Header* header, ActionEffectHandler.TargetEffects* effects, GameObjectId* targetEntityIds)
    {
        hook!.Original(casterEntityId, casterPtr, targetPos, header, effects, targetEntityIds);
        try
        {
            if (header == null) return;
            var actionId = header->ActionId;
            if (Effect != null)
            {
                var nt = Math.Min((int)header->NumTargets, 32);
                for (var i = 0; i < nt; i++)
                {
                    var tid = (uint)targetEntityIds[i].ObjectId;
                    var bb = (byte*)effects + i * 64;
                    for (var k = 0; k < 8; k++)
                    {
                        var eff = bb + k * 8;
                        var type = eff[0];
                        if (type is not (1 or 3 or 4 or 5 or 6)) continue;
                        long value = *(ushort*)(eff + 6);
                        if ((eff[5] & 0x40) != 0) value += (long)eff[4] << 16;
                        var onSource = (eff[5] & 0x80) != 0;
                        Effect(casterEntityId, actionId, tid, type, value, type == 3 && (eff[1] & 0x20) != 0, type == 3 && (eff[1] & 0x40) != 0, onSource);
                    }
                }
            }
            if (writer == null) return;
            var caster = Plugin.ObjectTable.SearchByEntityId(casterEntityId);
            if (caster is IBattleChara bc) Entity(bc);
            DefAction(actionId);

            var sb = new StringBuilder();
            sb.Append($"\"e\":\"act\",\"who\":{Q(Who(casterEntityId))},\"act\":{actionId},\"hits\":[");
            var n = Math.Min((int)header->NumTargets, 32);
            var first = true;
            for (var i = 0; i < n; i++)
            {
                var targetId = (uint)targetEntityIds[i].ObjectId;
                var baseByte = (byte*)effects + i * 64;
                var parts = new List<string>();
                for (var k = 0; k < 8; k++)
                {
                    var eff = baseByte + k * 8;
                    var type = eff[0];
                    if (type is not (1 or 3 or 4 or 5 or 6)) continue;
                    long value = *(ushort*)(eff + 6);
                    if ((eff[5] & 0x40) != 0) value += (long)eff[4] << 16;
                    var kind = type switch { 1 => "miss", 3 => "dmg", 4 => "heal", 5 => "block", _ => "parry" };
                    // A heal's crit flag is in the next byte (param1), not param0: until 0.4.13 no heal was marked a crit.
                    var flags = ((type == 3 && (eff[1] & 0x20) != 0) || (type == 4 && (eff[2] & 0x20) != 0) ? "c" : "") + (type == 3 && (eff[1] & 0x40) != 0 ? "d" : "");
                    // [Assumption] param4 & 0x80 = "effect on the source": e.g. Bloodwhetting's heal rides on each
                    // weaponskill hit but heals the caster (first logs showed these as heals on enemies).
                    var onSource = (eff[5] & 0x80) != 0 ||
                                   (type == 4 && Who(targetId).StartsWith('e') && !Who(casterEntityId).StartsWith('e'));
                    var self = onSource ? ",\"self\":true" : "";
                    parts.Add($"{{\"k\":\"{kind}\",\"v\":{value}{(flags.Length > 0 ? $",\"f\":\"{flags}\"" : "")}{self}}}");
                }
                sb.Append(first ? "" : ",");
                first = false;
                var who = Who(targetId);
                var hp = "";
                if (!who.StartsWith('e') && Plugin.ObjectTable.SearchByEntityId(targetId) is IBattleChara hc)
                    hp = $",\"hp\":{hc.CurrentHp},\"mhp\":{hc.MaxHp},\"sh\":{hc.ShieldPercentage}";
                sb.Append($"{{\"to\":{Q(who)}{hp},\"fx\":[{string.Join(",", parts)}]}}");
            }
            sb.Append(']');
            Write(sb.ToString());
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Recording an action failed");
        }
    }

    // ================================================================ definitions / names

    private void DefAction(uint id)
    {
        if (writer == null || id == 0 || !actionDefs.Add(id)) return;
        var a = Plugin.DataManager.GetExcelSheet<Action>(Dalamud.Game.ClientLanguage.English).GetRowOrDefault(id);
        if (a == null) { Write($"\"e\":\"def\",\"act\":{id}"); return; }
        var r = a.Value;
        Write($"\"e\":\"def\",\"act\":{id},\"name\":{Q(r.Name.ExtractText())},\"cdg\":{r.CooldownGroup},\"cdg2\":{r.AdditionalCooldownGroup}," +
              $"\"cast\":{F(r.Cast100ms / 10f)},\"recast\":{F(r.Recast100ms / 10f)},\"player\":{(r.IsPlayerAction ? "true" : "false")},\"lvl\":{r.ClassJobLevel}");
    }

    private void DefStatus(uint id)
    {
        if (writer == null || !statusDefs.Add(id)) return;
        var s = Plugin.DataManager.GetExcelSheet<LuminaStatus>(Dalamud.Game.ClientLanguage.English).GetRowOrDefault(id);
        Write($"\"e\":\"def\",\"st\":{id},\"name\":{Q(s?.Name.ExtractText() ?? "")}");
    }

    private void Entity(IGameObject o)
    {
        if (writer == null || o.ObjectKind != ObjectKind.BattleNpc || o is not IBattleNpc n || !entities.Add(n.EntityId)) return;
        Write($"\"e\":\"ent\",\"who\":{Q(Who(n.EntityId))},\"name\":{Q(n.Name.TextValue)},\"mhp\":{n.MaxHp},\"hitbox\":{F(n.HitboxRadius)}");
    }

    private static string Who(uint entityId)
    {
        var me = Plugin.ObjectTable.LocalPlayer;
        if (me != null && entityId == me.EntityId) return "me";
        var slot = SlotOf(entityId);
        if (slot.Length > 0) return slot;
        var o = Plugin.ObjectTable.SearchByEntityId(entityId);
        if (o is IBattleNpc bn && (int)bn.BattleNpcKind == NpcPartyMember) return $"n{entityId:X}";
        // Pets, summons and ground-effect objects owned by you or a party member: "<owner>.<hex id>"
        // (e.g. "me.4001A2B3", "p2.40019C01"), so their damage is credited to the owner and they're
        // never mistaken for enemies.
        if (o != null && o.OwnerId != 0 && o.OwnerId != 0xE0000000 && o.OwnerId != entityId)
        {
            var owner = SlotOf(o.OwnerId);
            if (owner.Length > 0) return $"{owner}.{entityId:X}";
        }
        if (o?.ObjectKind == ObjectKind.BattleNpc) return $"e{entityId:X}";
        return entityId == 0xE0000000 || entityId == 0 ? "" : $"o{entityId:X}"; // other players, pets, trusts
    }

    private static string SlotOf(uint entityId)
    {
        var me = Plugin.ObjectTable.LocalPlayer;
        if (me != null && entityId == me.EntityId) return "me";
        var i = 0;
        foreach (var m in Plugin.PartyList)
        {
            if (m.EntityId == me?.EntityId) continue;
            i++;
            if (m.EntityId == entityId) return $"p{i}";
        }
        return "";
    }

    private static string Job(uint id) =>
        Plugin.DataManager.GetExcelSheet<ClassJob>().GetRowOrDefault(id)?.Abbreviation.ExtractText() ?? id.ToString();

    // ================================================================ writing

    private void Write(string body)
    {
        if (writer == null) return;
        var t = (DateTime.UtcNow - started).TotalSeconds;
        writer.Write('{');
        writer.Write(string.Create(CultureInfo.InvariantCulture, $"\"t\":{t:0.000},"));
        writer.Write(body);
        writer.Write("}\n");
        EventsWritten++;
        if (EventsWritten % 200 == 0) writer.Flush();
    }

    private static string Q(string? s) => JsonSerializer.Serialize(s ?? "");
    private static string F(float f) => f.ToString("0.###", CultureInfo.InvariantCulture);
}
