using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.Windowing;

namespace DailyTracker.Windows;

/// <summary>The small movable checklist.</summary>
public sealed class TrackerWindow : Window
{
    private static readonly Vector4 TodoColor = new(1f, 0.82f, 0.35f, 1f);
    private static readonly Vector4 DoneColor = new(0.45f, 0.75f, 0.45f, 1f);
    private static readonly Vector4 InfoColor = new(0.85f, 0.85f, 0.85f, 1f);
    private static readonly Vector4 DimColor = new(0.6f, 0.6f, 0.6f, 1f);

    private readonly Plugin plugin;
    private Configuration C => plugin.Configuration;

    public TrackerWindow(Plugin plugin) : base("Daily Tracker###DailyTracker")
    {
        this.plugin = plugin;
        IsOpen = C.ShowTracker;
        RespectCloseHotkey = false;
        Flags = ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoCollapse |
                ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoFocusOnAppearing;
    }

    public override void PreDraw()
    {
        if (C.Locked) Flags |= ImGuiWindowFlags.NoMove;
        else Flags &= ~ImGuiWindowFlags.NoMove;
    }

    public override bool DrawConditions()
    {
        if (Plugin.ObjectTable.LocalPlayer == null) return false;
        if (!C.ShowInCombat && Plugin.Condition[ConditionFlag.InCombat]) return false;
        if (!C.ShowInDuties && (Plugin.Condition[ConditionFlag.BoundByDuty] || Plugin.Condition[ConditionFlag.BoundByDuty56])) return false;
        return true;
    }

    public override void OnClose() { if (C.ShowTracker) { C.ShowTracker = false; C.Save(); } }
    public override void OnOpen() { if (!C.ShowTracker) { C.ShowTracker = true; C.Save(); } }

    public override void Draw()
    {
        var lines = plugin.Checklist.Lines();
        var shown = 0;
        foreach (var l in lines)
        {
            if (C.HideDone && l.State == LineState.Done) continue;
            shown++;
            var (mark, color) = l.State switch
            {
                LineState.Done => ("[x]", DoneColor),
                LineState.Todo => ("[ ]", TodoColor),
                LineState.Unknown => (" ? ", DimColor),
                _ => (" - ", InfoColor),
            };
            ImGui.PushStyleColor(ImGuiCol.Text, color);
            var clicked = l.Action == LineAction.None
                ? Text($"{mark} {l.Text}")
                : ImGui.Selectable($"{mark} {l.Text}##{l.Key}", false, ImGuiSelectableFlags.None);
            ImGui.PopStyleColor();
            if (ImGui.IsItemHovered() && l.Tooltip.Length > 0) ImGui.SetTooltip(l.Tooltip);
            if (clicked) Act(l);
        }
        if (shown == 0) ImGui.TextColored(DoneColor, lines.Count == 0 ? "Nothing tracked (see settings)." : "All done!");

        ImGui.Spacing();
        if (ImGui.SmallButton("Allied")) plugin.AlliedWindow.Toggle();
        ImGui.SameLine();
        if (ImGui.SmallButton("Settings")) plugin.Settings.Toggle();
    }

    private static bool Text(string s) { ImGui.TextUnformatted(s); return false; }

    private void Act(Line l)
    {
        switch (l.Action)
        {
            case LineAction.AlliedWindow: plugin.AlliedWindow.Toggle(); break;
            case LineAction.Vsatisfy: Plugin.OpenVsatisfy(); break;
            case LineAction.SaucerRun: Plugin.OpenSaucerRun(); break;
            case LineAction.ToggleManual when l.Manual != null:
                l.Manual.DoneAt = l.State == LineState.Done ? DateTime.MinValue : DateTime.UtcNow;
                C.Save();
                plugin.Checklist.Invalidate();
                break;
        }
    }
}
