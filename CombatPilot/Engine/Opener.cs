using System;
using System.Collections.Generic;
using System.Linq;
using CombatPilot.Jobs;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace CombatPilot.Engine;

/// <summary>
/// Plays a job file's opener step by step: each step is a GCD, then the oGCDs woven after it.
/// Started by an in-game countdown (the first action goes out Prepull seconds before 0, e.g.
/// Tomahawk at -0.7 s) or from the bar. It hands back to the planner when it's done, or when it
/// goes off script (a different GCD went out twice, or a step couldn't be pressed for 2 GCDs);
/// the planner then continues from whatever state the opener left.
/// </summary>
public sealed unsafe class OpenerRunner
{
    public OpenerDef? Def { get; private set; }
    public bool Active { get; private set; }
    public int Step { get; private set; }
    public string Status { get; private set; } = "";

    private bool gcdDone;
    private int weave;
    private int offScript;
    private DateTime slotSince = DateTime.MaxValue;
    private readonly OpenerTargetGate targetGate = new();
    private bool firedThisCountdown;
    private readonly HashSet<string> prepullDone = new();
    private readonly Dictionary<string, (int Count, DateTime Last)> prepullTries = new();
    private float lastCountdown;

    /// <summary>
    /// A countdown was called off (it vanished with time still left). Until combat starts some other
    /// way or a new countdown begins, Combat Pilot won't start a fight on its own.
    /// </summary>
    public bool CancelHold { get; private set; }

    /// <summary>Call every frame: spots a countdown being cancelled.</summary>
    public void WatchCountdown(bool inCombat)
    {
        var cd = Countdown();
        if (cd != null) { CancelHold = false; lastCountdown = cd.Value; return; }
        // No countdown: the next one may fire the opener again. (CheckCountdown only runs while a countdown
        // is up, so resetting there never happened: every countdown after the first was ignored.)
        firedThisCountdown = false; prepullDone.Clear(); prepullTries.Clear();
        if (lastCountdown > 0.3f && !inCombat)
        {
            CancelHold = true;
            Status = "Countdown cancelled: not pulling";
            Plugin.ChatGui.Print("[Combat Pilot] Countdown cancelled: not pulling.");
            if (Active) { Active = false; targetGate.Reset(); Plugin.Log.Debug("[Pilot] opener stopped: countdown cancelled"); }
        }
        lastCountdown = 0;
        if (inCombat) CancelHold = false;
    }

    /// <summary>The countdown's seconds left, or null when none is running.</summary>
    public static float? Countdown()
    {
        var agent = AgentCountDownSettingDialog.Instance();
        if (agent == null || !agent->Active || agent->TimeRemaining <= 0) return null;
        return agent->TimeRemaining;
    }

    /// <summary>The chosen opener, if your level has what it was written for (else the planner opens).</summary>
    public static OpenerDef? Pick(JobBinding job, JobToggles t) =>
        job.Def.Openers.Where(o => o.MinLevel <= job.Level).FirstOrDefault(o => o.Name == t.Opener)
        ?? job.Def.Openers.FirstOrDefault(o => o.MinLevel <= job.Level);

    /// <summary>
    /// Countdown watch: when it reaches the opener's prepull time, returns the first GCD to press
    /// (and starts the opener). Null otherwise.
    /// </summary>
    public BoundAction? CheckCountdown(JobBinding job, JobToggles t, GameState g)
    {
        var cd = Countdown();
        if (cd == null) { firedThisCountdown = false; prepullDone.Clear(); prepullTries.Clear(); if (!Active) Status = ""; return null; }
        var def = Pick(job, t);
        if (def == null || !t.OpenerOnCountdown || Active || firedThisCountdown) return null;
        // Pre-pull presses (Meikyo Shisui at -14 s), each once per countdown, when its time comes.
        foreach (var p in def.PrepullPresses)
        {
            if (prepullDone.Contains(p.Action) || cd > p.At || cd < def.Prepull) continue;
            if (!job.ByName.TryGetValue(p.Action, out var pa)) { prepullDone.Add(p.Action); continue; }
            // Done once its effect shows (a motif's canvas) or after a few tries; a press the game refused
            // (queued or locked, as Pictomancer's first motif was) is tried again 0.6 s later.
            var effect = pa.Def.Grants.FirstOrDefault(gr => gr.Status != null)?.Status;
            prepullTries.TryGetValue(p.Action, out var tries);
            if ((effect != null && g.Statuses.ContainsKey(effect)) || tries.Count >= 5) { prepullDone.Add(p.Action); continue; }
            if ((DateTime.UtcNow - tries.Last).TotalSeconds < 0.6) return null;
            prepullTries[p.Action] = (tries.Count + 1, DateTime.UtcNow);
            if (effect == null) prepullDone.Add(p.Action);
            Status = $"Opener \"{def.Name}\": pre-pull {p.Action}";
            return pa;
        }
        Status = $"Opener \"{def.Name}\" at {def.Prepull:0.0}s ({cd:0.0}s left)" + (g.HasTarget ? "" : " - no target yet");
        if (cd > def.Prepull || !g.HasTarget) return null;
        firedThisCountdown = true;
        Start(def);
        return job.ByName.GetValueOrDefault(def.Steps[0][0]);
    }

