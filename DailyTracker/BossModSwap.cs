using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace DailyTracker;

/// <summary>
/// Questionable refuses to start a quest while BossMod Reborn is loaded and wants the original BossMod.
/// For a queued run this turns BMR off and BossMod on, then starts the run, and swaps them back once
/// every queued daily is done today and Questionable has been idle for a while. A stop or stall leaves
/// BossMod on. The swap and the quests are saved in the config, so they survive a reload or restart.
/// Also stops Questionable once the queued dailies are done (swapped or not), or it carries on to other quests.
/// </summary>
public sealed unsafe class BossModSwap : IDisposable
{
    private const string Reborn = "BossModReborn";
    private const string Original = "BossMod";
    private const int IdleSeconds = 30;

    private enum Phase { Idle, RebornOff, OriginalOn, Running, OriginalOff, RebornOn }

    private readonly Configuration config;
    private readonly QuestionableIpc qst;
    private readonly ClassSwitcher switcher;

    private Phase phase = Phase.Idle;
    private DateTime nextTick = DateTime.MinValue;
    private DateTime since = DateTime.UtcNow;      // when this phase began
    private DateTime idleSince = DateTime.MaxValue;
    private DateTime loadedAt = DateTime.MaxValue;
    private bool sent;
    private uint pendingQuest; // 0: stopped before it started
    private bool waitingSaid;
    private bool allDone; // the last queued daily was just completed: stop Questionable

    public string Status { get; private set; } = "";
    public bool Swapping => phase is Phase.RebornOff or Phase.OriginalOn;

    public BossModSwap(Configuration config, QuestionableIpc qst, ClassSwitcher switcher)
    {
        this.config = config;
        this.qst = qst;
        this.switcher = switcher;
        // A swap left over from before a reload or restart: keep watching its quests.
        if (config.BossModSwapped) Enter(Phase.Running);
        Plugin.Framework.Update += OnUpdate;
    }

    public void Dispose() => Plugin.Framework.Update -= OnUpdate;

    /// <summary>Start a queued run on the first of <paramref name="queue"/>, swapping BossMod first if needed.</summary>
    public bool Begin(IReadOnlyList<uint> queue)
    {
        var firstQuest = queue[0];
        pendingQuest = firstQuest;
        waitingSaid = false;
        allDone = false;
        config.BossModQuests = new(queue);
        config.Save();
        idleSince = DateTime.MaxValue;
        var needed = config.SwapBossMod && IsLoaded(Reborn);
        if (needed && !IsInstalled(Original))
        {
            Report("BossMod isn't installed, so BossMod Reborn stays on and Questionable may refuse to start.");
            Enter(Phase.Running);
            return switcher.Begin(firstQuest);
        }
        // Also when still swapped from a run (queued again): make sure BossMod is the one that's on.
        if (needed || config.BossModSwapped)
        {
            config.BossModSwapped = true;
            config.Save();
            if (needed) Report("Turning BossMod Reborn off and BossMod on...");
            Enter(Phase.RebornOff);
            return true;
        }
        Enter(Phase.Running); // no swap: still watch for the dailies being done
        return switcher.Begin(firstQuest);
    }

    /// <summary>The Stop button: don't start a pending run. BossMod stays on until the dailies are done.</summary>
    public void Stop()
    {
        pendingQuest = 0;
        allDone = false;
        if (config.BossModSwapped) return;
        config.BossModQuests = new();
        config.Save();
        Enter(Phase.Idle);
    }

    /// <summary>The "Put BossMod Reborn back" button: swap back now, done or not.</summary>
    public void Restore()
    {
        if (config.BossModSwapped) Enter(Phase.OriginalOff);
    }

