using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Memory;
using FFXIVClientStructs.FFXIV.Client.UI;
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
    private string[]? promptLines;   // the warning's own text, line by line (client language)
    private string? tomestoneWord;   // "Allagan Tomestone" in the client language
    private AddonSelectYesno* lastAnswered;

    public OverCapConfirm(Configuration config, QuestionableIpc qst, AlliedSocieties allied)
    {
        this.config = config;
        this.qst = qst;
        this.allied = allied;
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, "SelectYesno", OnYesNo);
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PostRefresh, "SelectYesno", OnYesNo);
    }

    public void Dispose() => Plugin.AddonLifecycle.UnregisterListener(OnYesNo);

    private void OnYesNo(AddonEvent type, AddonArgs args)
    {
        try
        {
            if (!config.AcceptOverCapTomestones || !qst.IsRunning) return;
            if (!uint.TryParse(qst.CurrentQuestId, out var id)) return;
            dailyIds ??= allied.All.SelectMany(s => s.Dailies).ToHashSet();
            if (!dailyIds.Contains(0x10000u | id)) return;

            var addon = (AddonSelectYesno*)args.Addon.Address;
            if (addon == lastAnswered) return; // PostSetup then PostRefresh: answer once

            var text = PromptText(addon);
            if (text.Length == 0 || !Load()) return;

            var lines = Lines(text);
            if (lines.Count == 0 || !lines[0].StartsWith(promptLines![0], StringComparison.OrdinalIgnoreCase))
            {
                // Any other yes/no during a society daily: logged so a missed prompt can be traced.
                Plugin.Log.Information($"Daily Tracker: yes/no during quest {id}, not the over-cap warning: [{string.Join(" | ", lines)}]");
                return;
            }
            var listed = lines.Where(l => !promptLines.Contains(l)).ToList();
            var onlyTomes = listed.Count > 0 && listed.All(l => l.Contains(tomestoneWord!, StringComparison.OrdinalIgnoreCase));
            Plugin.Log.Information($"Daily Tracker: over-cap prompt on quest {id}; listed [{string.Join(" | ", listed)}]; tomestones only: {onlyTomes}");
            if (!onlyTomes) return;

            lastAnswered = addon;
            addon->AtkUnitBase.FireCallbackInt(0); // Yes
            Plugin.ChatGui.Print($"[Daily Tracker] At the tomestone cap: accepted the reward anyway for {AlliedSocieties.QuestName(0x10000u | id)}.");
        }
        catch (Exception ex) { Plugin.Log.Warning(ex, "Daily Tracker: over-cap prompt check failed"); }
    }

    /// <summary>Find the warning's text in the game's Addon sheet (by its English wording) and the tomestone name.</summary>
    private bool Load()
    {
        if (promptLines != null) return promptLines.Length > 0;
        promptLines = Array.Empty<string>();
        var english = Plugin.DataManager.GetExcelSheet<Addon>(ClientLanguage.English)
            .FirstOrDefault(r => r.Text.ExtractText().Contains("will not be able to receive all the following", StringComparison.OrdinalIgnoreCase));
        if (english.RowId == 0) { Plugin.Log.Warning("Daily Tracker: couldn't find the over-cap warning in the Addon sheet."); return false; }
        var local = Plugin.DataManager.GetExcelSheet<Addon>().GetRowOrDefault(english.RowId);
        promptLines = Lines(local?.Text.ExtractText() ?? "").ToArray();
        // Item 28 is the Allagan Tomestone of Poetics; its first two words name every tomestone.
        var poetics = Plugin.DataManager.GetExcelSheet<Item>().GetRowOrDefault(28)?.Name.ExtractText() ?? "Allagan Tomestone";
        tomestoneWord = string.Join(" ", poetics.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2));
        Plugin.Log.Information($"Daily Tracker: over-cap warning is Addon row {english.RowId}: [{string.Join(" | ", promptLines)}]; tomestone word '{tomestoneWord}'");
        return promptLines.Length > 0;
    }

    private static List<string> Lines(string s) =>
        s.Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();

    private static string PromptText(AddonSelectYesno* a)
    {
        if (a == null || a->PromptText == null) return "";
        // Read as SeString so item/colour payloads become plain text.
        var ptr = *(nint*)&a->PromptText->NodeText;
        return ptr == 0 ? "" : MemoryHelper.ReadSeStringNullTerminated(ptr).TextValue;
    }
}
