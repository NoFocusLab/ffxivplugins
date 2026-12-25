using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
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
    private List<Warning>? warnings;
    private List<string>? warningLines; // first line of each, to spot the warning in another kind of window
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
            // The whole prompt is the window's first value. Its line breaks don't survive as text
            // ("Allagan TomestonesDo you still..."), so compare with whitespace collapsed.
            var raw = GameUi.Str(addon, 0);
            if (raw.Length == 0) raw = string.Join(" ", GameUi.Texts(addon));
            var prompt = Norm(raw);

            foreach (var w in warnings!)
            {
                // The sheet text minus its reward list: matched as a common start and end.
                var pre = CommonPrefix(prompt, w.Text);
                var suf = CommonSuffix(prompt, w.Text, pre);
                if (pre < 20 || pre + suf < w.Text.Length) continue;
                var listed = prompt.Substring(pre, prompt.Length - pre - suf).Trim();
                var rest = Regex.Replace(listed, "(?i:" + Regex.Escape(tomestoneWord!) + @")\p{Ll}*", "").Trim(' ', ',', '.', ':', ';');
                var ok = w.TomesOnly ? listed.Length == 0 : listed.Length > 0 && rest.Length == 0;
                Note($"{name} over-cap warning (Addon row {w.Row}) during quest {id}; listed '{listed}'; tomestones only: {ok}");
                if (!ok) return;

                lastAnswer = DateTime.UtcNow;
                addon->FireCallbackInt(0); // Yes
                Plugin.ChatGui.Print($"[Daily Tracker] At the tomestone cap: accepted the reward anyway for {AlliedSocieties.QuestName(0x10000u | id)}.");
                return;
            }
            Note($"{name} open during quest {id}, not an over-cap warning: '{prompt}'");
        }
        catch (Exception ex) { Plugin.Log.Warning(ex, "Daily Tracker: over-cap prompt check failed"); }
    }

    private static string Norm(string s) => Regex.Replace(s, @"\s+", " ").Trim();

    private static int CommonPrefix(string a, string b)
    {
        var n = 0;
        while (n < a.Length && n < b.Length && char.ToLowerInvariant(a[n]) == char.ToLowerInvariant(b[n])) n++;
        return n;
    }

    /// <summary>Common end of two strings, not overlapping the first <paramref name="pre"/> characters of either.</summary>
    private static int CommonSuffix(string a, string b, int pre)
    {
        var n = 0;
        while (n < a.Length - pre && n < b.Length - pre &&
               char.ToLowerInvariant(a[a.Length - 1 - n]) == char.ToLowerInvariant(b[b.Length - 1 - n])) n++;
        return n;
    }

    /// <summary>Log a line once (not every half second).</summary>
    private void Note(string msg)
    {
        if (msg == lastLogged) return;
        lastLogged = msg;
        Plugin.Log.Information("Daily Tracker: " + msg);
    }

    /// <summary>Every Addon row with the warning's English wording, as its first line in the client language; and the tomestone name.</summary>
    private sealed record Warning(uint Row, string Text, bool TomesOnly);

    /// <summary>
    /// Every Addon row with the warning's English wording ("You will not be able to receive all ..."),
    /// in the client language with whitespace collapsed. Rows that list rewards ("the following:")
    /// are checked for tomestones-only; a row that already names only tomestones counts as is.
    /// </summary>
    private bool Load()
    {
        if (warnings != null) return warnings.Count > 0;
        warnings = new List<Warning>();
        warningLines = new List<string>();
        var local = Plugin.DataManager.GetExcelSheet<Addon>();
        foreach (var row in Plugin.DataManager.GetExcelSheet<Addon>(ClientLanguage.English))
        {
            var en = row.Text.ExtractText();
            if (!en.Contains("not be able to receive all", StringComparison.OrdinalIgnoreCase)) continue;
            var text = local.GetRowOrDefault(row.RowId)?.Text.ExtractText() ?? "";
            if (text.Length == 0) continue;
            var lower = en.ToLowerInvariant();
            var tomesOnly = lower.Contains("tomestone") && !lower.Contains("seal") && !lower.Contains("gil") &&
                            !lower.Contains("item") && !lower.Contains("cowrie");
            var lists = lower.Contains("the following");
            if (!lists && !tomesOnly) continue; // gil, seals, items...: never ours to answer
            warnings.Add(new Warning(row.RowId, Norm(text), tomesOnly));
            if (Lines(text).FirstOrDefault() is { } first) warningLines.Add(first);
            Plugin.Log.Information($"Daily Tracker: over-cap wording, Addon row {row.RowId} ({(tomesOnly ? "tomestones" : "list")}): '{Norm(text)}'");
        }
        // Item 28 is the Allagan Tomestone of Poetics; its first two words name every tomestone.
        var poetics = Plugin.DataManager.GetExcelSheet<Item>().GetRowOrDefault(28)?.Name.ExtractText() ?? "Allagan Tomestone";
        tomestoneWord = string.Join(" ", poetics.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2));
        return warnings.Count > 0;
    }

    private static List<string> Lines(string s) =>
        s.Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
}
