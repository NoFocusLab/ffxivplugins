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
/// The job quest step "Perform an Infinitive Combo" on the striking dummy, from the game's own help (Jay's
/// screenshots, 2026-12-11), with your Cu Sith out:
///   1. Three stacks of Mastered Instinct (instinctual/intentional combos): Combat Pilot's rotation builds them;
///      the drill pauses it at the third.
///   2. A Moonstalker intentional combo: the familiar's Trick, then Mistral Axe (gives Moonstalker, 7 s).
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
        var stacksNow = Stacks(me, "Mastered Instinct");
        // Step 1 is Combat Pilot's (it knows how the axes chain into instinctual combos); everything after is ours.
        if (stacksNow >= 3 || rallyAt != DateTime.MinValue) pilot.Pause();

        if (HasStatus(me, "Universality") || (rallyAt != DateTime.MinValue && Stacks(me, "Mastered Instinct") == 0 && lastAxe is "Brutal Rage" or "Risen Fall"))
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

        var stacks = Stacks(me, "Mastered Instinct");
        var moon = HasStatus(me, "Moonstalker");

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
            if (Ready(am, "Rally") && Use(am, "Rally", 0xE0000000)) { rallyAt = DateTime.UtcNow; Note("step 3: Rally (three stacks -> 250 gauge)"); lastTry = DateTime.UtcNow.AddSeconds(0.8); }
            else Status = "step 3: waiting for Rally";
            return;
        }

        // 2. Three stacks: Trick, then Mistral Axe for Moonstalker.
        if (stacks >= 3)
        {
            // Mistral Axe needs 100 gauge: the basic combo builds it (Smash Axe, Axeblade Bite +13, Shieldsplitter +15)
            // before the Trick, so the Trick isn't wasted.
            if (!Ready(am, "Mistral Axe", dummy) && (DateTime.UtcNow - trickAt).TotalSeconds > 6)
            {
                var combo = am->Combo.Action;
                var next = combo == Id("Axeblade Bite") ? "Shieldsplitter" : combo == Id("Smash Axe") ? "Axeblade Bite" : "Smash Axe";
                if (Ready(am, next, dummy) && Use(am, next, dummy.GameObjectId)) { Note($"step 2: {next} (gauge for Mistral Axe)"); lastTry = DateTime.UtcNow.AddSeconds(0.8); }
                else Status = "step 2: building gauge for Mistral Axe";
                return;
            }
            if ((DateTime.UtcNow - trickAt).TotalSeconds > 6)
            {
                if (Ready(am, "Trick", dummy) && Use(am, "Trick", dummy.GameObjectId)) { trickAt = DateTime.UtcNow; Note("step 2: Cu Sith's Trick"); lastTry = DateTime.UtcNow.AddSeconds(0.8); return; }
                // Trick needs the familiar's TP: Rallying Cheer gives some.
                if (Ready(am, "Rallying Cheer") && Use(am, "Rallying Cheer", 0xE0000000)) { Note("step 2: Rallying Cheer (TP for the Trick)"); return; }
                Status = "step 2: waiting for Trick (the familiar's TP)";
                return;
            }
            if (Ready(am, "Mistral Axe", dummy) && Use(am, "Mistral Axe", dummy.GameObjectId))
            {
                moonAt = DateTime.UtcNow; lastAxe = "Mistral Axe"; attempts++;
                Note("step 2: Mistral Axe after the Trick (Moonstalker)");
                lastTry = DateTime.UtcNow.AddSeconds(1);
            }
            else Status = "step 2: waiting for Mistral Axe";
            return;
        }

        // 1. Three stacks. The axes take 100 gauge each and use all of it, so the drill can't chain them itself from
        //    an empty gauge (0.7.0 sat "waiting for an axe" for 4 minutes): Combat Pilot plays its rotation on the
        //    dummy until the third stack, then the drill takes over (CP is paused the moment it reads 3).
        if (!Plugin.Condition[ConditionFlag.InCombat])
        {
            if (Ready(am, "Smash Axe", dummy) && Use(am, "Smash Axe", dummy.GameObjectId)) { Note("step 1: pulling the dummy"); lastTry = DateTime.UtcNow.AddSeconds(1); }
            else Status = $"step 1: can't pull the dummy yet (Smash Axe {Id("Smash Axe")}, game code {am->GetActionStatus(ActionType.Action, Id("Smash Axe"), dummy.GameObjectId)})";
            return;
        }
        pilot.Resume();
        Status = $"step 1: Combat Pilot building Mastered Instinct ({stacks}/3)";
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
