using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace BeastmasterHelper.Windows;

public sealed class MainWindow : Window
{
    private static readonly Vector4 Good = new(0.45f, 0.85f, 0.45f, 1), Dim = new(0.6f, 0.6f, 0.6f, 1), Warn = new(1f, 0.7f, 0.3f, 1);
    private readonly Plugin plugin;

    public MainWindow(Plugin plugin) : base("Beastmaster Helper###BSTHelper")
    {
        this.plugin = plugin;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(460, 380), MaximumSize = new Vector2(1200, 1400) };
    }

    public override void Draw()
    {
        var r = plugin.Runner;
        var c = plugin.Configuration;
        var me = Plugin.ObjectTable.LocalPlayer;

        if (r.Running) { if (ImGui.Button("Stop")) r.Stop("stopped"); }
        else if (ImGui.Button("Start capture route")) r.Start(null);
        ImGui.SameLine();
        ImGui.TextUnformatted(r.Status);

        var bst = me != null && me.ClassJob.RowId == CaptureRunner.BeastmasterJob;
        ImGui.TextColored(bst ? Good : Warn, bst ? $"Beastmaster level {me!.Level}" : "Switch to Beastmaster to run the route");
        ImGui.SameLine();
        var cuSith = Bestiary.IsCaught(1);
        ImGui.TextColored(Dim, Bestiary.Ready
            ? $"  Bestiary: {Bestiary.Count}/50{(cuSith == false ? "  (check: Cu Sith reads as not caught)" : "")}"
            : "  Bestiary: not loaded yet");
        if (!plugin.VNav.IsLoaded) ImGui.TextColored(Warn, "vnavmesh isn't installed or enabled: it's needed for travel.");
        ImGui.TextColored(Dim, plugin.Pilot.IsLive ? "Combat Pilot is Live: it fights mobs that attack you and grinds; capture fights pause it."
                                                    : "Combat Pilot isn't Live on this job: the helper fights with the axe combo itself.");
        ImGui.TextColored(Dim, "Stop Questionable first (both would move you).");

        if (ImGui.CollapsingHeader("Crucible of the Unbroken"))
        {
            var cr = plugin.Crucible;
            ImGui.TextColored(Dim, "In fights: Combat Pilot fights, BossMod Reborn or the helper dodges, this swaps familiars, Snarl / Challenge, parries.");
            var on = c.CrucibleCombat;
            if (ImGui.Checkbox("Help in Crucible fights", ref on)) { c.CrucibleCombat = on; c.Save(); }
            var bmr = c.CrucibleUseBossMod;
            if (ImGui.Checkbox("Turn on BossMod Reborn's AI for dodging (/bmrai)", ref bmr)) { c.CrucibleUseBossMod = bmr; c.Save(); }
            var swap = c.CrucibleSwapBelow;
            if (ImGui.SliderInt("Swap the familiar out below HP %", ref swap, 10, 60)) { c.CrucibleSwapBelow = swap; c.Save(); }
            ImGui.TextColored(Dim, "Movement: BossMod Reborn's script where it has one for the fight, the helper's dodge where it hasn't; Tsunami and parries always the helper's.");
            var pot = c.CruciblePotions;
            if (ImGui.Checkbox("Use Beast Potions in fights", ref pot)) { c.CruciblePotions = pot; c.Save(); }
            if (pot)
            {
                var below = c.CruciblePotionBelow;
                if (ImGui.SliderInt("...when you're below HP % (the familiar: 10 below)", ref below, 20, 70)) { c.CruciblePotionBelow = below; c.Save(); }
            }
            var rec = c.RecordCrucibleUi;
            if (ImGui.Checkbox("Record the Crucible's windows", ref rec)) { c.RecordCrucibleUi = rec; c.Save(); }
            if (cr.Status.Length > 0) ImGui.TextUnformatted(cr.Status);
            ImGui.Separator();
            var board = plugin.Board;
            if (!board.Running)
            {
                if (r.Running) ImGui.BeginDisabled();
                var runs = c.BoardRuns;
                ImGui.SetNextItemWidth(120);
                if (ImGui.SliderInt("boards##runs", ref runs, 1, 20)) { c.BoardRuns = runs; c.Save(); }
                ImGui.SameLine();
                if (ImGui.Button(runs == 1 ? $"Run the {BoardName(c.BoardNumber)}" : $"Run the {BoardName(c.BoardNumber)} x{runs}")) board.Start();
                if (r.Running) ImGui.EndDisabled();
                ImGui.SameLine();
                ImGui.TextColored(Dim, "From Lauda (or on the board): team picks, fights, loot, treasure, campsites, shop.");
            }
            else if (ImGui.Button("Stop the board run")) board.Stop("stopped");
            if (board.Running) ImGui.TextUnformatted(board.Progress);
            if (board.Status.Length > 0) ImGui.TextUnformatted(board.Status);
            var need = c.BoardRollNeed;
            if (ImGui.Checkbox("Roll Need on the end-of-board loot", ref need)) { c.BoardRollNeed = need; c.Save(); }
            var bn = c.BoardNumber - 1;
            ImGui.SetNextItemWidth(200);
            if (ImGui.Combo("Board", ref bn, "First Board of the Unbroken\0Second Board of the Unbroken\0Third Board of the Unbroken\0First Master's Board\0Second Master's Board\0")) { c.BoardNumber = bn + 1; c.Save(); }
            var lvl = c.BoardLevelBeasts;
            if (ImGui.Checkbox("Level beasts: build the roster at Lauda (the lowest ranks come along for the EXP; they fight only when the carriers can't)", ref lvl)) { c.BoardLevelBeasts = lvl; c.Save(); }
            if (c.BoardLevelBeasts)
            {
                var weak = c.BoardWeakCount;
                ImGui.SetNextItemWidth(120);
                if (ImGui.SliderInt("beasts levelling (the rest of the roster carries and fights)", ref weak, 1, 7)) { c.BoardWeakCount = weak; c.Save(); }
            }
            var shop = c.BoardShop;
            if (ImGui.Checkbox("Buy from the shop", ref shop)) { c.BoardShop = shop; c.Save(); }
            if (c.BoardShop)
            {
                var max = c.BoardShopMax;
                ImGui.SetNextItemWidth(120);
                if (ImGui.SliderInt("buys per shop", ref max, 1, 4)) { c.BoardShopMax = max; c.Save(); }
            }
        }

        if (ImGui.CollapsingHeader("Run summary"))
        {
            var board = (uint)(1338 + c.BoardNumber);
            var runs = c.RunHistory.Where(x => x.Board == board).ToList();
            ImGui.TextUnformatted(plugin.Board.SummaryLine(board));
            ImGui.TextUnformatted($"Today: {plugin.Board.SummaryLine(board, DateTime.Today)}");
            if (runs.Count > 0)
            {
                var max = runs.Max(x => x.Move);
                if (ImGui.BeginTable("runs##summary", 4, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg))
                {
                    ImGui.TableSetupColumn("Move"); ImGui.TableSetupColumn("Fight"); ImGui.TableSetupColumn("Reached"); ImGui.TableSetupColumn("Ended here (KO / stopped / timeout)");
                    ImGui.TableHeadersRow();
                    for (var m = 1; m <= max; m++)
                    {
                        var at = runs.Where(x => x.Move == m && x.Outcome != "cleared").ToList();
                        var fight = runs.Where(x => x.Move == m && x.Fight.Length > 0).Select(x => x.Fight).GroupBy(x => x).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault() ?? "";
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn(); ImGui.TextUnformatted(m.ToString());
                        ImGui.TableNextColumn(); ImGui.TextUnformatted(fight);
                        ImGui.TableNextColumn(); ImGui.TextUnformatted(runs.Count(x => x.Move >= m || x.Outcome == "cleared").ToString());
                        ImGui.TableNextColumn(); ImGui.TextUnformatted(at.Count == 0 ? "" : $"{at.Count(x => x.Outcome == "KO")} / {at.Count(x => x.Outcome == "stopped")} / {at.Count(x => x.Outcome == "timeout")}");
                    }
                    ImGui.EndTable();
                }
                ImGui.TextColored(Dim, "Last 10: " + string.Join("  ", runs.TakeLast(10).Select(x => x.Outcome == "cleared" ? "clear" : $"{x.Outcome} {x.Move}")));
                if (ImGui.Button("Clear this board's history")) { c.RunHistory.RemoveAll(x => x.Board == board); c.Save(); }
            }
        }

        if (ImGui.CollapsingHeader("Quest drills (striking dummy)"))
        {
            var d = plugin.Drill;
            ImGui.TextColored(Dim, "Stand near a striking dummy. Summons the familiar each step needs from your Battlehorns.");
            foreach (var drill in DummyDrill.Drills)
            {
                if (d.Running || r.Running) ImGui.BeginDisabled();
                if (ImGui.Button(drill.Name)) d.Start(drill);
                if (d.Running || r.Running) ImGui.EndDisabled();
            }
            if (d.Running) { if (ImGui.Button("Stop drill")) d.Stop("stopped"); ImGui.SameLine(); }
            if (d.Status.Length > 0) ImGui.TextUnformatted(d.Status);
            var inf = plugin.Infinitive;
            if (d.Running || r.Running || inf.Running) ImGui.BeginDisabled();
            if (ImGui.Button(InfinitiveDrill.Name)) inf.Start();
            if (d.Running || r.Running || inf.Running) ImGui.EndDisabled();
            if (inf.Running) { ImGui.SameLine(); if (ImGui.Button("Stop##inf")) inf.Stop("stopped"); }
            if (inf.Status.Length > 0) ImGui.TextUnformatted(inf.Status);
        }

        if (ImGui.CollapsingHeader("Settings"))
        {
            var at = c.FinishBelowPercent;
            if (ImGui.SliderInt("Capture until the beast is at HP %", ref at, 1, 50)) { c.FinishBelowPercent = at; c.Save(); }
            var tries = c.TriesPerBeast;
            if (ImGui.SliderInt("Tries per beast", ref tries, 1, 10)) { c.TriesPerBeast = tries; c.Save(); }
            var grind = c.GrindWhenUnderLevel;
            if (ImGui.Checkbox("Level up on nearby mobs when the next beast is above my level", ref grind)) { c.GrindWhenUnderLevel = grind; c.Save(); }
            var above = c.GrindLevelsAbove;
            if (ImGui.SliderInt("Level on mobs up to this many levels above me", ref above, 0, 5)) { c.GrindLevelsAbove = above; c.Save(); }
            var choco = c.ChocoboWhileLevelling;
            if (ImGui.Checkbox("Keep my chocobo out while levelling (Gysahl Greens)", ref choco)) { c.ChocoboWhileLevelling = choco; c.Save(); }
            var rest = c.RestBelowPercent;
            if (ImGui.SliderInt("Rest between fights below HP %", ref rest, 0, 95)) { c.RestBelowPercent = rest; c.Save(); }
            ImGui.TextUnformatted("Mobs to avoid (added when one kills you):");
            string? drop = null;
            foreach (var m in c.AvoidMobs)
            {
                ImGui.TextColored(Dim, "  " + m);
                ImGui.SameLine();
                if (ImGui.SmallButton($"remove##{m}")) drop = m;
            }
            if (drop != null) { c.AvoidMobs.Remove(drop); c.Save(); }
            var usePilot = c.UseCombatPilot;
            if (ImGui.Checkbox("Let Combat Pilot fight when it's Live (not capture fights)", ref usePilot)) { c.UseCombatPilot = usePilot; c.Save(); }
            var mount = c.AutoMount;
            if (ImGui.Checkbox("Mount for travel", ref mount)) { c.AutoMount = mount; c.Save(); }
            var chat = c.ChatFeedback;
            if (ImGui.Checkbox("Progress in chat", ref chat)) { c.ChatFeedback = chat; c.Save(); }
        }

        if (ImGui.CollapsingHeader("Route", ImGuiTreeNodeFlags.DefaultOpen) &&
            ImGui.BeginTable("route", 6, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.ScrollY, new Vector2(0, 300)))
        {
            ImGui.TableSetupColumn("Beast");
            ImGui.TableSetupColumn("Where");
            ImGui.TableSetupColumn("Lv", ImGuiTableColumnFlags.WidthFixed, 28);
            ImGui.TableSetupColumn("Caught", ImGuiTableColumnFlags.WidthFixed, 52);
            ImGui.TableSetupColumn("Skip", ImGuiTableColumnFlags.WidthFixed, 34);
            ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 40);
            ImGui.TableHeadersRow();
            foreach (var s in r.Stops)
            {
                ImGui.TableNextRow();
                var caught = Bestiary.IsCaught(s.Pet);
                var col = caught == true ? Dim : r.GaveUp.Contains(s.Name) ? Warn : r.Current == s && r.Running ? Good : new Vector4(1, 1, 1, 1);
                ImGui.TableNextColumn(); ImGui.TextColored(col, s.Name);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip($"Bestiary entry #{s.Pet}. Spot from {s.Source}.");
                ImGui.TableNextColumn(); ImGui.TextColored(col, $"{s.Zone} ({s.MapX:0.0}, {s.MapY:0.0})");
                ImGui.TableNextColumn(); ImGui.TextColored(me != null && me.Level < s.Level ? Warn : col, s.Level.ToString());
                ImGui.TableNextColumn(); ImGui.TextColored(col, caught == true ? "yes" : caught == false ? "" : "?");
                ImGui.TableNextColumn();
                var skip = c.Skip.Contains(s.Name);
                if (ImGui.Checkbox($"##skip{s.Name}", ref skip)) { if (skip) c.Skip.Add(s.Name); else c.Skip.Remove(s.Name); c.Save(); }
                ImGui.TableNextColumn();
                if (caught != true && !r.Running && ImGui.SmallButton($"Go##{s.Name}")) r.Start(s);
            }
            ImGui.EndTable();
        }

        // Beasts 43-50 come only from duties, with a Kornago Gourd, after "A Beastmaster's Path" (which needs the
        // Third Board cleared) - FFXIV Wiki, Master's Bestiary. Not on the capture route; listed with their status.
        if (ImGui.CollapsingHeader("Duty-only beasts (Kornago Gourd)"))
        {
            ImGui.TextColored(Dim, "Need the Kornago Gourd from \"A Beastmaster's Path\" (after the Third Board), used on these duty enemies.");
            foreach (var (no, name, where) in DutyBeasts)
            {
                var caught = Bestiary.IsCaught(no);
                ImGui.TextColored(caught == true ? Dim : new Vector4(1, 1, 1, 1), $"#{no} {name}: {where}{(caught == true ? " (caught)" : "")}");
            }
        }

        if (ImGui.CollapsingHeader("Log"))
            foreach (var line in r.Log) ImGui.TextColored(Dim, line);
    }

    private static readonly (uint No, string Name, string Where)[] DutyBeasts =
    {
        (43, "Hydra", "The Hydra (A Relic Reborn trial boss)"),
        (44, "Damselfly", "Gadfly, The Lost City of Amdapor (second section)"),
        (45, "Rotting Goobbue", "Decaying Gourmand, The Lost City of Amdapor (first boss)"),
        (46, "Zu", "Zu, Pharos Sirius (second boss)"),
        (47, "Ice Golem", "Wandil, Snowcloak (first boss)"),
        (48, "Karlabos", "Karlabos, Sastasha (Hard) (first boss)"),
        (49, "Rafflesia", "Rafflesia, The Second Coil of Bahamut - Turn 1 (final boss)"),
        (50, "Behemoth", "King Behemoth, The Labyrinth of the Ancients (third boss)"),
    };

    private static string BoardName(int n) => n switch { 5 => "Second Master's Board", 4 => "First Master's Board", 3 => "Third Board", 2 => "Second Board", _ => "First Board" };
}
