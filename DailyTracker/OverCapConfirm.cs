using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using DailyTracker.Core;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;

namespace DailyTracker;

/// <summary>
/// Turning in a society daily while at the tomestone cap brings up "Warning: You will not be able to
/// receive all the following: Allagan Tomestones. Do you still wish to proceed?". Questionable has no
/// answer for that prompt (society quests don't list it), so the run stalls. With the option on, this
/// presses Yes, but only while Questionable is on one of the society dailies and only when everything
/// listed is tomestones (never items or other currencies).
/// </summary>
public sealed unsafe class OverCapConfirm : IDisposable
{
    private readonly Configuration config;
    private readonly QuestionableIpc qst;
    private readonly AlliedSocieties allied;
    private HashSet<uint>? dailyIds;
    private List<string>? warningLines; // first line of each Addon row with the warning's wording (client language)
    private string? tomestoneWord;      // "Allagan Tomestone" in the client language
    private DateTime lastAnswer = DateTime.MinValue;
    private DateTime nextPoll = DateTime.MinValue;
    private string lastLogged = "";
    private DateTime nextScan = DateTime.MinValue;
    private bool dumped;

    public OverCapConfirm(Configuration config, QuestionableIpc qst, AlliedSocieties allied)
    {
        this.config = config;
        this.qst = qst;
        this.allied = allied;
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, "SelectYesno", OnYesNo);
        // Also poll: catches a prompt that was already open (plugin loaded or updated with it up)
        // or whose text wasn't filled in yet at setup.
        Plugin.Framework.Update += OnUpdate;
    }

    public void Dispose()
    {
        Plugin.AddonLifecycle.UnregisterListener(OnYesNo);
        Plugin.Framework.Update -= OnUpdate;
    }

    private void OnYesNo(AddonEvent type, AddonArgs args)
    {
        if (OnSocietyDaily(out var id)) Check((AtkUnitBase*)args.Addon.Address, "SelectYesno", id);
    }

    private void OnUpdate(Dalamud.Plugin.Services.IFramework framework)
    {
        if (DateTime.UtcNow < nextPoll) return;
        nextPoll = DateTime.UtcNow.AddMilliseconds(500);
        if (!OnSocietyDaily(out var id)) return;
        // The game keeps several SelectYesno windows; only the visible one counts.
        var yes = GameUi.Get("SelectYesno");
        if (yes != null) { Check(yes, "SelectYesno", id); return; }
        // Not a SelectYesno on screen: look for the warning in any window, every 3 s, and log it.
        if (DateTime.UtcNow < nextScan || !Load()) return;
        nextScan = DateTime.UtcNow.AddSeconds(3);
        foreach (var w in warningLines!)
        {
            if (GameUi.FindWithText(w) is not { } found) continue;
            Note($"over-cap warning is in window '{found.Name}', not SelectYesno; not clicking. Texts: [{string.Join(" | ", GameUi.Texts((AtkUnitBase*)found.Addon))}]");
            if (!dumped) { GameUi.Dump(found.Name, "over-cap warning"); dumped = true; }
            return;
        }
    }

    /// <summary>Option on, Questionable running, and the quest it's on is a society daily.</summary>
    private bool OnSocietyDaily(out uint id)
    {
        id = 0;
        if (!config.AcceptOverCapTomestones) return false;
        if (!qst.IsRunning) return false;
        if (!uint.TryParse(qst.CurrentQuestId, out id)) return false;
        dailyIds ??= allied.All.SelectMany(s => s.Dailies).ToHashSet();
        return dailyIds.Contains(0x10000u | id);
    }

    private void Check(AtkUnitBase* addon, string name, uint id)
    {
        try
        {
            if (addon == null) return;
            if ((DateTime.UtcNow - lastAnswer).TotalSeconds < 1.5) return; // just answered; window closing
            if (!Load()) { Note("couldn't load the warning text"); return; }
            var texts = GameUi.Texts(addon);
            var lines = texts.SelectMany(Lines).Distinct().ToList();
            var first = lines.FirstOrDefault(l => warningLines!.Any(w => l.StartsWith(w, StringComparison.OrdinalIgnoreCase)));
            if (first == null) { Note($"{name} open during quest {id}, not the over-cap warning: [{string.Join(" | ", lines)}]"); return; }
            // Listed rewards: every line that isn't the warning's own wording or the question.
            var listed = lines.Where(l => l != first && !l.EndsWith('?') && !warningLines!.Any(w => l.StartsWith(w, StringComparison.OrdinalIgnoreCase))
                                          && !IsButton(l)).ToList();
            var onlyTomes = listed.Count > 0 && listed.All(l => l.Contains(tomestoneWord!, StringComparison.OrdinalIgnoreCase));
            Note($"{name} over-cap warning during quest {id}; listed [{string.Join(" | ", listed)}]; tomestones only: {onlyTomes}");
            if (!onlyTomes) return;

            lastAnswer = DateTime.UtcNow;
            addon->FireCallbackInt(0); // Yes
            Plugin.ChatGui.Print($"[Daily Tracker] At the tomestone cap: accepted the reward anyway for {AlliedSocieties.QuestName(0x10000u | id)}.");
        }
        catch (Exception ex) { Plugin.Log.Warning(ex, "Daily Tracker: over-cap prompt check failed"); }
    }

    /// <summary>Button captions ("Yes", "No") also show up among a window's texts.</summary>
    private static bool IsButton(string l) => l.Length <= 12 && !l.Contains(' ');

    /// <summary>Log a line once (not every half second).</summary>
    private void Note(string msg)
    {
        if (msg == lastLogged) return;
        lastLogged = msg;
        Plugin.Log.Information("Daily Tracker: " + msg);
    }

    /// <summary>Every Addon row with the warning's English wording, as its first line in the client language; and the tomestone name.</summary>
    private bool Load()
    {
        if (warningLines != null) return warningLines.Count > 0;
        warningLines = new List<string>();
        var local = Plugin.DataManager.GetExcelSheet<Addon>();
        foreach (var row in Plugin.DataManager.GetExcelSheet<Addon>(ClientLanguage.English))
        {
            if (!row.Text.ExtractText().Contains("not be able to receive all", StringComparison.OrdinalIgnoreCase)) continue;
            var first = Lines(local.GetRowOrDefault(row.RowId)?.Text.ExtractText() ?? "").FirstOrDefault();
            if (first != null) warningLines.Add(first);
            Plugin.Log.Information($"Daily Tracker: over-cap wording in Addon row {row.RowId}: '{first}'");
        }
        // English fallback in case the sheet search finds nothing.
        if (warningLines.Count == 0) warningLines.Add("Warning: You will not be able to receive all");
        // Item 28 is the Allagan Tomestone of Poetics; its first two words name every tomestone.
        var poetics = Plugin.DataManager.GetExcelSheet<Item>().GetRowOrDefault(28)?.Name.ExtractText() ?? "Allagan Tomestone";
        tomestoneWord = string.Join(" ", poetics.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2));
        return true;
    }

    private static List<string> Lines(string s) =>
        s.Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
}
