using System;
using System.Collections.Generic;
using System.Linq;
using CombatPilot.Jobs;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace CombatPilot.Engine;

/// <summary>
/// Presses a multi-button action in order (Ninja: Ten, Chi, then Ninjutsu, which the game turns into
/// Raiton). The planner sees it as one GCD; while it runs, nothing else is planned or pressed.
/// Each step goes out as soon as the game accepts it; it gives up after 6 s (moved, interrupted, a
/// wrong mudra) and the planner carries on from whatever state that left.
/// </summary>
public sealed unsafe class SequenceRunner
{
    private BoundAction? action;
    private List<string> steps = new();
    private int index;
    private DateTime started, lastPress;
    private string? finished;
    private bool refusedLogged;

    /// <summary>Steps still to press.</summary>
    public bool Running => action != null;
    /// <summary>Called before a step that hits the target (the Pilot stops auto-move).</summary>
    public System.Action? onPress;
    /// <summary>Notes for the fight log (timeouts, a dance already over).</summary>
    public System.Action<string>? note;
    public string Status { get; private set; } = "";

    public void Start(BoundAction a)
    {
        action = a;
        steps = a.Def.Sequence ?? new();
        index = 0;
        started = DateTime.UtcNow;
        lastPress = DateTime.MinValue;
        finished = null;
        refusedLogged = false;
        Status = $"{a.Name}: {string.Join(" > ", steps)}";
        Plugin.Log.Debug($"[Pilot] sequence {Status}");
    }

    /// <summary>
    /// Take over a dance already under way (Dancer: started by the opener or by hand, or a sequence that
    /// timed out): carry on from its steps. Seen live: the planner pressed Fountain mid-dance and the game
    /// sent Entrechat, 8-10 s lost per dance.
    /// </summary>
    public void Resume(BoundAction a, int from)
    {
        Start(a);
        index = Math.Min(from, steps.Count - 1);
        Status = $"{a.Name} (taken over): {string.Join(" > ", steps.Skip(index))}";
    }

    public void Abort(string why)
    {
        if (action == null) return;
        Plugin.Log.Debug($"[Pilot] sequence {action.Name} stopped: {why}");
        Status = $"{action.Name} stopped: {why}";
        action = null;
    }

    /// <summary>
    /// The name to log for the GCD that just went out: the whole sequence's name once its last
    /// button is pressed (so the opener and reports see "Raiton", not "Ninjutsu").
    /// </summary>
    public string? TakeFinished()
    {
        var f = finished;
        finished = null;
        return f;
    }

    /// <summary>Press the next step if the game will take it. Returns true while the sequence owns the frame.</summary>
    public bool Tick(JobBinding job, GameState g)
    {
        if (action == null) return false;
        var now = DateTime.UtcNow;
        // No progress for 4 s: give up (a Technical Step takes ~7 s in all, so the clock restarts on each press).
        if ((now - started).TotalSeconds > 4) { note?.Invoke($"{action.Name}: timed out at step {index + 1}/{steps.Count}"); Abort("timed out"); return false; }
        if (index >= steps.Count) { action = null; return false; }
        // Dancer: the game started the dance (step 1 went out) even if UseAction said no. Seen live 0.26:
        // "timed out at step 1/6" with the dance under way, then "took over a Technical Step under way"
        // ~4 s later, every Technical Step (6.7 s idle at 47 s, the opener off script). Go by the gauge.
        if (index == 0 && steps.Count > 1 && steps.Contains(JobBinding.DanceStep) && job.IsDancing())
        {
            var needed = steps.Count(x => x == JobBinding.DanceStep);
            index = Math.Min(1 + job.DanceStepsDone(), steps.Count - 1);
            if (job.DanceStepsDone() >= needed) index = steps.Count - 1;
            started = now;
            Plugin.Log.Debug($"[Pilot] sequence {action.Name}: dance under way, on to step {index + 1}/{steps.Count}");
        }
        if ((now - lastPress).TotalSeconds < 0.3) return true;

        var am = ActionManager.Instance();
        if (am == null) return true;
        uint id;
        if (steps[index] == JobBinding.DanceStep)
        {
            // Dancer: the step the dance asks for next (the gauge names it).
            var dancing = job.IsDancing();
            // The dance is over (finished by hand, or it ran out): nothing left to press.
            if (!dancing && index > 0) { note?.Invoke($"{action.Name}: dance already over at step {index + 1}"); action = null; return false; }
            id = job.NextDanceStep();
            if (id == 0)
            {
                // All the steps are done (some went out before we took over): straight to the finish. Only
                // when the gauge says so: right after a step the next one can read 0 for a moment, and
                // finishing then cost Technical Finish two of its four steps (seen live, 0.24).
                var needed = steps.Count(x => x == JobBinding.DanceStep);
                if (dancing && job.DanceStepsDone() >= needed && steps.Count > 0) index = steps.Count - 1;
                return true;
            }
        }
        else if (!job.ByName.TryGetValue(steps[index], out var step)) { Abort($"no action {steps[index]} at this level"); return false; }
        else id = am->GetAdjustedActionId(step.PressId);
        // Buttons that hit something (a ninjutsu, Ten Chi Jin's steps) go on your target; mudras on you.
        var row = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(id);
        // An enemy-targeted step must wait for a real damageable enemy; never send it to self
        // while a boss is invulnerable. Existing sequence timeout releases the rotation if the step expires.
        if (row?.CanTargetHostile == true && !g.HasTarget) return true;
        var target = row?.CanTargetHostile == true ? g.TargetId : 0xE000_0000UL;
        if (target != 0xE000_0000UL && Facing.Held) return true; // an attack would turn you back into a gaze
        if (target != 0xE000_0000UL) { onPress?.Invoke(); _ = Facing.Face(Plugin.TargetManager.Target); }
        if (am->GetActionStatus(ActionType.Action, id, target) != 0) return true; // not yet (GCD, lock)
        lastPress = now;
        if (!am->UseAction(ActionType.Action, id, target))
        {
            if (!refusedLogged) { refusedLogged = true; note?.Invoke($"{action.Name}: step {index + 1} (#{id}) press returned false (status {am->GetActionStatus(ActionType.Action, id, target)})"); }
            return true;
        }
        started = now;
        Plugin.Log.Debug($"[Pilot] sequence {action.Name}: step {index + 1}/{steps.Count} {steps[index]} (#{id})");
        index++;
        if (index >= steps.Count)
        {
            finished = action.Name;
            Status = $"{action.Name} done";
            action = null;
        }
        return true;
    }
}
