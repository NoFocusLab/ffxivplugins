using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Windowing;

namespace CooldownGrid.HealBoard;

/// <summary>
/// The Heal Board: a Tank box (main tank, other tank: large bars), an Everyone-else box (smaller
/// bars, you included) and the job's heals as buttons underneath. Plain left/right-click on a bar
/// casts the job's two click heals on that member; buttons cast on the selected member (ground
/// heals at their placement). Controller: /healboard commands from cross-hotbar macros.
/// </summary>
public sealed class HealBoardWindow : Window
{
    // ABGR colours
    private const uint BarBack = 0xC0202020;
    private const uint HpHigh = 0xFF3CB043;     // green
    private const uint HpMid = 0xFF2FB4E0;      // amber
    private const uint HpLow = 0xFF3030D8;      // red
    private const uint ShieldColor = 0xC0F0F0F0;
    private const uint DeadColor = 0xFF505050;
    private const uint TextColor = 0xFFFFFFFF;
    private const uint ShadowColor = 0xFF000000;
    private const uint SelectColor = 0xFFFFD040; // light blue
    private const uint LowestColor = 0xFF40E0FF; // yellow
    private const uint DimColor = 0xB0000000;
    private const uint UnusableColor = 0x500000FF;
    private const uint ChargeColor = 0xFF7FFFFF;
    private const uint BoxBorder = 0x60FFFFFF;
    private const uint IncomingColor = 0xA02020B0;  // translucent dark red: HP expected to go
    private const uint LethalColor = 0xFF2020FF;    // red
    private const uint BusterTick = 0xFF2090FF;     // orange
    private const uint RaidwideTick = 0xFFE060C0;   // purple
    private const uint HealColor = 0xC040E060;      // translucent green: HP coming back (HoT ticks, faerie)

    private const float TankBarHeight = 34f;
    private const float OtherBarHeight = 22f;
    private const float IconSmall = 16f;

    private readonly Plugin plugin;
    private Configuration Config => plugin.Configuration;

    public HealBoardWindow(Plugin plugin) : base("Heal Board###CDGHealBoard")
    {
        this.plugin = plugin;
        RespectCloseHotkey = false;
        IsOpen = true;   // shown/hidden by DrawConditions
    }

    /// <summary>Shown for healers when the board is on.</summary>
    public static bool Wanted(Configuration config)
    {
        var me = Plugin.ObjectTable.LocalPlayer;
        return config.HealBoardEnabled && me != null && HealLayouts.IsHealer(me.ClassJob.RowId);
    }

    public override bool DrawConditions() => Wanted(Config) && !Plugin.PluginInterface.UiBuilder.CutsceneActive;

    public override void PreDraw()
    {
        Flags = ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoFocusOnAppearing |
                ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoCollapse;
        if (Config.HealBoardLocked) Flags |= ImGuiWindowFlags.NoMove;
        if (!Config.HealBoardTitleBar) Flags |= ImGuiWindowFlags.NoTitleBar;
        ShowCloseButton = false;
    }

    public override void Draw()
    {
        var me = Plugin.ObjectTable.LocalPlayer;
        if (me == null) return;
        var layout = Config.HealBoardFor(me.ClassJob.RowId);
        var party = PartyView.Read();
        var all = PartyView.All(party).ToList();
        var selected = HealCaster.Selected(all);
        var lowest = PartyView.Lowest(all, layout.LeftClick);
        var width = Math.Max(160, Config.HealBoardWidth);

        // "Lowest" right now (what /healboard ... lowest would pick) and the selection.
        ImGui.TextColored(new Vector4(1f, 0.88f, 0.25f, 1f), $"Lowest: {(lowest == null ? "-" : $"{lowest.Name} {lowest.HpFraction * 100:0}%")}");
        ImGui.SameLine();
        ImGui.TextDisabled($"  Selected: {selected?.Name ?? "-"}");
        if (HealCaster.Waiting is { } next)
        {
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(0.45f, 0.9f, 1f, 1f), $"  Next: {next}");
        }

