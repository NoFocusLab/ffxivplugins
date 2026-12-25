using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Windowing;
using CooldownGrid.HealBoard;

namespace CooldownGrid.Windows;

public sealed class ConfigWindow : Window
{
    private readonly Plugin plugin;
    private Configuration Config => plugin.Configuration;

    public ConfigWindow(Plugin plugin) : base("Cooldown Grid - Options###CDGConfig")
    {
        this.plugin = plugin;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(520, 420), MaximumSize = new Vector2(1200, 1400) };
    }

    public override void Draw()
    {
        if (!ImGui.BeginTabBar("##cdgtabs")) return;
        if (ImGui.BeginTabItem("Abilities")) { DrawAbilities(); ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Groups")) { DrawGroups(); ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Display")) { DrawDisplay(); ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("Heal Board")) { DrawHealBoard(); ImGui.EndTabItem(); }
        ImGui.EndTabBar();
    }

    // ================================================================ Abilities

    private void DrawAbilities()
    {
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) { ImGui.TextUnformatted("Log in to configure abilities."); return; }

        var jobId = player.ClassJob.RowId;
        var jobName = player.ClassJob.ValueNullable?.Name.ExtractText() ?? "this job";
        var catalog = ActionCatalog.ForCurrentJob();
        var assignments = Config.ForJob(jobId);

        ImGui.TextWrapped($"Abilities for {jobName} (level {player.Level}). Pick a group for each one you want on screen; tick Send to also show it in OT Sent Mits (cast on the other tank). Saved per job.");
        if (Presets.For(jobId).Count > 0 && ImGui.SmallButton("Reset this job to the starter layout"))
        {
            Config.Jobs[jobId] = Presets.For(jobId);
            Config.Save();
            return;
        }
        ImGui.Spacing();

        // Main group: any group except the "cast on co-tank" ones; those are set with the Send box.
        var mainGroups = Config.Groups.Where(g => !g.CastOnCoTank).ToList();
        var sendGroup = Config.Groups.FirstOrDefault(g => g.Id == Configuration.OtSentMitsId && g.CastOnCoTank)
                        ?? Config.Groups.FirstOrDefault(g => g.CastOnCoTank);
        var groupNames = new[] { "Hidden" }.Concat(mainGroups.Select(g => g.Name)).ToArray();
        bool IsSendGroup(Guid id) => Config.Groups.Any(g => g.Id == id && g.CastOnCoTank);

        if (!ImGui.BeginTable("##abilities", 7, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.BordersInnerH |
                ImGuiTableFlags.Resizable, new Vector2(0, ImGui.GetContentRegionAvail().Y))) return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("##icon", ImGuiTableColumnFlags.WidthFixed, 28);
        ImGui.TableSetupColumn("Ability", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Lv", ImGuiTableColumnFlags.WidthFixed, 28);
        ImGui.TableSetupColumn("CD", ImGuiTableColumnFlags.WidthFixed, 44);
        ImGui.TableSetupColumn("Group", ImGuiTableColumnFlags.WidthFixed, 160);
        ImGui.TableSetupColumn("Send", ImGuiTableColumnFlags.WidthFixed, 40);
        ImGui.TableSetupColumn("Order", ImGuiTableColumnFlags.WidthFixed, 52);
        ImGui.TableHeadersRow();

        // Placed abilities first, in display order; then the rest by level.
        var placed = assignments.Select(a => catalog.FirstOrDefault(e => e.ActionId == a.ActionId)).Where(e => e != null).Cast<CatalogEntry>().Distinct();
        var rest = catalog.Where(e => assignments.All(a => a.ActionId != e.ActionId));

        foreach (var entry in placed.Concat(rest).ToList())
        {
            ImGui.TableNextRow();
            ImGui.PushID((int)entry.ActionId);

            ImGui.TableNextColumn();
            var tex = Plugin.TextureProvider.GetFromGameIcon(new GameIconLookup(entry.Icon)).GetWrapOrEmpty();
            ImGui.Image(tex.Handle, new Vector2(24));

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(entry.Name);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.Level.ToString());

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.RecastSeconds <= 0 ? "-" : entry.RecastSeconds >= 60 ? $"{entry.RecastSeconds / 60:0.#}m" : $"{entry.RecastSeconds:0}s");

            // Main group
            ImGui.TableNextColumn();
            var index = assignments.FindIndex(a => a.ActionId == entry.ActionId && !IsSendGroup(a.GroupId));
            var current = index < 0 ? 0 : mainGroups.FindIndex(g => g.Id == assignments[index].GroupId) + 1;
            if (current < 0) current = 0; // group was deleted
            ImGui.SetNextItemWidth(-1);
            if (ImGui.Combo("##group", ref current, groupNames, groupNames.Length))
            {
                if (current == 0) { if (index >= 0) assignments.RemoveAt(index); }
                else if (index >= 0) assignments[index].GroupId = mainGroups[current - 1].Id;
                else assignments.Add(new Assignment { ActionId = entry.ActionId, GroupId = mainGroups[current - 1].Id });
                Config.Save();
                index = assignments.FindIndex(a => a.ActionId == entry.ActionId && !IsSendGroup(a.GroupId));
            }

            // Send: only for abilities the game lets you cast on a party member.
            ImGui.TableNextColumn();
            var sendIndex = assignments.FindIndex(a => a.ActionId == entry.ActionId && IsSendGroup(a.GroupId));
            if (entry.CanTargetAlly && sendGroup != null)
            {
                var send = sendIndex >= 0;
                if (ImGui.Checkbox("##send", ref send))
                {
                    if (send) assignments.Add(new Assignment { ActionId = entry.ActionId, GroupId = sendGroup.Id });
                    else assignments.RemoveAt(sendIndex);
                    Config.Save();
                }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip($"Also show in '{sendGroup.Name}', where clicking casts it on the other tank.");
            }
            else if (sendIndex >= 0)
            {
                assignments.RemoveAt(sendIndex); // self-only ability can't be sent (older layout)
                Config.Save();
            }

            ImGui.TableNextColumn();
            if (index >= 0)
            {
                if (ImGui.ArrowButton("##up", ImGuiDir.Up)) MoveWithinGroup(assignments, index, -1);
                ImGui.SameLine(0, 2);
                if (ImGui.ArrowButton("##down", ImGuiDir.Down)) MoveWithinGroup(assignments, index, +1);
            }

            ImGui.PopID();
        }
        ImGui.EndTable();
    }

    /// <summary>Swap with the nearest ability in the same group in the given direction.</summary>
    private void MoveWithinGroup(List<Assignment> list, int index, int direction)
    {
        var group = list[index].GroupId;
        for (var j = index + direction; j >= 0 && j < list.Count; j += direction)
        {
            if (list[j].GroupId != group) continue;
            (list[index], list[j]) = (list[j], list[index]);
            Config.Save();
            return;
        }
    }

    // ================================================================ Groups

    private void DrawGroups()
    {
        ImGui.TextWrapped("Each group is its own window. The default groups can be renamed but not deleted.");
        if (ImGui.Button("Add group"))
        {
            Config.Groups.Add(new CooldownGroup { Name = $"Group {Config.Groups.Count + 1}" });
            Config.Save();
            plugin.SyncGroupWindows();
        }
        ImGui.Separator();

        CooldownGroup? toDelete = null;
        foreach (var g in Config.Groups)
        {
            ImGui.PushID(g.Id.ToString());
            if (ImGui.CollapsingHeader($"{g.Name}###hdr", ImGuiTreeNodeFlags.DefaultOpen))
            {
                var name = g.Name;
                if (ImGui.InputText("Name", ref name, 40) && !string.IsNullOrWhiteSpace(name)) { g.Name = name; Config.Save(); }

                var visible = g.Visible;
                if (ImGui.Checkbox("Show window", ref visible)) { g.Visible = visible; Config.Save(); }
                ImGui.SameLine();
                var locked = g.Locked;
                if (ImGui.Checkbox("Lock position", ref locked)) { g.Locked = locked; Config.Save(); }
                ImGui.SameLine();
                var title = g.ShowTitleBar;
                if (ImGui.Checkbox("Title bar", ref title)) { g.ShowTitleBar = title; Config.Save(); }
                ImGui.SameLine();
                var bg = g.ShowBackground;
                if (ImGui.Checkbox("Background", ref bg)) { g.ShowBackground = bg; Config.Save(); }

                var coTank = g.CastOnCoTank;
                if (ImGui.Checkbox("Cast on the other tank (OT Sent Mits)", ref coTank)) { g.CastOnCoTank = coTank; Config.Save(); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Clicking an icon in this group casts it on the other tank in your party, without targeting them.");
                var onTank = g.CastOnTank;
                if (ImGui.Checkbox("Cast on the tank (healers)", ref onTank)) { g.CastOnTank = onTank; if (onTank) g.CastOnCoTank = false; Config.Save(); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Clicking an icon in this group casts it on the tank who's tanking (the one enemies are attacking), without targeting them.");
                var fromCp = g.FromCombatPilot;
                if (ImGui.Checkbox("Icons from Combat Pilot (its job file's damage abilities)", ref fromCp)) { g.FromCombatPilot = fromCp; Config.Save(); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Shows the abilities Combat Pilot lists for your current job. While it flies Live,\nclicks in every group go into its plan (next slot they fit) instead of straight to the game.");

                var columns = g.Columns;
                if (ImGui.SliderInt("Columns", ref columns, 1, 12)) { g.Columns = columns; Config.Save(); }
                var iconSize = g.IconSize;
                if (ImGui.SliderInt("Icon size", ref iconSize, 20, 96)) { g.IconSize = iconSize; Config.Save(); }

                if (!g.IsDefault && ImGui.Button("Delete group")) toDelete = g;
            }
            ImGui.PopID();
        }

        if (toDelete != null)
        {
            Config.Groups.Remove(toDelete);
            foreach (var list in Config.Jobs.Values) list.RemoveAll(a => a.GroupId == toDelete.Id); // back to Hidden
            Config.Save();
            plugin.SyncGroupWindows();
        }
    }

    // ================================================================ Display

    private void DrawDisplay()
    {
        var numbers = Config.ShowCooldownNumbers;
        if (ImGui.Checkbox("Show seconds remaining on icons", ref numbers)) { Config.ShowCooldownNumbers = numbers; Config.Save(); }

        var tooltips = Config.ShowTooltips;
        if (ImGui.Checkbox("Show ability name on hover", ref tooltips)) { Config.ShowTooltips = tooltips; Config.Save(); }

        var tint = Config.TintUnusable;
        if (ImGui.Checkbox("Tint red when off cooldown but unusable (no target, out of range...)", ref tint)) { Config.TintUnusable = tint; Config.Save(); }

        ImGui.Spacing();
        ImGui.TextUnformatted("Alerts (in combat; icons pulse gold when due)");
        var b = Config.PulseBeforeBusters;
        if (ImGui.Checkbox("Tank-group icons before tank busters", ref b)) { Config.PulseBeforeBusters = b; Config.Save(); }
        var r = Config.PulseBeforeRaidwides;
        if (ImGui.Checkbox("Defensive (group) icons before raidwides and stacks", ref r)) { Config.PulseBeforeRaidwides = r; Config.Save(); }
        var u = Config.PulseMissingUpkeep;
        if (ImGui.Checkbox("Regen / Aspected Benefic / Kardia when it's not on the tank", ref u)) { Config.PulseMissingUpkeep = u; Config.Save(); }
        var lead = Config.AlertLeadSeconds;
        ImGui.SetNextItemWidth(160);
        if (ImGui.SliderFloat("Seconds of warning", ref lead, 1, 15, "%.0f")) { Config.AlertLeadSeconds = lead; Config.Save(); }
        ImGui.TextDisabled("Buster/raidwide timing comes from Mit Planner's timeline, or BossMod if Mit Planner has none.");

        ImGui.Spacing();
        ImGui.TextDisabled("Tip: turn off a group's title bar and lock it to make it look like a hotbar.");

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.TextUnformatted("Floating \"Plugins\" button (stays up during cutscenes)");
        var pb = Config.ShowPluginsButton;
        if (ImGui.Checkbox("Show it", ref pb)) { Config.ShowPluginsButton = pb; Config.Save(); }
        ImGui.SameLine();
        var co = Config.PluginsButtonCutscenesOnly;
        if (ImGui.Checkbox("Only during cutscenes", ref co)) { Config.PluginsButtonCutscenesOnly = co; Config.Save(); }
        ImGui.SameLine();
        var lk = Config.PluginsButtonLocked;
        if (ImGui.Checkbox("Lock position", ref lk)) { Config.PluginsButtonLocked = lk; Config.Save(); }
        ImGui.TextDisabled("Opens the plugin installer (installed / updates), Dalamud settings, or any plugin's window or settings.\n" +
                           "Other plugins' windows still follow Dalamud's \"Hide plugin UI during cutscenes\" setting."); 
    }

    // ================================================================ Heal Board

    private static readonly string[] PlacementNames = { "On me", "On the tank", "Arena centre" };
    private int addPick;

    private void DrawHealBoard()
    {
        ImGui.TextWrapped("Healers only: party bars (tanks on top) and all your heals in one window. " +
                          "Left/right-click a bar to cast your two click heals on that person. Buttons cast on the selected person " +
                          "(ground heals at their spot). Controller: /healboard commands in cross-hotbar macros (README).");
        var on = Config.HealBoardEnabled;
        if (ImGui.Checkbox("Show the Heal Board (healers)", ref on)) { Config.HealBoardEnabled = on; Config.Save(); }
        var locked = Config.HealBoardLocked;
        if (ImGui.Checkbox("Lock position", ref locked)) { Config.HealBoardLocked = locked; Config.Save(); }
        ImGui.SameLine();
        var title = Config.HealBoardTitleBar;
        if (ImGui.Checkbox("Title bar", ref title)) { Config.HealBoardTitleBar = title; Config.Save(); }
        var width = Config.HealBoardWidth;
        ImGui.SetNextItemWidth(200);
        if (ImGui.SliderInt("Bar width", ref width, 160, 600)) { Config.HealBoardWidth = width; Config.Save(); }
        var bs = Config.HealBoardButtonSize;
        ImGui.SetNextItemWidth(200);
        if (ImGui.SliderInt("Button size", ref bs, 20, 64)) { Config.HealBoardButtonSize = bs; Config.Save(); }
        var cols = Config.HealBoardColumns;
        ImGui.SetNextItemWidth(200);
        if (ImGui.SliderInt("Buttons per row", ref cols, 1, 16)) { Config.HealBoardColumns = cols; Config.Save(); }
        var ahead = Config.HealBoardIncomingSeconds;
        ImGui.SetNextItemWidth(200);
        if (ImGui.SliderFloat("Incoming damage look-ahead (s)", ref ahead, 2, 14, "%.0f")) { Config.HealBoardIncomingSeconds = ahead; Config.Save(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("How far ahead each bar's incoming-damage strip looks. 7 s = two GCDs plus a re-look.\n" +
            "Bosses: busters and raid-wides on Mit Planner's timeline, sized from its hit table. Everywhere: each person's damage over the last 4 s.\n" +
            "[Estimate] Hit sizes are before mitigation.");

        var me = Plugin.ObjectTable.LocalPlayer;
        ImGui.Separator();
        if (me == null || !HealLayouts.IsHealer(me.ClassJob.RowId)) { ImGui.TextDisabled("Switch to a healer to edit its layout."); return; }
        var job = me.ClassJob.RowId;
        var layout = Config.HealBoardFor(job);
        ImGui.TextUnformatted($"{me.ClassJob.ValueNullable?.Name.ExtractText()} layout (saved per job)");
        if (ImGui.SmallButton("Reset this job to the starter layout")) { Config.HealBoardJobs[job] = HealLayouts.For(job); Config.Save(); return; }

        var ids = layout.Buttons.Select(b => b.ActionId).ToList();
        var names = ids.Select(HealCaster.Name).ToArray();
        ImGui.TextWrapped("Left-click on a bar: smart. It picks the heal from Combat Pilot's heal rules for this job " +
                          "(off-GCD heal if they're under its line, else a GCD heal, else the first ready GCD heal). Hover a bar to see what it would cast.");
        ClickPick("Left-click when nothing else is ready", layout.LeftClick, ids, names, v => layout.LeftClick = v);
        ClickPick("Right-click on a bar", layout.RightClick, ids, names, v => layout.RightClick = v);

        ImGui.Spacing();
        HealButton? remove = null;
        for (var i = 0; i < layout.Buttons.Count; i++)
        {
            var b = layout.Buttons[i];
            ImGui.PushID($"hbrow{i}");
            if (ImGui.ArrowButton("##up", ImGuiDir.Up) && i > 0) { (layout.Buttons[i - 1], layout.Buttons[i]) = (layout.Buttons[i], layout.Buttons[i - 1]); Config.Save(); }
            ImGui.SameLine();
            if (ImGui.ArrowButton("##dn", ImGuiDir.Down) && i < layout.Buttons.Count - 1) { (layout.Buttons[i + 1], layout.Buttons[i]) = (layout.Buttons[i], layout.Buttons[i + 1]); Config.Save(); }
            ImGui.SameLine();
            ImGui.TextUnformatted(HealCaster.Name(b.ActionId) + (HealCaster.Unlocked(b.ActionId) ? "" : " (above your level)"));
            if (HealCaster.IsGround(b.ActionId))
            {
                ImGui.SameLine();
                var p = (int)b.Placement;
                ImGui.SetNextItemWidth(130);
                if (ImGui.Combo("##place", ref p, PlacementNames, PlacementNames.Length)) { b.Placement = (GroundPlacement)p; Config.Save(); }
            }
            ImGui.SameLine();
            if (ImGui.SmallButton("Remove")) remove = b;
            ImGui.PopID();
        }
        if (remove != null) { layout.Buttons.Remove(remove); Config.Save(); }

        // Add any other action of this job (GCD heals included).
        var catalog = ActionCatalog.ForCurrentJob().Select(e => e.ActionId).Where(id => !ActionCatalog.IsGeneralAction(id))
            .Concat(HealLayouts.For(job).Buttons.Select(b => b.ActionId))
            .Distinct().Where(id => !ids.Contains(id)).ToList();
        if (catalog.Count > 0)
        {
            var labels = catalog.Select(HealCaster.Name).ToArray();
            addPick = Math.Clamp(addPick, 0, catalog.Count - 1);
            ImGui.SetNextItemWidth(220);
            ImGui.Combo("##add", ref addPick, labels, labels.Length);
            ImGui.SameLine();
            if (ImGui.Button("Add button"))
            {
                var id = catalog[addPick];
                layout.Buttons.Add(new HealButton { ActionId = id, Placement = HealLayouts.For(job).Buttons.FirstOrDefault(x => x.ActionId == id)?.Placement ?? GroundPlacement.Self });
                Config.Save();
            }
        }
    }

    private void ClickPick(string label, uint current, List<uint> ids, string[] names, Action<uint> set)
    {
        if (ids.Count == 0) return;
        var i = Math.Max(0, ids.IndexOf(current));
        ImGui.SetNextItemWidth(220);
        if (ImGui.Combo(label, ref i, names, names.Length)) { set(ids[i]); Config.Save(); }
    }
}
