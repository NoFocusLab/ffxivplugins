using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Action = Lumina.Excel.Sheets.Action;

namespace BeastmasterHelper;

/// <summary>
/// The job quest step "Perform an Infinitive Combo" on the striking dummy, from the game's own help (the owner's
/// screenshots, 2026-12-11), with your Cu Sith out:
///   1+2. Cu Sith's Trick (Rampant, red) then Mistral Axe (Durant, blue) within 7 s: a combo finished by your own
///      skill (+1 Mastered Instinct) that runs clockwise on the Inner Compass (a Moonstalker intentional combo).
///      Repeated until the third stack; the basic combo builds the 100 TP each Mistral Axe takes meanwhile.
///   3. Rally: spends the three stacks for 250 gauge, which turns the axes into their 250 skills.
///   4. Within those 7 s, a Sunstrider skill: Brutal Rage (on Avalanche Axe) or Risen Fall (on Spinning Axe).
/// Combat Pilot is paused while it runs.
/// </summary>
public sealed unsafe class InfinitiveDrill : IDisposable
{
    private static readonly string[] HornNames = { "First Battlehorn", "Second Battlehorn", "Third Battlehorn" };

    private readonly Travel travel;
    private readonly PilotIpc pilot;
    private DateTime lastTry, started, trickAt = DateTime.MinValue, moonAt = DateTime.MinValue, rallyAt = DateTime.MinValue;
    private int hornTry, attempts;
    private string lastAxe = "";

    public bool Running { get; private set; }
    private string status = "";
    /// <summary>Every change is logged (0.7.1 sat 7 minutes on a step that only showed in the window).</summary>
    public string Status
    {
        get => status;
        private set { if (value != status) Plugin.Log.Information($"Beastmaster Helper infinitive status: {value}"); status = value; }
    }
    public const string Name = "Perform an Infinitive Combo (Cu Sith)";

    public InfinitiveDrill(Travel travel, PilotIpc pilot)
    {
        this.travel = travel;
        this.pilot = pilot;
        Plugin.Framework.Update += OnUpdate;
    }

    public void Dispose() => Plugin.Framework.Update -= OnUpdate;

    public void Start()
    {
        Running = true;
        started = DateTime.UtcNow;
        hornTry = 0; attempts = 0; lastAxe = "";
        trickAt = moonAt = rallyAt = DateTime.MinValue;
        Note("starting");
        Plugin.ChatGui.Print($"[Beastmaster Helper] {Name}: started.");
    }

    public void Stop(string why)
    {
        if (!Running) return;
        Running = false;
        Plugin.ChatGui.Print($"[Beastmaster Helper] {Name}: {why}");
        Plugin.Log.Information($"Beastmaster Helper infinitive: {why}");
        Status = why;
        travel.Stop();
        pilot.Resume();
    }

    private void OnUpdate(IFramework _)
    {
        if (!Running) return;
        try { Tick(); }
        catch (Exception ex) { Plugin.Log.Error(ex, "Beastmaster Helper: infinitive drill"); Stop("stopped (error, see /xllog)"); }
    }