        var mt = party.Tanks.FirstOrDefault();
        Box("Tanks", party.Tanks, TankBarHeight, width, layout, selected, lowest, mt);
        Box("Party", party.Others, OtherBarHeight, width, layout, selected, lowest, mt);
        Buttons(layout, party, selected, width);
    }

    private void Box(string id, List<BoardMember> members, float barHeight, float width, HealBoardJob layout, BoardMember? selected, BoardMember? lowest, BoardMember? mt)
    {
        if (members.Count == 0)
        {
            if (id == "Tanks") ImGui.TextDisabled("No tank in the party.");
            return;
        }
        var start = ImGui.GetCursorScreenPos();
        ImGui.BeginGroup();
        foreach (var m in members) Bar(m, barHeight, width, layout, selected, lowest, mt != null && mt.EntityId == m.EntityId);
        ImGui.EndGroup();
        var end = ImGui.GetItemRectMax();
        ImGui.GetWindowDrawList().AddRect(start - new Vector2(2), new Vector2(start.X + width + 2, end.Y + 2), BoxBorder, 3f);
        ImGui.Dummy(new Vector2(0, 2));
    }

    private void Bar(BoardMember m, float height, float width, HealBoardJob layout, BoardMember? selected, BoardMember? lowest, bool mainTank)
    {
        var horizon = Math.Clamp(Config.HealBoardIncomingSeconds, 2f, 14f);
        var forecast = IncomingDamage.For(m, mainTank, horizon);
        var draw = ImGui.GetWindowDrawList();
        var size = new Vector2(width, height);
        var tl = ImGui.GetCursorScreenPos();
        var br = tl + size;

        ImGui.PushID($"bar{m.EntityId}");
        ImGui.InvisibleButton("##b", size);
        var left = ImGui.IsItemClicked(ImGuiMouseButton.Left);
        var right = ImGui.IsItemClicked(ImGuiMouseButton.Right);
        var hovered = ImGui.IsItemHovered();
        ImGui.PopID();

        var faded = m.OutOfRange || m.ObjectId == 0;
        uint Fade(uint c) => faded ? (c & 0x00FFFFFF) | ((uint)((c >> 24) * 0.45f) << 24) : c;

        draw.AddRectFilled(tl, br, BarBack, 3f);
        if (m.Dead)
        {
            draw.AddRectFilled(tl, br, Fade(DeadColor), 3f);
        }
        else if (m.MaxHp > 0)
        {
            var hp = Math.Clamp(m.HpFraction, 0f, 1f);
            var col = hp > 0.6f ? HpHigh : hp > 0.3f ? HpMid : HpLow;
            draw.AddRectFilled(tl, new Vector2(tl.X + width * hp, br.Y), Fade(col), 3f);
            if (m.ShieldPercent > 0)
            {
                // Shield after the HP; if HP + shield is over full, it covers the right end instead.
                var sh = Math.Clamp(m.ShieldPercent / 100f, 0f, 1f);
                var from = Math.Min(hp, 1f - sh);
                var y0 = br.Y - Math.Max(4f, height * 0.3f);
                draw.AddRectFilled(new Vector2(tl.X + width * from, y0), new Vector2(tl.X + width * (from + sh), br.Y), Fade(ShieldColor), 2f);
            }
        }

        // Incoming damage (stage 2): the part of the HP fill expected to go over the look-ahead, and a
        // thin strip along the top with a tick for each timeline hit (orange buster, purple raid-wide).
        // Red: down to the lowest HP expected (heals and shield counted). Green: HoT/faerie HP coming back.
        if (!m.Dead && m.MaxHp > 0)
        {
            var hp = Math.Clamp(m.HpFraction, 0f, 1f);
            var low = Math.Clamp(forecast.MinHp / m.MaxHp, 0f, 1f);
            if (forecast.Expected > 0 && low < hp)
                draw.AddRectFilled(new Vector2(tl.X + width * low, tl.Y), new Vector2(tl.X + width * hp, br.Y - Math.Max(4f, height * 0.3f)), Fade(IncomingColor));
            if (forecast.HealTotal > 0)
            {
                var back = Math.Clamp(forecast.HealTotal / m.MaxHp, 0f, 1f - hp);
                var y1 = tl.Y + Math.Max(4f, height * 0.25f);
                draw.AddRectFilled(new Vector2(tl.X + width * hp, tl.Y), new Vector2(tl.X + width * (hp + back), y1), Fade(HealColor));
            }
        }
        foreach (var hit in forecast.Hits)
        {
            var hx = tl.X + width * Math.Clamp(hit.InSeconds / horizon, 0f, 1f);
            draw.AddRectFilled(new Vector2(hx - 1.5f, tl.Y), new Vector2(hx + 1.5f, tl.Y + Math.Max(4f, height * 0.25f)), Fade(hit.Buster ? BusterTick : RaidwideTick));
        }
        if (forecast.Lethal) draw.AddRect(tl, br, LethalColor, 3f, ImDrawFlags.None, 2.5f);

        // Name, job and HP % (or state).
        var state = m.Dead ? "DEAD" : m.ObjectId == 0 ? "not nearby" : m.OutOfRange ? $"{m.HpFraction * 100:0}% (far)" : $"{m.HpFraction * 100:0}%";
        var label = $"{m.Job} {Short(m.Name)}";
        var textY = tl.Y + (height - ImGui.GetTextLineHeight()) / 2;
        Text(draw, new Vector2(tl.X + 4, textY), Fade(TextColor), label);
        var stateSize = ImGui.CalcTextSize(state);
        Text(draw, new Vector2(br.X - stateSize.X - 4, textY), Fade(forecast.Lethal ? LethalColor : TextColor), state);

        // Key mits / HoTs, small icons after the name.
        var iconSize = Math.Min(IconSmall, height - 4);
        var x = tl.X + 8 + ImGui.CalcTextSize(label).X;
        var maxX = br.X - stateSize.X - 8;
        foreach (var s in m.Statuses)
        {
            if (x + iconSize > maxX) break;
            var tex = Plugin.TextureProvider.GetFromGameIcon(new GameIconLookup(s.Icon)).GetWrapOrEmpty();
            var y = tl.Y + (height - iconSize) / 2;
            draw.AddImage(tex.Handle, new Vector2(x, y), new Vector2(x + iconSize * 0.75f, y + iconSize));
            x += iconSize * 0.75f + 2;
        }

        if (lowest != null && lowest.EntityId == m.EntityId)
            draw.AddRect(tl, br, LowestColor, 3f, ImDrawFlags.None, 1.5f);
        if (selected != null && selected.EntityId == m.EntityId)
            draw.AddRect(tl - new Vector2(2), br + new Vector2(2), SelectColor, 3f, ImDrawFlags.None, 2.5f);

        if (hovered && Config.ShowTooltips)
        {
            var smart = HealLadder.Choose(m, layout, log: false);
            var icons = m.Statuses.Count > 0 ? "\n" + string.Join(", ", m.Statuses.Select(s => s.Remaining > 0 ? $"{s.Name} {s.Remaining:0}s" : s.Name)) : "";
            ImGui.SetTooltip($"{m.Name} ({m.Job})  {m.Hp:N0} / {m.MaxHp:N0}{(m.ShieldPercent > 0 ? $"  +{m.ShieldPercent}% shield" : "")}{icons}\n" +
                             IncomingDamage.Describe(forecast, m, horizon) + "\n" +
                             $"Left-click now: {smart.Name} ({smart.Reason})\n" +
                             $"Right-click: {HealCaster.Name(layout.RightClick)}");
        }

        if (left || right)
        {
            HealCaster.Select(m, "clicked");
            var action = left ? HealLadder.Choose(m, layout, log: true).ActionId : layout.RightClick;
            if (action != 0 && HealCaster.CastOn(action, m) is { } err) Plugin.ChatGui.Print($"[Heal Board] {err}");
        }
    }

    private void Buttons(HealBoardJob layout, (List<BoardMember> Tanks, List<BoardMember> Others) party, BoardMember? selected, float width)
    {
        var size = new Vector2(Math.Clamp(Config.HealBoardButtonSize, 20, 64));
        var columns = Math.Max(1, Config.HealBoardColumns);
        var col = 0;
        ImGui.Dummy(new Vector2(0, 2));
        foreach (var b in layout.Buttons)
        {
            if (!HealCaster.Unlocked(b.ActionId)) continue;
            if (col > 0) ImGui.SameLine();
            Button(b, layout, party, selected, size);
            col = (col + 1) % columns;
        }
    }

    private void Button(HealButton b, HealBoardJob layout, (List<BoardMember> Tanks, List<BoardMember> Others) party, BoardMember? selected, Vector2 size)
    {
        var ground = HealCaster.IsGround(b.ActionId);
        var party1 = HealCaster.CanTargetParty(b.ActionId);
        var targetId = !ground && party1 && selected != null ? selected.ObjectId : 0xE000_0000;
        // Eukrasian heals: usable when Eukrasia is (the game says no to them until it's up).
        var status = b.ActionId is HealLayouts.EukrasianDiagnosis or HealLayouts.EukrasianPrognosis
            ? ActionState.Get(HealLayouts.Eukrasia) : ActionState.Get(b.ActionId, targetId);
        var entry = ActionCatalog.FindLive(b.ActionId);
        var texture = Plugin.TextureProvider.GetFromGameIcon(new GameIconLookup(entry?.Icon ?? 0)).GetWrapOrEmpty();

        var tl = ImGui.GetCursorScreenPos();
        ImGui.PushID($"hb{b.ActionId}");
        ImGui.Image(texture.Handle, size);
        var left = ImGui.IsItemClicked(ImGuiMouseButton.Left);
        var right = ImGui.IsItemClicked(ImGuiMouseButton.Right);
        var hovered = ImGui.IsItemHovered();
        ImGui.PopID();

        var draw = ImGui.GetWindowDrawList();
        var br = tl + size;
        if (status.OnCooldown) draw.AddRectFilled(tl, br, DimColor);
        else if (Config.TintUnusable && !status.Usable) draw.AddRectFilled(tl, br, UnusableColor);
        if (Config.ShowCooldownNumbers && status.Remaining > 0.05f && (entry?.RecastSeconds ?? 0) > 2.6f)
        {
            var t = status.Remaining >= 60 ? $"{(int)status.Remaining / 60}:{(int)status.Remaining % 60:00}"
                  : status.Remaining >= 10 ? $"{(int)status.Remaining}" : $"{status.Remaining:0.0}";
            Text(draw, tl + (size - ImGui.CalcTextSize(t)) / 2, TextColor, t);
        }
        if (status.MaxCharges > 1)
        {
            var t = status.Charges.ToString();
            Text(draw, br - ImGui.CalcTextSize(t) - new Vector2(2, 1), ChargeColor, t);
        }
        if (ground)
        {
            // Small corner letter: where it goes (S you, T tank, C arena centre).
            var tag = b.Placement switch { GroundPlacement.Tank => "T", GroundPlacement.ArenaCentre => "C", _ => "S" };
            Text(draw, tl + new Vector2(2, 0), LowestColor, tag);
        }

        if (hovered && Config.ShowTooltips)
        {
            string where;
            if (ground) where = HealCaster.GroundSpot(b.Placement, party.Tanks).Label + "\nRight-click: change where it goes (you / tank / arena centre)";
            else if (party1) where = $"on {selected?.Name ?? "the tank"} (selected)";
            else where = "on you / the party";
            var state = status.OnCooldown ? $"{status.Remaining:0.0}s" : status.Usable ? "Ready" : "Can't use right now";
            ImGui.SetTooltip($"{HealCaster.Name(b.ActionId)} - {state}\n{where}");
        }

        if (left && HealCaster.Cast(b.ActionId, null, layout) is { } err) Plugin.ChatGui.Print($"[Heal Board] {err}");
        if (right && ground)
        {
            b.Placement = b.Placement switch
            {
                GroundPlacement.Self => GroundPlacement.Tank,
                GroundPlacement.Tank => GroundPlacement.ArenaCentre,
                _ => GroundPlacement.Self,
            };
            Config.Save();
            Plugin.Log.Information($"[HealBoard] {HealCaster.Name(b.ActionId)} placement -> {b.Placement}.");
        }
    }

    private static string Short(string name) => name.Length > 14 ? name[..13] + "." : name;

    private static void Text(ImDrawListPtr draw, Vector2 pos, uint color, string text)
    {
        draw.AddText(pos + new Vector2(1, 1), ShadowColor, text);
        draw.AddText(pos, color, text);
    }
}
