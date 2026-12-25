using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using Action = Lumina.Excel.Sheets.Action;

namespace BeastmasterHelper;

/// <summary>
/// Job-quest drills on the striking dummy that Questionable doesn't do. Per step (FFXIV Wiki, Borrow and
/// Beast Mode): summon a familiar of the right class from its Battlehorn (that gives One with Nature), use
/// Borrow (needs One with Nature, uses it up; 30 s recast) to gain the kinship of the familiar's class,
/// then Beast Mode, which has turned into that kinship's action, on the dummy.
/// Wavekin (Pugil, Megalocrab) → Wave Kinship → Quelling Wave; Soulkin (Coblyn) → Soul Kinship → Soul Crush.
/// The beast has to be on one of your three Battlehorns (assigned in the Master's Bestiary); the drill only reads that.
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

    private const string BeastMode = "Beast Mode";
    private const string BorrowName = "Borrow";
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
        Plugin.Log.Information($"Beastmaster Helper drill: {drill.Name}: {why}");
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
        if ((DateTime.UtcNow - stepStarted).TotalSeconds > 90) { Stop($"{s.Action}: no luck in 90 s ({Status}), stopped."); return; }

        var dummy = Plugin.ObjectTable.OfType<IBattleNpc>()
            .Where(n => n.Name.TextValue == "Striking Dummy")
            .OrderBy(n => Vector3.Distance(n.Position, me.Position)).FirstOrDefault();
        if (dummy == null || Vector3.Distance(dummy.Position, me.Position) > 40) { Status = "Stand near a striking dummy"; return; }
        Plugin.TargetManager.Target = dummy;

        var target = ActionId(s.Action);
        var beastMode = ActionId(BeastMode);
        var borrow = ActionId(BorrowName);
        if (target == 0 || beastMode == 0 || borrow == 0) { Stop($"couldn't find {s.Action}, Beast Mode or Borrow in the game data"); return; }
        if ((DateTime.UtcNow - lastTry).TotalSeconds < 0.6 || am->AnimationLock > 0 || Plugin.Condition[ConditionFlag.Casting]) return;

        // 3. Beast Mode has turned into the action: use it on the dummy.
        if (am->GetAdjustedActionId(beastMode) == target)
        {
            var reach = Vector2.Distance(new(me.Position.X, me.Position.Z), new(dummy.Position.X, dummy.Position.Z)) - dummy.HitboxRadius - me.HitboxRadius;
            if (reach > s.Range) { Say($"{s.Action}: walking to the dummy"); travel.Walk(dummy.Position); return; }
            travel.Stop();
            var code = am->GetActionStatus(ActionType.Action, beastMode, dummy.GameObjectId);
            if (code != 0) { Say($"{s.Action}: waiting (game code {code})"); return; }
            lastTry = DateTime.UtcNow;
            if (am->UseAction(ActionType.Action, beastMode, dummy.GameObjectId))
            {
                Note($"{s.Action}: used on the dummy.");
                step++;
                stepStarted = DateTime.UtcNow.AddSeconds(1.5);
                lastTry = DateTime.UtcNow.AddSeconds(1.5);
            }
            return;
        }

        // Which Battlehorn has a beast of the right class.
        var pets = am->BeastmasterPets;
        var slot = -1;
        for (var i = 0; i < pets.Length && i < HornNames.Length; i++)
            if (s.Pets.Contains((uint)pets[i])) { slot = i; break; }
        if (slot < 0)
        {
            Stop($"{s.Action} needs a {s.Kinship} beast on one of your Battlehorns: assign it in the Master's Bestiary, then run the drill again.");
            return;
        }
        var gauge = JobGaugeManager.Instance();
        var active = gauge == null ? 0 : (int)gauge->Beastmaster.ActiveBattlehorn;

        // 2. The right familiar is out: Borrow its kinship (needs One with Nature from the summon).
        if (active == slot + 1)
        {
            if (HasStatus(me, "One with Nature"))
            {
                var code = am->GetActionStatus(ActionType.Action, borrow);
                if (code != 0)
                {
                    var left = am->GetRecastTime(ActionType.Action, borrow) - am->GetRecastTimeElapsed(ActionType.Action, borrow);
                    Say(left > 0 ? $"{s.Action}: Borrow is ready in {left:0} s" : $"{s.Action}: Borrow not usable yet (game code {code})");
                    return;
                }
                lastTry = DateTime.UtcNow;
                if (am->UseAction(ActionType.Action, borrow)) Note($"{s.Action}: Borrow (kinship from {HornNames[slot]}'s familiar).");
                return;
            }
            // One with Nature already used up (Tempered Release or an earlier Borrow): summon another beast, then this one again.
            for (var i = 0; i < pets.Length && i < HornNames.Length; i++)
                if (i != slot && pets[i] != 0) { Summon(am, i, $"{s.Action}: re-summoning for One with Nature ({HornNames[i]} first)"); return; }
            Stop($"{s.Action}: One with Nature is used up and there's no other beast on a Battlehorn to swap to. Dismiss the familiar (or let it leave), then run the drill again.");
            return;
        }

        // 1. Summon the right familiar.
        Summon(am, slot, $"{s.Action}: summoning the {s.Kinship} familiar ({HornNames[slot]})");
    }

    private void Summon(ActionManager* am, int slot, string why)
    {
        var horn = ActionId(HornNames[slot]);
        lastTry = DateTime.UtcNow.AddSeconds(1.5);
        if (horn == 0) return;
        var code = am->GetActionStatus(ActionType.Action, horn);
        if (code != 0) { Say($"{why}: waiting (game code {code})"); return; }
        if (am->UseAction(ActionType.Action, horn)) Note(why);
    }

    private static bool HasStatus(IBattleChara me, string name) =>
        me.StatusList.Any(st => st.StatusId != 0 && st.GameData.ValueNullable?.Name.ExtractText() == name);

    private void Say(string status) => Status = status;

    private void Note(string what)
    {
        Status = what;
        Plugin.Log.Information($"Beastmaster Helper drill: {what}");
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
