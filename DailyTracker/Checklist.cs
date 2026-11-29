using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;

namespace DailyTracker;

public enum LineState { Todo, Done, Info, Unknown }

public enum LineAction { None, AlliedWindow, Vsatisfy, SaucerRun, ToggleManual }

public sealed record Line(string Key, string Text, LineState State, LineAction Action, string Tooltip, ManualItem? Manual = null);

/// <summary>
/// Builds the tracker lines from the game's own state. Each built-in line has a key (for the show/hide settings);
/// manual lines come from the configuration.
/// </summary>
public sealed unsafe class Checklist
{
    public static readonly (string Key, string Label)[] BuiltIn =
    {
        ("allied", "Allied societies (daily allowances)"),
        ("deliveries", "Custom deliveries (weekly allowances)"),
        ("map", "Timed gathering map (18 h)"),
        ("bingo", "Wondrous Tails"),
        ("tomes", "Weekly tomestone cap"),
        ("leves", "Leve allowances"),
        ("mini", "Mini Cactpot (counted by Saucer Run)"),
        ("jumbo", "Jumbo Cactpot (counted by Saucer Run)"),
    };

    private readonly Configuration config;
    private List<Line> lines = new();
    private DateTime builtAt = DateTime.MinValue;
    private DateTime mapRequestedAt = DateTime.MinValue;

    public Checklist(Configuration config) => this.config = config;

    public IReadOnlyList<Line> Lines()
    {
        if ((DateTime.UtcNow - builtAt).TotalSeconds >= 1) { lines = Build(); builtAt = DateTime.UtcNow; }
        return lines;
    }

    public void Invalidate() => builtAt = DateTime.MinValue;

    private List<Line> Build()
    {
        var list = new List<Line>();
        var loggedIn = Plugin.ObjectTable.LocalPlayer != null;
        foreach (var (key, _) in BuiltIn)
        {
            if (config.HiddenItems.Contains(key)) continue;
            Line? l = null;
            try { l = loggedIn ? Make(key) : null; }
            catch (Exception e) { Plugin.Log.Warning(e, $"Daily Tracker: couldn't read {key}"); }
            if (l != null) list.Add(l);
        }
        foreach (var m in config.ManualItems)
        {
            var done = m.DoneAt >= Resets.Last(m.Reset);
            list.Add(new Line("manual:" + m.Name, m.Name, done ? LineState.Done : LineState.Todo, LineAction.ToggleManual,
                $"{(m.Reset == ResetKind.Daily ? "Daily" : "Weekly")}: resets in {Resets.Until(Resets.Next(m.Reset))}. Click to tick or untick.", m));
        }
        return list;
    }