    private void Tick()
    {
        var me = Plugin.ObjectTable.LocalPlayer;
        var am = ActionManager.Instance();
        if (me == null || am == null) return;
        if (me.ClassJob.RowId != CaptureRunner.BeastmasterJob) { Stop("switch to Beastmaster first"); return; }
        if ((DateTime.UtcNow - started).TotalMinutes > 8) { Stop($"no luck in 8 minutes ({Status}), stopped."); return; }
        pilot.Pause();

        if (HasStatus(me, "Universality"))
        { Stop("done: Universality. Check the quest log; run it again if it didn't count."); return; }

        var dummy = Plugin.ObjectTable.OfType<IBattleNpc>()
            .Where(n => n.Name.TextValue.Contains("Dummy", StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => Vector3.Distance(n.Position, me.Position)).FirstOrDefault();
        if (dummy == null || Vector3.Distance(dummy.Position, me.Position) > 40) { Status = "Stand near a striking dummy"; return; }
        Plugin.TargetManager.Target = dummy;
        if ((DateTime.UtcNow - lastTry).TotalSeconds < 0.5 || am->AnimationLock > 0 || Plugin.Condition[ConditionFlag.Casting]) return;

        // Cu Sith out (the quest asks for it): blow the horns in turn until the familiar is a Cu Sith.
        // The familiar: anything of yours that's alive (its sub-kind isn't reliable for BST familiars).
        var mine = Plugin.ObjectTable.OfType<IBattleNpc>().Where(n => n.OwnerId == me.EntityId && !n.IsDead && n.BattleNpcKind != BattleNpcSubKind.Buddy).ToList();
        var fam = mine.FirstOrDefault(n => n.Name.TextValue.Contains("Cu Sith", StringComparison.OrdinalIgnoreCase)) ?? mine.FirstOrDefault();
        if (fam == null || !fam.Name.TextValue.Contains("Cu Sith", StringComparison.OrdinalIgnoreCase))
        {
            pilot.Pause();   // Combat Pilot summons familiars of its own
            if (hornTry >= HornNames.Length * 2) { Stop("couldn't get Cu Sith out: put it on one of your Battlehorns in the Master's Bestiary, then run it again."); return; }
            var horn = HornNames[hornTry % HornNames.Length];
            lastTry = DateTime.UtcNow.AddSeconds(2);
            if (Ready(am, horn) && Use(am, horn, 0xE0000000)) { hornTry++; Note($"summoning: {horn} (looking for Cu Sith)"); }
            else
            {
                var code = am->GetActionStatus(ActionType.Action, Id(horn));
                Status = $"looking for Cu Sith: {horn} not usable (game code {code}); familiar out: {fam?.Name.TextValue ?? "none"}";
                if (code is not 0 and not 582) hornTry++;   // empty horn: next
            }
            return;
        }

        // In reach of the dummy (the axes are melee).
        var reach = Vector2.Distance(new(me.Position.X, me.Position.Z), new(dummy.Position.X, dummy.Position.Z)) - dummy.HitboxRadius - me.HitboxRadius;
        if (reach > 2.5f) { Status = "walking to the dummy"; travel.Walk(dummy.Position); return; }
        travel.Stop();

        // Mastered Instinct and the affinity live in the job gauge, not in your statuses (0.7.3 read 0/3 through
        // five Moonstalker combos and never went on to Rally): BeastmasterGauge.InstinctState bits 2-3 (byte 0x10).
        var stacks = MasteredInstinct();
        var moon = HasStatus(me, "Moonstalker") || (DateTime.UtcNow - moonAt).TotalSeconds < 6;

        // 4. After Rally: a Sunstrider skill (Brutal Rage on Avalanche Axe, Risen Fall on Spinning Axe), within 7 s.
        if (rallyAt != DateTime.MinValue && (DateTime.UtcNow - rallyAt).TotalSeconds < 8)
        {
            foreach (var (press, skill) in new[] { ("Avalanche Axe", "Brutal Rage"), ("Spinning Axe", "Risen Fall") })
                if (am->GetAdjustedActionId(Id(press)) == Id(skill) && Ready(am, press, dummy) && Use(am, press, dummy.GameObjectId))
                { lastAxe = skill; Note($"step 4: {skill} (Sunstrider) - Universality"); lastTry = DateTime.UtcNow.AddSeconds(2); return; }
            Status = "step 4: waiting for Brutal Rage / Risen Fall";
            return;
        }
        if (rallyAt != DateTime.MinValue && lastAxe is "Brutal Rage" or "Risen Fall") { Stop("done: Brutal Rage/Risen Fall after the Moonstalker combo. Check the quest log; run it again if it didn't count."); return; }
        if (rallyAt != DateTime.MinValue) { rallyAt = DateTime.MinValue; Note("step 4 missed the 7 s window: building stacks again"); }

        // 3. Moonstalker up and three stacks: Rally (250 gauge).
        if (moon && stacks >= 3 && (DateTime.UtcNow - moonAt).TotalSeconds < 6)
        {
            if (Ready(am, "Rally") && Use(am, "Rally", 0xE0000000)) { rallyAt = DateTime.UtcNow; Note($"step 3: Rally (three stacks -> 250 gauge; gauge {GaugeBytes()})"); lastTry = DateTime.UtcNow.AddSeconds(0.8); }
            else Status = $"step 3: waiting for Rally (game code {am->GetActionStatus(ActionType.Action, Id("Rally"))})";
            return;
        }

        // The combos (the Inner Compass, clockwise Rampant red > Durant blue > Eldritch yellow > Volant green): two
        // instinctual skills within 7 s make a combo; one finished by your own skill gives a Mastered Instinct stack;
        // red then blue is a Moonstalker intentional combo. Cu Sith's Trick is red and Mistral Axe blue, so every
        // Trick -> Mistral Axe is both. 0.7.1 left this to Combat Pilot, which built none in 80 s.
        // 2. The Trick went off: Mistral Axe inside the 7 s.
        if ((DateTime.UtcNow - trickAt).TotalSeconds < 6)
        {
            if (Ready(am, "Mistral Axe", dummy) && Use(am, "Mistral Axe", dummy.GameObjectId))
            {
                moonAt = DateTime.UtcNow; lastAxe = "Mistral Axe"; trickAt = DateTime.MinValue;
                Note($"Trick -> Mistral Axe: Moonstalker combo (Mastered Instinct was {stacks}/3; gauge {GaugeBytes()})");
                lastTry = DateTime.UtcNow.AddSeconds(1);
            }
            else Status = "waiting to follow the Trick with Mistral Axe";
            return;
        }
        // 1. Both ready (your TP 100+ for Mistral Axe, Cu Sith's 100+ for its Trick): Trick first.
        var axeReady = Ready(am, "Mistral Axe", dummy);
        if (axeReady && Ready(am, "Trick", dummy))
        {
            if (Use(am, "Trick", dummy.GameObjectId)) { trickAt = DateTime.UtcNow; Note($"Cu Sith's Trick (red) - Mistral Axe next (Mastered Instinct {stacks}/3)"); lastTry = DateTime.UtcNow.AddSeconds(0.6); }
            return;
        }
        // Cu Sith short of TP: Rallying Cheer gives it some.
        if (axeReady && Ready(am, "Rallying Cheer") && Use(am, "Rallying Cheer", 0xE0000000)) { Note("Rallying Cheer (TP for Cu Sith's Trick)"); return; }
        // Otherwise the basic combo builds your TP (Axeblade Bite +13, Shieldsplitter +15) while Cu Sith's builds.
        var combo = am->Combo.Action;
        var next = combo == Id("Axeblade Bite") ? "Shieldsplitter" : combo == Id("Smash Axe") ? "Axeblade Bite" : "Smash Axe";
        if (Ready(am, next, dummy) && Use(am, next, dummy.GameObjectId)) { Note($"{next} (TP; Mistral Axe {(axeReady ? "ready" : "not ready")}, Trick not ready; Mastered Instinct {stacks}/3)"); lastTry = DateTime.UtcNow.AddSeconds(0.8); }
        else Status = $"building TP (Mastered Instinct {stacks}/3)";
    }

    private static bool Ready(ActionManager* am, string name, IGameObject? target = null)
    {
        var id = Id(name);
        return id != 0 && am->GetActionStatus(ActionType.Action, id, target?.GameObjectId ?? 0xE0000000) == 0;
    }

    private static bool Use(ActionManager* am, string name, ulong target)
    {
        var id = Id(name);
        return id != 0 && am->UseAction(ActionType.Action, id, target);
    }

    private static int MasteredInstinct()
    {
        var m = JobGaugeManager.Instance();
        if (m == null) return 0;
        var raw = (byte*)&m->Beastmaster;
        return (raw[0x10] >> 2) & 3;
    }

    /// <summary>The gauge's bytes 0x08-0x10 (TP, pet TP, ..., combo state, affinity, chain, kinship, instincts) for the log.</summary>
    private static string GaugeBytes()
    {
        var m = JobGaugeManager.Instance();
        if (m == null) return "-";
        var raw = (byte*)&m->Beastmaster;
        return string.Join(" ", Enumerable.Range(0x08, 9).Select(i => raw[i].ToString("X2")));
    }

    private static bool HasStatus(IBattleChara c, string name) =>
        c.StatusList.Any(st => st.StatusId != 0 && st.GameData.ValueNullable?.Name.ExtractText() == name);

    private static int Stacks(IBattleChara c, string name) =>
        c.StatusList.Where(st => st.StatusId != 0 && st.GameData.ValueNullable?.Name.ExtractText() == name).Select(st => (int)st.Param).DefaultIfEmpty(0).Max();

    private void Note(string what)
    {
        Status = what;
        Plugin.Log.Information($"Beastmaster Helper infinitive: {what}");
    }

    private static readonly Dictionary<string, uint> Ids = new();

    /// <summary>The non-PvP action of that name, Beastmaster's own first.</summary>
    private static uint Id(string name)
    {
        if (Ids.TryGetValue(name, out var id)) return id;
        var rows = Plugin.DataManager.GetExcelSheet<Action>().Where(r => !r.IsPvP && r.Name.ExtractText() == name).ToList();
        id = rows.OrderByDescending(r => r.ClassJob.RowId == CaptureRunner.BeastmasterJob).ThenByDescending(r => r.IsPlayerAction)
                 .Select(r => r.RowId).FirstOrDefault();
        Ids[name] = id;
        return id;
    }
}
