using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using Lumina.Excel.Sheets;

namespace DailyTracker;

/// <summary>
/// Puts you on the right class for each allied society daily while Questionable runs them.
/// Questionable doesn't change class for these quests, so a crafter society's Carpenter quest
/// (or a combat society's quest while you're on a crafter) stalls. While a queued run is going,
/// this watches the quest Questionable is working on; when your class can't take it, it stops
/// Questionable, equips a gearset that can, and starts Questionable again on that quest.
/// </summary>
public sealed unsafe class ClassSwitcher : IDisposable
{
    private enum Phase { Idle, Watching, Switching }

    private readonly Configuration config;
    private readonly QuestionableIpc qst;
    private readonly AlliedSocieties allied;

    private Phase phase = Phase.Idle;
    private DateTime nextTick = DateTime.MinValue;
    private DateTime idleSince = DateTime.MaxValue;
    private DateTime deadline;
    private DateTime lastEquip = DateTime.MinValue;
    private int equipTries;
    private uint pendingQuest;
    private uint targetJob;
    private int targetGearset;

    private HashSet<uint>? dailyIds;
    private static readonly Dictionary<uint, uint[]> JobsForQuest = new();

    public string Status { get; private set; } = "";
    public bool Active => phase != Phase.Idle;
    public bool Switching => phase == Phase.Switching;

    public ClassSwitcher(Configuration config, QuestionableIpc qst, AlliedSocieties allied)
    {
        this.config = config;
        this.qst = qst;
        this.allied = allied;
        Plugin.Framework.Update += OnUpdate;
    }

    public void Dispose() => Plugin.Framework.Update -= OnUpdate;

    /// <summary>
    /// Start a queued run on <paramref name="firstQuest"/>: switch class first if needed, then start
    /// Questionable, and keep watching until it stops. Returns false if Questionable didn't start
    /// (only known now when no switch was needed).
    /// </summary>
    public bool Begin(uint firstQuest)
    {
        dailyIds ??= allied.All.SelectMany(s => s.Dailies).ToHashSet();
        idleSince = DateTime.MaxValue;
        if (!config.SwitchClass) { phase = Phase.Idle; return qst.Start(firstQuest); }
        if (NeedsSwitch(firstQuest, out var gs, out var job))
        {
            StartSwitch(firstQuest, gs, job);
            return phase == Phase.Switching; // false: no gearset can take it (already reported)
        }
        phase = Phase.Watching;
        Status = "";
        return qst.Start(firstQuest);
    }

    public void Stop()
    {
        phase = Phase.Idle;
        Status = "";
    }

    private void OnUpdate(IFramework framework)
    {
        if (phase == Phase.Idle || DateTime.UtcNow < nextTick) return;
        nextTick = DateTime.UtcNow.AddMilliseconds(500);
        try
        {
            if (Plugin.ObjectTable.LocalPlayer == null) { Stop(); return; }
            if (phase == Phase.Watching) Watch();
            else Switch();
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Daily Tracker: class switch failed");
            Stop();
        }
    }

    private void Watch()
    {
        if (!qst.IsRunning)
        {
            // Questionable finished (or was stopped): give it a moment in case it's between quests.
            if (idleSince == DateTime.MaxValue) idleSince = DateTime.UtcNow;
            if ((DateTime.UtcNow - idleSince).TotalSeconds > 20) Stop();
            return;
        }
        idleSince = DateTime.MaxValue;
        if (!uint.TryParse(qst.CurrentQuestId, out var id)) return;
        var quest = 0x10000u | id;
        if (dailyIds == null || !dailyIds.Contains(quest)) return; // not one of ours
        if (!NeedsSwitch(quest, out var gs, out var job)) return;
        qst.Stop();
        StartSwitch(quest, gs, job);
    }