    private void OnUpdate(IFramework framework)
    {
        if (phase == Phase.Idle || DateTime.UtcNow < nextTick) return;
        nextTick = DateTime.UtcNow.AddMilliseconds(500);
        try
        {
            if (Plugin.ObjectTable.LocalPlayer == null) { idleSince = DateTime.MaxValue; since = DateTime.UtcNow; return; }
            switch (phase)
            {
                case Phase.RebornOff:
                    if (!IsLoaded(Reborn)) Enter(Phase.OriginalOn);
                    else Send("/xldisableplugin", Reborn);
                    break;
                case Phase.OriginalOn:
                    if (!IsLoaded(Original)) { loadedAt = DateTime.MaxValue; Send("/xlenableplugin", Original); break; }
                    // Give BossMod a few seconds to set up before Questionable talks to it.
                    if (loadedAt == DateTime.MaxValue) loadedAt = DateTime.UtcNow;
                    if ((DateTime.UtcNow - loadedAt).TotalSeconds < 3) break;
                    Enter(Phase.Running);
                    if (pendingQuest == 0) break;
                    if (switcher.Begin(pendingQuest)) Status = "";
                    else Report("Questionable didn't start (open it to check).");
                    break;
                case Phase.Running:
                    Watch();
                    break;
                case Phase.OriginalOff:
                    if (!IsLoaded(Original)) Enter(Phase.RebornOn);
                    else Send("/xldisableplugin", Original);
                    break;
                case Phase.RebornOn:
                    if (IsLoaded(Reborn) || !IsInstalled(Reborn)) Done("BossMod Reborn is back on.");
                    else Send("/xlenableplugin", Reborn);
                    break;
            }
            if (phase is not (Phase.Idle or Phase.Running) && (DateTime.UtcNow - since).TotalSeconds > 30) GiveUp();
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Daily Tracker: BossMod swap failed");
            Done("The BossMod swap failed; check which one is on in /xlplugins.");
        }
    }

    private void Watch()
    {
        var qm = QuestManager.Instance();
        if (qm == null) return;
        // Remember each one as it's done: the game forgets at the daily reset.
        if (config.BossModQuests.RemoveAll(q => qm->IsDailyQuestCompleted((ushort)(q & 0xFFFF))) > 0)
        {
            config.Save();
            allDone = config.BossModQuests.Count == 0;
        }

        var c = Plugin.Condition;
        if (allDone)
        {
            // Let the turn-in finish first.
            if (c[ConditionFlag.OccupiedInQuestEvent] || c[ConditionFlag.OccupiedInEvent] ||
                c[ConditionFlag.OccupiedInCutSceneEvent] || c[ConditionFlag.WatchingCutscene]) return;
            allDone = false;
            switcher.Stop();
            if (qst.IsRunning)
            {
                qst.Stop();
                Report("All queued dailies are done; stopped Questionable.");
                return;
            }
        }
        if (!config.BossModSwapped)
        {
            if (config.BossModQuests.Count == 0) Enter(Phase.Idle);
            return;
        }
        if (qst.IsRunning || switcher.Switching || c[ConditionFlag.InCombat] || c[ConditionFlag.BetweenAreas])
        {
            idleSince = DateTime.MaxValue;
            waitingSaid = false;
            return;
        }
        if (idleSince == DateTime.MaxValue) idleSince = DateTime.UtcNow;
        if ((DateTime.UtcNow - idleSince).TotalSeconds < IdleSeconds) return;
        var left = config.BossModQuests.Count;
        if (left > 0)
        {
            if (waitingSaid) return;
            waitingSaid = true;
            Report($"Questionable stopped with {left} queued {(left == 1 ? "daily" : "dailies")} not done, so BossMod stays on. " +
                   "Queue again, or use Put BossMod Reborn back.");
            return;
        }
        switcher.Stop();
        Report("Society dailies are done; putting BossMod Reborn back...");
        Enter(Phase.OriginalOff);
    }

    private void GiveUp()
    {
        if (phase is Phase.RebornOff or Phase.OriginalOn)
        {
            Report("Couldn't swap to BossMod; putting BossMod Reborn back. Not starting Questionable.");
            Enter(Phase.OriginalOff);
        }
        else Done("Couldn't put BossMod Reborn back on; turn it on in /xlplugins.");
    }

    private void Enter(Phase next)
    {
        phase = next;
        since = DateTime.UtcNow;
        idleSince = DateTime.MaxValue;
        loadedAt = DateTime.MaxValue;
        sent = false;
    }

    private void Done(string message)
    {
        config.BossModSwapped = false;
        config.BossModQuests = new();
        config.Save();
        Report(message);
        Enter(Phase.Idle);
    }

    // Once per phase: Dalamud takes a couple of seconds to load or unload.
    private void Send(string command, string plugin)
    {
        if (sent) return;
        sent = true;
        Plugin.Log.Information($"Daily Tracker: {command} {plugin}");
        Plugin.CommandManager.ProcessCommand($"{command} {plugin}");
    }

    private void Report(string message)
    {
        Status = message;
        Plugin.Log.Information("Daily Tracker: " + message);
        Plugin.ChatGui.Print("[Daily Tracker] " + message);
    }

    private static bool IsInstalled(string name) =>
        Plugin.PluginInterface.InstalledPlugins.Any(p => p.InternalName == name);

    private static bool IsLoaded(string name) =>
        Plugin.PluginInterface.InstalledPlugins.Any(p => p.InternalName == name && p.IsLoaded);
}
