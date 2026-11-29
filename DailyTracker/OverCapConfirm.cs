using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Memory;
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

    private void OnYesNo(AddonEvent type, AddonArgs args) => Check((AddonSelectYesno*)args.Addon.Address);

    private void OnUpdate(Dalamud.Plugin.Services.IFramework framework)
    {
        if (DateTime.UtcNow < nextPoll) return;
        nextPoll = DateTime.UtcNow.AddMilliseconds(500);
        if (!config.AcceptOverCapTomestones) return;
        var a = Plugin.GameGui.GetAddonByName<AddonSelectYesno>("SelectYesno");
        if (a != null && a->AtkUnitBase.IsVisible) Check(a);
    }

    private void Check(AddonSelectYesno* addon)
    {
        try
        {
            if (addon == null || !config.AcceptOverCapTomestones || !qst.IsRunning) return;
            if ((DateTime.UtcNow - lastAnswer).TotalSeconds < 1.5) return; // just answered; window closing
            if (!uint.TryParse(qst.CurrentQuestId, out var id)) return;
            dailyIds ??= allied.All.SelectMany(s => s.Dailies).ToHashSet();
            if (!dailyIds.Contains(0x10000u | id)) return;

            var text = PromptText(addon);
            if (text.Length == 0 || !Load()) return;
            var lines = Lines(text);
            var isWarning = lines.Count > 0 && warningLines!.Any(w => lines[0].StartsWith(w, StringComparison.OrdinalIgnoreCase));
            var listed = isWarning ? lines.Skip(1).Where(l => !l.EndsWith('?')).ToList() : new List<string>();
            var onlyTomes = listed.Count > 0 && listed.All(l => l.Contains(tomestoneWord!, StringComparison.OrdinalIgnoreCase));
            var summary = $"yes/no during quest {id}: [{string.Join(" | ", lines)}]; over-cap warning: {isWarning}; tomestones only: {onlyTomes}";
            if (summary != lastLogged) { Plugin.Log.Information("Daily Tracker: " + summary); lastLogged = summary; }
            if (!onlyTomes) return;

            lastAnswer = DateTime.UtcNow;
            addon->AtkUnitBase.FireCallbackInt(0); // Yes
            Plugin.ChatGui.Print($"[Daily Tracker] At the tomestone cap: accepted the reward anyway for {AlliedSocieties.QuestName(0x10000u | id)}.");
        }
        catch (Exception ex) { Plugin.Log.Warning(ex, "Daily Tracker: over-cap prompt check failed"); }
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

    /// <summary>The prompt from the text node, or from the window's first value if the node is still empty.</summary>
    private static string PromptText(AddonSelectYesno* a)
    {
        if (a == null) return "";
        if (a->PromptText != null)
        {
            var ptr = *(nint*)&a->PromptText->NodeText;
            var t = ptr == 0 ? "" : MemoryHelper.ReadSeStringNullTerminated(ptr).TextValue;
            if (t.Length > 0) return t;
        }
        var unit = &a->AtkUnitBase;
        if (unit->AtkValuesCount == 0 || unit->AtkValues == null) return "";
        var v = unit->AtkValues;
        if (!v->Type.ToString().Contains("String")) return "";
        var sp = *(nint*)((byte*)v + 8);
        return sp == 0 ? "" : MemoryHelper.ReadSeStringNullTerminated(sp).TextValue;
    }
}