    private void StartSwitch(uint quest, int gearset, uint job)
    {
        pendingQuest = quest;
        if (gearset < 0)
        {
            var allowed = JobsFor(quest);
            var need = allowed.Length > 4 ? "a combat job" : string.Join("/", allowed.Select(JobAbbr));
            Status = $"No gearset for {AlliedSocieties.QuestName(quest)} (needs {need}). Questionable stopped; make a gearset and queue again.";
            Plugin.ChatGui.PrintError("[Daily Tracker] " + Status);
            phase = Phase.Idle;
            return;
        }
        targetGearset = gearset;
        targetJob = job;
        equipTries = 0;
        lastEquip = DateTime.MinValue;
        deadline = DateTime.UtcNow.AddSeconds(60);
        phase = Phase.Switching;
        Status = $"Switching to {JobAbbr(job)} for {AlliedSocieties.QuestName(quest)}...";
        Plugin.ChatGui.Print("[Daily Tracker] " + Status);
    }

    private void Switch()
    {
        if (CurrentJob() == targetJob)
        {
            // Give the game a beat to settle the class change before Questionable moves on.
            if (lastEquip != DateTime.MinValue && (DateTime.UtcNow - lastEquip).TotalSeconds < 1.5) return;
            phase = Phase.Watching;
            idleSince = DateTime.MaxValue;
            var started = qst.Start(pendingQuest);
            Status = started ? "" : "Switched class, but Questionable didn't start again (open it to check).";
            if (!started) { Plugin.ChatGui.PrintError("[Daily Tracker] " + Status); phase = Phase.Idle; }
            return;
        }
        if (DateTime.UtcNow > deadline)
        {
            Status = $"Couldn't switch to {JobAbbr(targetJob)} (gearset {targetGearset + 1}) within a minute. Stopped.";
            Plugin.ChatGui.PrintError("[Daily Tracker] " + Status);
            phase = Phase.Idle;
            return;
        }
        if (Busy() || (DateTime.UtcNow - lastEquip).TotalSeconds < 3) return;
        if (equipTries >= 3)
        {
            Status = $"Gearset {targetGearset + 1} didn't equip after 3 tries (gear missing?). Stopped.";
            Plugin.ChatGui.PrintError("[Daily Tracker] " + Status);
            phase = Phase.Idle;
            return;
        }
        var gs = RaptureGearsetModule.Instance();
        if (gs == null) return;
        equipTries++;
        lastEquip = DateTime.UtcNow;
        gs->EquipGearset(targetGearset);
        Plugin.Log.Information($"Daily Tracker: on {JobAbbr(CurrentJob())}, equipping gearset {targetGearset + 1} ({JobAbbr(targetJob)}) for quest {pendingQuest}, try {equipTries}");
    }

    // ------------------------------------------------------------------ rules

    /// <summary>True when your current class can't take the quest; then the gearset (or -1) and job to switch to.</summary>
    private bool NeedsSwitch(uint quest, out int gearset, out uint job)
    {
        gearset = -1;
        job = 0;
        var jobs = JobsFor(quest);
        if (jobs.Length == 0 || jobs.Contains(CurrentJob())) return false;
        (gearset, job) = PickGearset(jobs);
        return true;
    }

    /// <summary>
    /// The classes that can take a society daily. Crafter and gatherer dailies name their class in
    /// the quest's ClassJobCategory. A daily whose category allows every class is a combat one:
    /// any Disciple of War or Magic. [Verify] that combat dailies can't be done as a crafter/gatherer.
    /// </summary>
    public static uint[] JobsFor(uint quest)
    {
        if (JobsForQuest.TryGetValue(quest, out var cached)) return cached;
        var row = Plugin.DataManager.GetExcelSheet<Quest>().GetRowOrDefault(quest);
        var jobs = new List<uint>();
        var catId = row?.ClassJobCategory0.RowId ?? 0;
        if (row?.ClassJobCategory0.ValueNullable is { } c && catId != 0)
        {
            var props = typeof(ClassJobCategory);
            foreach (var cj in Plugin.DataManager.GetExcelSheet<ClassJob>(ClientLanguage.English))
            {
                var abbr = cj.Abbreviation.ExtractText();
                if (abbr.Length == 0 || abbr == "ADV") continue;
                if (props.GetProperty(abbr)?.GetValue(c) is true) jobs.Add(cj.RowId);
            }
        }
        // Empty, or both a combat class (GLA = 1) and a crafter (CRP = 8): no single kind, so combat.
        if (jobs.Count == 0 || (jobs.Contains(1) && jobs.Contains(8)))
            jobs = Plugin.DataManager.GetExcelSheet<ClassJob>()
                .Where(j => j.ClassJobCategory.RowId is 30 or 31).Select(j => j.RowId).ToList();
        var result = jobs.ToArray();
        JobsForQuest[quest] = result;
        Plugin.Log.Debug($"Daily Tracker: quest {quest} ({AlliedSocieties.QuestName(quest)}) category {catId} -> {string.Join(",", result.Select(JobAbbr))}");
        return result;
    }

