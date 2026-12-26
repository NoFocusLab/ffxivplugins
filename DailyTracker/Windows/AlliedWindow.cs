using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace DailyTracker.Windows;

/// <summary>Every allied society: rank, quest-line progress, today's quests; tick some and queue their dailies for Questionable.</summary>
public sealed class AlliedWindow : Window
{
    private static readonly Vector4 Dim = new(0.6f, 0.6f, 0.6f, 1f);
    private static readonly Vector4 Warn = new(1f, 0.75f, 0.3f, 1f);
    private static readonly Vector4 Good = new(0.45f, 0.75f, 0.45f, 1f);

    private readonly Plugin plugin;
    private Configuration C => plugin.Configuration;

    public AlliedWindow(Plugin plugin) : base("Allied Societies###DailyTrackerAllied")
    {
        this.plugin = plugin;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(620, 360), MaximumSize = new Vector2(1200, 1200) };
    }

    public override void Draw()
    {
        var qst = plugin.Questionable;
        var allied = plugin.Allied;
        var changed = false;

        var left = AlliedSocieties.AllowancesLeft();
        ImGui.TextUnformatted(left < 0 ? "Allowances: -" : $"Allowances left today: {left}/12");
        ImGui.SameLine();
        ImGui.TextColored(Dim, $"(reset in {Resets.Until(Resets.Next(ResetKind.Daily))})");

        if (!qst.Available)
            ImGui.TextColored(Warn, "Questionable isn't loaded: ranks show, but today's quests and queuing need it.");
        else if (qst.IsRunning)
        {
            var cur = qst.CurrentQuestId;
            ImGui.TextColored(Good, "Questionable is running" +
                (uint.TryParse(cur, out var id) ? $": {AlliedSocieties.QuestName(0x10000 | id)}" : "."));
        }
        else ImGui.TextColored(Dim, "Questionable is idle.");

        var per = C.PerSociety;
        ImGui.SetNextItemWidth(120);
        if (ImGui.SliderInt("Dailies per society", ref per, 1, 3)) { C.PerSociety = per; changed = true; }
        ImGui.SameLine();
        var clear = C.ClearQuestionablePriority;
        if (ImGui.Checkbox("Empty Questionable's priority list first", ref clear)) { C.ClearQuestionablePriority = clear; changed = true; }
        var swap = C.SwapBossMod;
        if (ImGui.Checkbox("Use BossMod instead of BossMod Reborn while running", ref swap)) { C.SwapBossMod = swap; changed = true; }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Questionable won't start with BossMod Reborn loaded. Daily Tracker turns it off and BossMod on,\n" +
                             "and swaps them back once every queued daily is done.");
        if (plugin.Swap.Status.Length > 0) ImGui.TextColored(Dim, plugin.Swap.Status);
        var sw = C.SwitchClass;
        if (ImGui.Checkbox("Switch class for each daily", ref sw)) { C.SwitchClass = sw; changed = true; }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Questionable doesn't change class for society dailies. When the quest it's on needs another class\n" +
                             "(a crafter or gatherer society's class, or a combat job), Daily Tracker stops it, equips a gearset\n" +
                             "for that class and starts it again. Needs a gearset for each class.");
        if (C.SwitchClass)
        {
            ImGui.SameLine();
            var sets = ClassSwitcher.CombatGearsets();
            var label = C.CombatGearset < 0 ? "Highest level" : sets.FirstOrDefault(s => s.Index == C.CombatGearset).Label ?? $"Gearset {C.CombatGearset + 1}";
            ImGui.SetNextItemWidth(220);
            if (ImGui.BeginCombo("Combat gearset", label))
            {
                if (ImGui.Selectable("Highest level", C.CombatGearset < 0)) { C.CombatGearset = -1; changed = true; }
                foreach (var (index, text) in sets)
                    if (ImGui.Selectable(text, C.CombatGearset == index)) { C.CombatGearset = index; changed = true; }
                ImGui.EndCombo();
            }
        }
        var cap = C.AcceptOverCapTomestones;
        if (ImGui.Checkbox("Accept rewards at the tomestone cap", ref cap)) { C.AcceptOverCapTomestones = cap; changed = true; }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Turning in a daily at the tomestone cap asks \"You will not be able to receive all the following\".\n" +
                             "Questionable has no answer for it, so the run stalls. With this on, Daily Tracker says Yes\n" +
                             "(the tomestones over the cap are lost), only during society dailies and only when\n" +
                             "tomestones are the only thing listed.");
        if (plugin.Switcher.Status.Length > 0) ImGui.TextColored(Warn, plugin.Switcher.Status);
        var hideMax = C.HideMaxed;
        if (ImGui.Checkbox("Hide societies at max rank", ref hideMax)) { C.HideMaxed = hideMax; changed = true; }

        if (ImGui.Button("Queue dailies and start Questionable")) allied.QueueSelected();
        ImGui.SameLine();
        if (ImGui.Button("Stop Questionable")) { plugin.Switcher.Stop(); qst.Stop(); plugin.Swap.Stop(); }
        if (C.BossModSwapped)
        {
            ImGui.SameLine();
            if (ImGui.Button("Put BossMod Reborn back")) { plugin.Switcher.Stop(); qst.Stop(); plugin.Swap.Restore(); }
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("Tick all unlocked"))
        {
            foreach (var s in allied.States().Where(s => s.Unlocked && !s.Maxed)) C.SelectedSocieties.Add(s.Society.Id);
            changed = true;
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("Untick all")) { C.SelectedSocieties.Clear(); changed = true; }
        if (allied.Status.Length > 0) ImGui.TextColored(Dim, allied.Status);

        var states = allied.States();
        if (states.Count == 0) { ImGui.TextColored(Dim, "Log in to see your societies."); return; }

        if (ImGui.BeginTable("##allied", 7, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.BordersInnerV))
        {
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("Run", ImGuiTableColumnFlags.WidthFixed, 34);
            ImGui.TableSetupColumn("Society");
            ImGui.TableSetupColumn("Rank", ImGuiTableColumnFlags.WidthFixed, 90);
            ImGui.TableSetupColumn("Reputation", ImGuiTableColumnFlags.WidthFixed, 90);
            ImGui.TableSetupColumn("Quest line", ImGuiTableColumnFlags.WidthFixed, 75);
            ImGui.TableSetupColumn("Today", ImGuiTableColumnFlags.WidthFixed, 55);
            ImGui.TableSetupColumn("Offered", ImGuiTableColumnFlags.WidthFixed, 60);
            ImGui.TableHeadersRow();

            foreach (var s in states)
            {
                if (C.HideMaxed && s.Maxed) continue;
                ImGui.TableNextRow();
                ImGui.PushID((int)s.Society.Id);

                ImGui.TableNextColumn();
                if (s.Unlocked)
                {
                    var on = C.SelectedSocieties.Contains(s.Society.Id);
                    if (ImGui.Checkbox("##run", ref on))
                    {
                        if (on) C.SelectedSocieties.Add(s.Society.Id); else C.SelectedSocieties.Remove(s.Society.Id);
                        changed = true;
                    }
                }

                ImGui.TableNextColumn();
                if (s.Unlocked) ImGui.TextUnformatted(s.Society.Name); else ImGui.TextColored(Dim, s.Society.Name);

                ImGui.TableNextColumn();
                ImGui.TextColored(s.Maxed ? Good : s.Unlocked ? Vector4.One : Dim, s.RankName);

                ImGui.TableNextColumn();
                if (s.Maxed) ImGui.TextColored(Good, "Max");
                else if (s.Unlocked) ImGui.TextUnformatted($"{s.Rep}/{s.RepNeeded}");

                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{s.StoryDone}/{s.Society.StoryQuests.Count}");
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Non-daily quests done (unlock, rank-up and story quests).");

                ImGui.TableNextColumn();
                if (s.Unlocked)
                {
                    var busy = s.Accepted.Count > 0 ? $" +{s.Accepted.Count}" : "";
                    ImGui.TextColored(s.DoneToday >= 3 ? Good : Vector4.One, $"{s.DoneToday}/3{busy}");
                    if (ImGui.IsItemHovered() && s.Accepted.Count > 0)
                        ImGui.SetTooltip("Accepted, not finished:\n" + string.Join("\n", s.Accepted.Select(AlliedSocieties.QuestName)));
                }

                ImGui.TableNextColumn();
                if (s.Unlocked && qst.Available)
                {
                    ImGui.TextUnformatted(s.Ready.Count.ToString());
                    if (ImGui.IsItemHovered() && s.Ready.Count > 0)
                        ImGui.SetTooltip("Offered today:\n" + string.Join("\n", s.Ready.Select(AlliedSocieties.QuestName)));
                }

                ImGui.PopID();
            }
            ImGui.EndTable();
        }

        if (changed) C.Save();
    }
}