    private Line? Make(string key)
    {
        switch (key)
        {
            case "allied":
            {
                var left = AlliedSocieties.AllowancesLeft();
                if (left < 0) return null;
                return new Line(key, $"Allied societies: {left}/12 left", left == 0 ? LineState.Done : LineState.Todo, LineAction.AlliedWindow,
                    $"Daily allowances shared by all societies; reset in {Resets.Until(Resets.Next(ResetKind.Daily))}.\nClick to open Allied Societies.");
            }
            case "deliveries":
            {
                var sm = SatisfactionSupplyManager.Instance();
                if (sm == null) return null;
                var left = sm->GetRemainingAllowances();
                return new Line(key, $"Custom deliveries: {left}/12 left", left <= 0 ? LineState.Done : LineState.Todo, LineAction.Vsatisfy,
                    $"Weekly allowances; reset in {Resets.Until(Resets.Next(ResetKind.Weekly))}.\nClick to open vsatisfy.");
            }
            case "map":
            {
                var ui = UIState.Instance();
                if (ui == null) return null;
                var next = ui->GetNextMapAllowanceDateTime();
                if (next == DateTime.MinValue)
                {
                    // The game only knows this after asking the server; ask now and then.
                    if ((DateTime.UtcNow - mapRequestedAt).TotalSeconds > 60) { mapRequestedAt = DateTime.UtcNow; ui->RequestResetTimestamps(); }
                    return new Line(key, "Gathering map: checking...", LineState.Unknown, LineAction.None, "Waiting for the game to report the map timer.");
                }
                return next <= DateTime.UtcNow
                    ? new Line(key, "Gathering map: ready", LineState.Todo, LineAction.None, "A timeworn map can be gathered now.")
                    : new Line(key, $"Gathering map: in {Resets.Until(next)}", LineState.Done, LineAction.None, $"Next map at {next.ToLocalTime():ddd HH:mm}.");
            }
            case "bingo":
            {
                var ps = PlayerState.Instance();
                if (ps == null) return null;
                if (!ps->HasWeeklyBingoJournal)
                    return new Line(key, "Wondrous Tails: no journal", LineState.Todo, LineAction.None, "Pick up this week's journal from Khloe in Idyllshire.");
                if (ps->IsWeeklyBingoExpired())
                    return new Line(key, "Wondrous Tails: expired", LineState.Todo, LineAction.None, "This journal has expired; get a new one from Khloe.");
                var n = ps->WeeklyBingoNumPlacedStickers;
                return new Line(key, n >= 9 ? "Wondrous Tails: 9/9, turn in" : $"Wondrous Tails: {n}/9 stickers", n >= 9 ? LineState.Todo : LineState.Info, LineAction.None,
                    $"Journal expires {ps->WeeklyBingoExpireDateTime.ToLocalTime():ddd HH:mm}.");
            }
            case "tomes":
            {
                var im = InventoryManager.Instance();
                if (im == null) return null;
                var got = im->GetWeeklyAcquiredTomestoneCount();
                var cap = InventoryManager.GetLimitedTomestoneWeeklyLimit();
                if (cap <= 0) return null;
                return new Line(key, $"Tomestones: {got}/{cap} this week", got >= cap ? LineState.Done : LineState.Todo, LineAction.None,
                    $"Weekly cap on the current capped tomestone; reset in {Resets.Until(Resets.Next(ResetKind.Weekly))}.");
            }
            case "leves":
            {
                var qm = QuestManager.Instance();
                if (qm == null) return null;
                int n = qm->NumLeveAllowances;
                return new Line(key, $"Leve allowances: {n}/100", n >= 90 ? LineState.Todo : LineState.Info, LineAction.None,
                    "You gain 3 every 12 hours, up to 100. Shown as to-do when near the cap.");
            }
            case "mini":
            case "jumbo":
            {
                var s = SaucerRunState.Read();
                if (s == null)
                    return new Line(key, key == "mini" ? "Mini Cactpot: ?" : "Jumbo Cactpot: ?", LineState.Unknown, LineAction.SaucerRun,
                        "Counted by Saucer Run; it has no count for this character yet. Click to open Saucer Run.");
                var n = key == "mini" ? s.Value.Mini : s.Value.Jumbo;
                var label = key == "mini" ? $"Mini Cactpot: {n}/3 today" : $"Jumbo Cactpot: {n}/3 this week";
                return new Line(key, label, n >= 3 ? LineState.Done : LineState.Todo, LineAction.SaucerRun, "Counted by Saucer Run. Click to open it.");
            }
        }
        return null;
    }
}

/// <summary>
/// Reads Saucer Run's saved counts (pluginConfigs\SaucerRun.json) for the current character.
/// Saucer Run resets Mini at 15:00 UTC and Jumbo at the drawing; a count from an older period reads as 0.
/// </summary>
public static unsafe class SaucerRunState
{
    private static DateTime readAt = DateTime.MinValue;
    private static (int Mini, int Jumbo)? cached;

    public static (int Mini, int Jumbo)? Read()
    {
        if ((DateTime.UtcNow - readAt).TotalSeconds < 10) return cached;
        readAt = DateTime.UtcNow;
        cached = null;
        try
        {
            var dir = Plugin.PluginInterface.ConfigFile.Directory;
            var file = dir == null ? null : Path.Combine(dir.FullName, "SaucerRun.json");
            var ps = PlayerState.Instance();
            if (file == null || !File.Exists(file) || ps == null || ps->ContentId == 0) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (!doc.RootElement.TryGetProperty("Characters", out var chars)) return null;
            JsonElement me = default;
            var found = false;
            foreach (var p in chars.EnumerateObject())
                if (p.Name == ps->ContentId.ToString()) { me = p.Value; found = true; break; }
            if (!found) return null;
            var mini = me.TryGetProperty("MiniPeriod", out var mp) && mp.TryGetDateTime(out var miniPeriod)
                       && Utc(miniPeriod) >= Resets.LastDaily() && me.TryGetProperty("MiniPlayed", out var m) ? m.GetInt32() : 0;
            var jumbo = me.TryGetProperty("JumboPeriod", out var jp) && jp.TryGetDateTime(out var jumboPeriod)
                        && Utc(jumboPeriod) > DateTime.UtcNow.AddDays(-7) && me.TryGetProperty("JumboBought", out var j) ? j.GetInt32() : 0;
            cached = (mini, jumbo);
        }
        catch (Exception e)
        {
            Plugin.Log.Debug(e, "Daily Tracker: couldn't read SaucerRun.json");
        }
        return cached;
    }

    private static DateTime Utc(DateTime d) => d.Kind == DateTimeKind.Local ? d.ToUniversalTime() : DateTime.SpecifyKind(d, DateTimeKind.Utc);
}