    public void Start(OpenerDef def)
    {
        targetGate.Reset();
        Def = def;
        Active = true;
        Step = 0;
        gcdDone = false;
        weave = 0;
        offScript = 0;
        slotSince = DateTime.UtcNow;
        Status = $"Opener \"{def.Name}\": step 1/{def.Steps.Count}";
        Plugin.Log.Debug($"[Pilot] opener {def.Name} started");
    }

    /// <summary>A new job: forget the old job's opener (its steps and status).</summary>
    public void Reset()
    {
        targetGate.Reset();
        Active = false; Def = null; Step = 0; Status = "";
        firedThisCountdown = false; prepullDone.Clear(); prepullTries.Clear();
    }

    public void Stop(string why)
    {
        if (!Active) return;
        targetGate.Reset();
        Active = false;
        Status = $"Opener {why}";
        Plugin.Log.Debug($"[Pilot] opener stopped: {why}");
    }

    /// <summary>Preserve the current GCD and weave index over transient target loss, including its slot-age timer.
    /// Hand back once the grace window expires, or when a fight that actually started ends.</summary>
    public OpenerTargetAction TargetAvailability(bool inCombat, GameState g, DateTime now)
    {
        var action = targetGate.Check(Active, inCombat, g.HasTarget, now, g.GcdLength);
        if (action == OpenerTargetAction.Stop) Stop(inCombat ? "target unavailable; normal rotation resumes on return" : "ended (fight over)");
        else if (action == OpenerTargetAction.Hold) Status = $"Opener step {Step + 1}: waiting for target";
        else if (targetGate.ResumedAfter > TimeSpan.Zero && slotSince != DateTime.MaxValue) slotSince += targetGate.ResumedAfter;
        return action;
    }

    /// <summary>The opener's action for this slot, or null (nothing to press now).</summary>
    public BoundAction? Next(JobBinding job, GameState g, bool forGcd, bool potionsOn)
    {
        if (!Active || Def == null) return null;
        if (forGcd)
        {
            if (gcdDone) { Step++; gcdDone = false; weave = 0; slotSince = DateTime.UtcNow; }
            while (Step < Def.Steps.Count && !job.ByName.ContainsKey(Def.Steps[Step][0])) Step++; // not at this level
            if (Step >= Def.Steps.Count) { Stop("done"); return null; }
            Status = $"Opener \"{Def.Name}\": step {Step + 1}/{Def.Steps.Count}";
            var stepAction = job.ByName[Def.Steps[Step][0]];
            // A step the job file says can't go now (its buff never came) won't come right by waiting:
            // hand over to the planner at once instead of after two GCDs (Pictomancer lost 7 s that way).
            var age = (DateTime.UtcNow - slotSince).TotalSeconds;
            if (age > 0.3 && g.GcdRemaining <= 0.05 && !Sim.From(g).Allowed(stepAction, job))
            {
                Stop($"off script ({Def.Steps[Step][0]} not possible now)");
                return null;
            }
            // A multi-button step (Technical Step ~7 s) gets its own length, not one GCD (0.27.2).
            var slot = stepAction.Def.Sequence != null ? stepAction.GcdTimeAt(g.GcdLength) : g.GcdLength;
            if (age > slot + g.GcdLength + 0.5)
            {
                Stop($"off script (couldn't press {Def.Steps[Step][0]})");
                return null;
            }
            return job.ByName[Def.Steps[Step][0]];
        }
        if (!gcdDone || Step >= Def.Steps.Count) return null;
        var cur = Def.Steps[Step];
        while (weave < cur.Count - 1)
        {
            var name = cur[1 + weave];
            if ((name == JobBinding.PotionName && !potionsOn) || !job.ByName.TryGetValue(name, out var w)) { weave++; continue; }
            return w;
        }
        return null;
    }

    public void WeavePressed() => weave++;

    /// <summary>The opener's GCDs still to come, as a plan auto-move can read (positionals during the opener).</summary>
    public Decision? Upcoming()
    {
        if (!Active || Def == null) return null;
        var d = new Decision();
        for (var i = Math.Max(0, Step + (gcdDone ? 1 : 0)); i < Def.Steps.Count; i++) d.Path.Add(Def.Steps[i][0]);
        return d;
    }

    /// <summary>Skip this step's GCD (and its weaves): e.g. a jump that would land in a danger zone.</summary>
    public void SkipGcd()
    {
        if (!Active || Def == null || Step >= Def.Steps.Count) return;
        gcdDone = true;
        weave = Def.Steps[Step].Count;
    }

    /// <summary>A GCD went out (seen from the recast timer).</summary>
    public void OnGcdUsed(string name)
    {
        if (!Active || Def == null || Step >= Def.Steps.Count) return;
        if (gcdDone) return; // the next slot hasn't been asked for yet
        gcdDone = true;
        weave = 0;
        if (name != Def.Steps[Step][0] && ++offScript >= 2) Stop("off script (different GCDs went out)");
    }
}