    /// <summary>
    /// Gearset for one of these classes: your chosen combat gearset if it fits, otherwise the
    /// matching gearset at the highest level (first in your gearset list on a tie).
    /// </summary>
    private (int Gearset, uint Job) PickGearset(uint[] jobs)
    {
        var gs = RaptureGearsetModule.Instance();
        if (gs == null) return (-1, 0);
        var found = new List<(int Index, uint Job)>();
        for (var i = 0; i < 100; i++)
        {
            var e = gs->GetGearset(i);
            if (e == null || !e->Flags.HasFlag(RaptureGearsetModule.GearsetFlag.Exists)) continue;
            if (jobs.Contains((uint)e->ClassJob)) found.Add((i, e->ClassJob));
        }
        if (found.Count == 0) return (-1, 0);
        if (config.CombatGearset >= 0 && found.FirstOrDefault(f => f.Index == config.CombatGearset) is { Job: not 0 } chosen)
            return chosen;
        var best = found.OrderByDescending(f => Level(f.Job)).ThenBy(f => f.Index).First();
        return best;
    }

    /// <summary>Gearsets that can be picked for combat society quests (DoW/DoM jobs): index, label.</summary>
    public static List<(int Index, string Label)> CombatGearsets()
    {
        var list = new List<(int, string)>();
        var gs = RaptureGearsetModule.Instance();
        if (gs == null) return list;
        var jobs = Plugin.DataManager.GetExcelSheet<ClassJob>();
        for (var i = 0; i < 100; i++)
        {
            var e = gs->GetGearset(i);
            if (e == null || !e->Flags.HasFlag(RaptureGearsetModule.GearsetFlag.Exists)) continue;
            var cj = jobs.GetRowOrDefault(e->ClassJob);
            if (cj == null || cj.Value.ClassJobCategory.RowId is not (30 or 31)) continue; // 30 = DoW, 31 = DoM
            list.Add((i, $"{i + 1}: {e->NameString} ({JobAbbr(e->ClassJob)} {Level(e->ClassJob)})"));
        }
        return list;
    }

    private static uint CurrentJob() => Plugin.ObjectTable.LocalPlayer?.ClassJob.RowId ?? 0;

    private static int Level(uint job)
    {
        var ps = PlayerState.Instance();
        var row = Plugin.DataManager.GetExcelSheet<ClassJob>().GetRowOrDefault(job);
        if (ps == null || row == null || row.Value.ExpArrayIndex < 0) return 0;
        return ps->ClassJobLevels[row.Value.ExpArrayIndex];
    }

    public static string JobAbbr(uint job) =>
        Plugin.DataManager.GetExcelSheet<ClassJob>(ClientLanguage.English).GetRowOrDefault(job)?.Abbreviation.ExtractText() ?? $"#{job}";

    /// <summary>The game refuses a gearset change in these states.</summary>
    private static bool Busy()
    {
        var c = Plugin.Condition;
        return c[ConditionFlag.InCombat] || c[ConditionFlag.Casting] || c[ConditionFlag.BetweenAreas] ||
               c[ConditionFlag.BetweenAreas51] || c[ConditionFlag.OccupiedInEvent] || c[ConditionFlag.OccupiedInQuestEvent] ||
               c[ConditionFlag.OccupiedInCutSceneEvent] || c[ConditionFlag.Occupied] || c[ConditionFlag.Occupied39] ||
               c[ConditionFlag.OccupiedSummoningBell] || c[ConditionFlag.WatchingCutscene] || c[ConditionFlag.WatchingCutscene78] ||
               c[ConditionFlag.Crafting] || c[ConditionFlag.PreparingToCraft] || c[ConditionFlag.ExecutingCraftingAction] ||
               c[ConditionFlag.Gathering] || c[ConditionFlag.ExecutingGatheringAction] || c[ConditionFlag.Jumping];
    }
}
