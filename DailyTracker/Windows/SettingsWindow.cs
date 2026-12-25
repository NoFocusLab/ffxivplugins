using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace DailyTracker.Windows;

public sealed class SettingsWindow : Window
{
    private static readonly string[] ResetNames = { "Daily", "Weekly" };
    private static readonly Vector4 Dim = new(0.6f, 0.6f, 0.6f, 1f);
    private readonly Plugin plugin;
    private string newName = "";
    private int newReset;

    private Configuration C => plugin.Configuration;

    public SettingsWindow(Plugin plugin) : base("Daily Tracker settings###DailyTrackerSettings")
    {
        this.plugin = plugin;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(380, 300), MaximumSize = new Vector2(800, 1000) };
    }

    public override void Draw()
    {
        var changed = false;

        var show = C.ShowTracker;
        if (ImGui.Checkbox("Show the tracker (/dailies)", ref show)) { C.ShowTracker = show; plugin.Tracker.IsOpen = show; changed = true; }
        var locked = C.Locked;
        if (ImGui.Checkbox("Lock its position", ref locked)) { C.Locked = locked; changed = true; }
        var hide = C.HideDone;
        if (ImGui.Checkbox("Hide lines that are done", ref hide)) { C.HideDone = hide; changed = true; }
        var combat = C.ShowInCombat;
        if (ImGui.Checkbox("Show in combat", ref combat)) { C.ShowInCombat = combat; changed = true; }
        var duties = C.ShowInDuties;
        if (ImGui.Checkbox("Show in duties", ref duties)) { C.ShowInDuties = duties; changed = true; }

        ImGui.Separator();
        ImGui.TextUnformatted("Track:");
        foreach (var (key, label) in Checklist.BuiltIn)
        {
            var on = !C.HiddenItems.Contains(key);
            if (ImGui.Checkbox(label + "##" + key, ref on))
            {
                if (on) C.HiddenItems.Remove(key); else C.HiddenItems.Add(key);
                changed = true;
            }
        }

        ImGui.Separator();
        ImGui.TextUnformatted("Your own items (tick them in the tracker; they clear at the reset):");
        for (var i = 0; i < C.ManualItems.Count; i++)
        {
            var m = C.ManualItems[i];
            ImGui.PushID(i);
            ImGui.SetNextItemWidth(200);
            var name = m.Name;
            if (ImGui.InputText("##name", ref name, 60) && !string.IsNullOrWhiteSpace(name)) { m.Name = name; changed = true; }
            ImGui.SameLine();
            ImGui.SetNextItemWidth(90);
            var r = (int)m.Reset;
            if (ImGui.Combo("##reset", ref r, ResetNames, ResetNames.Length)) { m.Reset = (ResetKind)r; changed = true; }
            ImGui.SameLine();
            if (ImGui.SmallButton("Remove")) { C.ManualItems.RemoveAt(i); changed = true; ImGui.PopID(); break; }
            ImGui.PopID();
        }
        ImGui.SetNextItemWidth(200);
        ImGui.InputTextWithHint("##newname", "e.g. Hunt bills, Doman Enclave", ref newName, 60);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(90);
        ImGui.Combo("##newreset", ref newReset, ResetNames, ResetNames.Length);
        ImGui.SameLine();
        if (ImGui.SmallButton("Add") && !string.IsNullOrWhiteSpace(newName))
        {
            C.ManualItems.Add(new ManualItem { Name = newName.Trim(), Reset = (ResetKind)newReset });
            newName = "";
            changed = true;
        }
        ImGui.TextColored(Dim, "Daily reset 15:00 UTC, weekly reset Tuesday 08:00 UTC.");

        if (changed) { C.Save(); plugin.Checklist.Invalidate(); }
    }
}
