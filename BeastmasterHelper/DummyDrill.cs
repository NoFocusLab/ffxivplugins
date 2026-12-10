using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Action = Lumina.Excel.Sheets.Action;

namespace BeastmasterHelper;

/// <summary>
/// Job-quest drills on the striking dummy that Questionable doesn't do: summon a familiar of the right
/// kinship and use the action that Beast Mode (or Borrow) turns into with it.
///
/// Kinship comes from the familiar that's out (FFXIV Wiki: Quelling Wave needs Wave Kinship, Soul Crush
/// Soul Kinship; the Master's Bestiary lists Pugil and Megalocrab as Wavekin, Coblyn as Soulkin). Neither
/// action can go on a hotbar: Beast Mode changes into it when the kinship is there. The beast has to be on
/// one of your three Battlehorns (assigned in the Master's Bestiary); the drill only reads that.
/// </summary>
public sealed unsafe class DummyDrill : IDisposable
{
    public sealed record Step(string Action, string Kinship, uint[] Pets, float Range);

    public sealed record Drill(string Name, Step[] Steps);

    /// <summary>The drills it knows. Pet ids are Master's Bestiary numbers (Pugil 4, Coblyn 7, Megalocrab 9).</summary>
    public static readonly Drill[] Drills =
    {
        new("Master of the Lhu…: Quelling Wave and Soul Crush", new[]
        {
            new Step("Quelling Wave", "Wavekin (Pugil or Megalocrab)", new uint[] { 4, 9 }, 25f),
            new Step("Soul Crush", "Soulkin (Coblyn)", new uint[] { 7 }, 2.5f),
        }),
    };

    private static readonly string[] BeastModeNames = { "Beast Mode", "Borrow" };
    private static readonly string[] HornNames = { "First Battlehorn", "Second Battlehorn", "Third Battlehorn" };

    private readonly Travel travel;
    private readonly PilotIpc pilot;
    private Drill? drill;
    private int step;
    private DateTime lastTry;
    private DateTime stepStarted;

    public bool Running => drill != null;
    public string Status { get; private set; } = "";

    public DummyDrill(Travel travel, PilotIpc pilot)
    {
        this.travel = travel;
        this.pilot = pilot;
        Plugin.Framework.Update += OnUpdate;
    }

    public void Dispose() => Plugin.Framework.Update -= OnUpdate;

    public void Start(Drill d)
    {
        drill = d;
        step = 0;
        stepStarted = DateTime.UtcNow;
        Status = $"{d.Name}: starting";
        Plugin.ChatGui.Print($"[Beastmaster Helper] {d.Name}: started.");
    }

    public void Stop(string why)
    {
        if (drill == null) return;
        Plugin.ChatGui.Print($"[Beastmaster Helper] {drill.Name}: {why}");
        Status = why;
        drill = null;
        travel.Stop();
        pilot.Resume();
    }

    private void OnUpdate(IFramework _)
    {
        if (drill == null) return;
        try { Tick(); }
        catch (Exception ex) { Plugin.Log.Error(ex, "Beastmaster Helper: drill"); Stop("stopped (error, see /xllog)"); }
    }

    private void Tick()
    {
        var me = Plugin.ObjectTable.LocalPlayer;
        var am = ActionManager.Instance();
        if (me == null || am == null || drill == null) return;
        if (me.ClassJob.RowId != CaptureRunner.BeastmasterJob) { Stop("switch to Beastmaster first"); return; }
        if (step >= drill.Steps.Length) { Stop("done. Check the quest log; run it again if a step didn't count."); return; }
        pilot.Pause();

        var s = drill.Steps[step];
        if ((DateTime.UtcNow - stepStarted).TotalSeconds > 60) { Stop($"{s.Action}: no luck in 60 s, stopped."); return; }

        var dummy = Plugin.ObjectTable.OfType<IBattleNpc>()
            .Where(n => n.Name.TextValue == "Striking Dummy")
            .OrderBy(n => Vector3.Distance(n.Position, me.Position)).FirstOrDefault();
        if (dummy == null || Vector3.Distance(dummy.Position, me.Position) > 40) { Status = "Stand near a striking dummy"; return; }
        Plugin.TargetManager.Target = dummy;

        var target = ActionId(s.Action);
        if (target == 0) { Stop($"couldn't find {s.Action} in the game data"); return; }

        // Is Beast Mode (or Borrow) already that action? Then use it.
        var button = BeastModeNames.Select(ActionId).FirstOrDefault(id => id != 0 && am->GetAdjustedActionId(id) == target);
        if (button != 0)
        {
            var reach = Vector2.Distance(new(me.Position.X, me.Position.Z), new(dummy.Position.X, dummy.Position.Z)) - dummy.HitboxRadius - me.HitboxRadius;
            if (reach > s.Range) { Status = $"{s.Action}: walking to the dummy"; travel.Walk(dummy.Position); return; }
            travel.Stop();
            if ((DateTime.UtcNow - lastTry).TotalSeconds < 0.5 || am->AnimationLock > 0) return;
            Status = $"{s.Action} on the dummy";
            if (am->GetActionStatus(ActionType.Action, target, dummy.GameObjectId) != 0) return; // recast, GCD
            lastTry = DateTime.UtcNow;
            if (am->UseAction(ActionType.Action, button, dummy.GameObjectId) || am->UseAction(ActionType.Action, target, dummy.GameObjectId))
            {
                Plugin.ChatGui.Print($"[Beastmaster Helper] {s.Action}: done.");
                step++;
                stepStarted = DateTime.UtcNow.AddSeconds(1.5);
                lastTry = DateTime.UtcNow.AddSeconds(1.5); // let the animation finish
            }
            return;
        }

        // Not yet: summon a beast of that kinship from a Battlehorn.
        var pets = am->BeastmasterPets;
        var slot = -1;
        for (var i = 0; i < pets.Length && i < HornNames.Length; i++)
            if (s.Pets.Contains((uint)pets[i])) { slot = i; break; }
        if (slot < 0)
        {
            Stop($"{s.Action} needs a {s.Kinship} familiar on one of your Battlehorns: assign it in the Master's Bestiary, then run the drill again.");
            return;
        }
        if ((DateTime.UtcNow - lastTry).TotalSeconds < 3 || am->AnimationLock > 0 || Plugin.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.Casting]) return;
        var horn = ActionId(HornNames[slot]);
        Status = $"{s.Action}: summoning the {s.Kinship} familiar ({HornNames[slot]})";
        lastTry = DateTime.UtcNow;
        if (horn != 0 && am->GetActionStatus(ActionType.Action, horn) == 0) am->UseAction(ActionType.Action, horn);
    }

    private static readonly Dictionary<string, uint> Ids = new();

    /// <summary>The non-PvP action of that name, Beastmaster's own first.</summary>
    private static uint ActionId(string name)
    {
        if (Ids.TryGetValue(name, out var id)) return id;
        var rows = Plugin.DataManager.GetExcelSheet<Action>().Where(r => !r.IsPvP && r.Name.ExtractText() == name).ToList();
        id = rows.OrderByDescending(r => r.ClassJob.RowId == CaptureRunner.BeastmasterJob).ThenByDescending(r => r.IsPlayerAction)
                 .Select(r => r.RowId).FirstOrDefault();
        Ids[name] = id;
        return id;
    }
}
