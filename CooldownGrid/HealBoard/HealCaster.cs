using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game;
using Action = Lumina.Excel.Sheets.Action;

namespace CooldownGrid.HealBoard;

/// <summary>
/// Everything the Heal Board presses: who a heal goes to (tank, other tank, lowest, selected, you),
/// where a ground heal goes (you, the tank, the arena centre), Sage's Eukrasia step, and the
/// board's selection that the controller commands move. Every press is logged with its target and
/// the game's answer.
/// </summary>
public static unsafe class HealCaster
{
    /// <summary>The highlighted member (controller selection). 0 = none, which reads as the tank.</summary>
    public static ulong SelectedId { get; private set; }

    // ------------------------------------------------------------------ action info

    public static Action? Row(uint actionId) => Plugin.DataManager.GetExcelSheet<Action>().GetRowOrDefault(actionId);

    /// <summary>Ground-placed (the game asks for a spot): Asylum, Sacred Soil, Earthly Star, Liturgy...</summary>
    public static bool IsGround(uint actionId) => Row(actionId)?.TargetArea ?? false;

    /// <summary>Rolls the GCD (cooldown group 58, its own or its additional one).</summary>
    public static bool OnGcd(uint actionId) => Row(actionId) is { } r && (r.CooldownGroup == 58 || r.AdditionalCooldownGroup == 58);

    public static bool CanTargetParty(uint actionId) => Row(actionId)?.CanTargetParty ?? false;

    /// <summary>Your level allows it (the button stays hidden otherwise).</summary>
    public static bool Unlocked(uint actionId)
    {
        var me = Plugin.ObjectTable.LocalPlayer;
        return me != null && Row(actionId) is { } r && r.ClassJobLevel <= me.Level;
    }

    public static string Name(uint actionId)
    {
        var am = ActionManager.Instance();
        var live = am != null ? am->GetAdjustedActionId(actionId) : actionId;
        return Row(live)?.Name.ExtractText() ?? Row(actionId)?.Name.ExtractText() ?? $"action {actionId}";
    }

    // ------------------------------------------------------------------ selection

    public static void Select(BoardMember? m, string why)
    {
        SelectedId = m?.ObjectId ?? 0;
        Plugin.Log.Debug($"[HealBoard] Selected {PartyView.Describe(m)} ({why}).");
    }

    /// <summary>The selected member if still in the party, else the tank, else you.</summary>
    public static BoardMember? Selected(List<BoardMember> all) =>
        all.FirstOrDefault(m => m.ObjectId != 0 && m.ObjectId == SelectedId)
        ?? all.FirstOrDefault(m => m.IsTank && !m.Dead) ?? all.FirstOrDefault(m => m.IsMe);

    /// <summary>"/healboard select next|prev|tank|ot|lowest|self|none".</summary>
    public static string? SelectCommand(string what, uint lowestAction)
    {
        var p = PartyView.Read();
        var all = PartyView.All(p).Where(m => m.ObjectId != 0).ToList();
        if (all.Count == 0) return "nobody to select.";
        var current = all.FindIndex(m => m.ObjectId == (Selected(all)?.ObjectId ?? 0));
        BoardMember? pick = what switch
        {
            "next" => all[(current + 1 + all.Count) % all.Count],
            "prev" or "previous" => all[(current - 1 + all.Count) % all.Count],
            "tank" or "mt" => p.Tanks.FirstOrDefault(),
            "ot" => PartyView.OffTank(p.Tanks),
            "lowest" => PartyView.Lowest(all, lowestAction),
            "self" or "me" => all.FirstOrDefault(m => m.IsMe),
            "none" or "clear" => null,
            _ => throw new ArgumentException("unknown"),
        };
        if (pick == null && what is not ("none" or "clear")) return $"no {what} to select.";
        Select(pick, $"/healboard select {what}");
        return null;
    }

    // ------------------------------------------------------------------ casting

    /// <summary>
    /// Cast on a party member chosen by keyword. Keywords: tank, ot, lowest, selected, self; for ground
    /// heals also centre. Null keyword = the button's placement (ground) or the selection (single target).
    /// Returns an error to show in chat, or null.
    /// </summary>
    public static string? Cast(uint actionId, string? keyword, HealBoardJob layout)
    {
        var me = Plugin.ObjectTable.LocalPlayer;
        if (me == null) return "not logged in.";
        if (!Unlocked(actionId)) return $"{Name(actionId)} isn't available at your level.";

        var p = PartyView.Read();
        var all = PartyView.All(p).ToList();

        if (IsGround(actionId))
        {
            var placement = keyword switch
            {
                "tank" or "mt" => GroundPlacement.Tank,
                "self" or "me" => GroundPlacement.Self,
                "centre" or "center" or "arena" => GroundPlacement.ArenaCentre,
                _ => layout.Buttons.FirstOrDefault(b => b.ActionId == actionId)?.Placement ?? GroundPlacement.Self,
            };
            var member = keyword is "selected" or "lowest" ? Pick(keyword, all, p.Tanks, actionId)?.ObjectId ?? 0 : 0;
            (Vector3? Spot, string Label) Spot()
            {
                var now = PartyView.Read();
                return GroundSpot(placement, now.Tanks, member == 0 ? null : PartyView.All(now).FirstOrDefault(m => m.ObjectId == member));
            }
            var (spot, label) = Spot();
            return spot == null ? $"{Name(actionId)}: {label}." : UseAt(actionId, Spot, label);
        }

        if (!CanTargetParty(actionId))
        {
            // Party heals and self buffs (Medica, Indomitability, Temperance...): no target to pick.
            return Use(actionId, 0xE000_0000, "you / the party");
        }

        var who = Pick(keyword, all, p.Tanks, actionId);
        if (who == null) return $"{Name(actionId)}: no {keyword ?? "target"} to cast on.";
        if (who.ObjectId == 0) return $"{Name(actionId)}: {who.Name} isn't nearby.";
        return Use(actionId, who.ObjectId, PartyView.Describe(who));
    }

    /// <summary>The smart pick (left-click ladder) on a member chosen by keyword: "/healboard heal lowest".</summary>
    public static string? SmartHeal(string keyword, HealBoardJob layout)
    {
        var p = PartyView.Read();
        var all = PartyView.All(p).ToList();
        var who = Pick(keyword, all, p.Tanks, layout.LeftClick);
        if (who == null) return $"no {keyword} to heal.";
        var pick = HealLadder.Choose(who, layout, log: true);
        return pick.ActionId == 0 ? "no heal to cast." : CastOn(pick.ActionId, who);
    }

    /// <summary>Cast on one member (bar clicks).</summary>
    public static string? CastOn(uint actionId, BoardMember who)
    {
        if (!Unlocked(actionId)) return $"{Name(actionId)} isn't available at your level.";
        if (IsGround(actionId))
        {
            var (at, on) = (who.Position, who.ObjectId);
            return UseAt(actionId, () => (Plugin.ObjectTable.SearchById(on)?.Position ?? at, $"on {who.Name}"), $"on {who.Name}");
        }
        if (!CanTargetParty(actionId)) return Use(actionId, 0xE000_0000, "you / the party");
        if (who.ObjectId == 0) return $"{Name(actionId)}: {who.Name} isn't nearby.";
        return Use(actionId, who.ObjectId, PartyView.Describe(who));
    }

    private static BoardMember? Pick(string? keyword, List<BoardMember> all, List<BoardMember> tanks, uint actionId) => keyword switch
    {
        "tank" or "mt" => tanks.FirstOrDefault(),
        "ot" => PartyView.OffTank(tanks),
        "lowest" => PartyView.Lowest(all, actionId),
        "self" or "me" => all.FirstOrDefault(m => m.IsMe),
        _ => Selected(all),   // "selected" or nothing said
    };

    /// <summary>Where a ground heal goes. Arena centre unknown: falls back to the tank, and says so.</summary>
    public static (Vector3? Spot, string Label) GroundSpot(GroundPlacement placement, List<BoardMember> tanks, BoardMember? member = null)
    {
        var me = Plugin.ObjectTable.LocalPlayer;
        if (member is { Chara: not null }) return (member.Position, $"on {member.Name}");
        var tank = tanks.FirstOrDefault(t => t.Chara != null);
        switch (placement)
        {
            case GroundPlacement.ArenaCentre:
                if (ArenaCentre.Get() is { } c) return (c, $"at arena centre ({ArenaCentre.Source})");
                return tank != null ? (tank.Position, $"on {tank.Name} (arena centre unknown)") : (me?.Position, "on you (arena centre unknown, no tank)");
            case GroundPlacement.Tank:
                return tank != null ? (tank.Position, $"on {tank.Name}") : (me?.Position, "on you (no tank nearby)");
            default:
                return (me?.Position, "on you");
        }
    }

    // ------------------------------------------------------------------ the queue

    /// <summary>How long a click waits for its slot (s).</summary>
    private const double Waits = 5;
    /// <summary>Handed over when the GCD has this much left (s): the game takes a GCD press in about the last half second.</summary>
    private const double QueueEdge = 0.45;
    /// <summary>An off-GCD press needs this much of the GCD left (s), or it delays the next GCD.</summary>
    private const double WeaveRoom = 0.65;

    private sealed class Click
    {
        public uint ActionId;
        /// <summary>Sage: the base spell Eukrasia turns into this one (0: none).</summary>
        public uint Base;
        public ulong Target;
        /// <summary>Ground heals: where, asked again when it goes out (the tank moves).</summary>
        public Func<(Vector3? Spot, string Label)>? At;
        public string Label = "";
        public DateTime Until;
        public DateTime NextTry = DateTime.MinValue;
        public uint LastCode;
    }

    private static Click? click;
    /// <summary>Given to the game, not out yet: still ours until then, so Combat Pilot doesn't press over it.</summary>
    private static (uint Id, ulong Target, bool Gcd, DateTime Until)? handed;
    private static DateTime gcdIdleSince = DateTime.UtcNow;

    /// <summary>What waits for a slot, for the board ("Cure II on ..."), or null.</summary>
    public static string? Waiting => click is { } c ? $"{Name(c.ActionId)} {c.Label}" : null;

    /// <summary>
    /// For Combat Pilot (IPC "CooldownGrid.HealBoardQueued"): action, target (0: none) and 1 when it takes a GCD slot, else 0.
    /// Empty: nothing waiting. It leaves that slot free and we press.
    /// </summary>
    public static ulong[] Queued()
    {
        if (click is { } c) return new ulong[] { c.ActionId, c.Target == 0xE000_0000 ? 0 : c.Target, OnGcd(c.ActionId) ? 1UL : 0UL };
        if (handed is { } h && DateTime.UtcNow < h.Until) return new ulong[] { h.Id, h.Target == 0xE000_0000 ? 0 : h.Target, h.Gcd ? 1UL : 0UL };
        return Array.Empty<ulong>();
    }

    /// <summary>
    /// Every press goes through here: now if it fits, else held up to <see cref="Waits"/> s for the first slot it fits.
    /// Until 0.12 a click before the last half second of the GCD, or during a cast, was lost. A new click replaces the old one.
    /// </summary>
    private static string? Hold(Click c)
    {
        var am = ActionManager.Instance();
        if (am == null) return "game not ready.";
        var left = RecastLeft(am, c.ActionId);
        if (left > Waits)
        {
            Plugin.Log.Information($"[HealBoard] {Name(c.ActionId)} -> {c.Label}: not held, on cooldown for {left:0}s.");
            return null;
        }
        c.Until = DateTime.UtcNow.AddSeconds(Waits);
        click = c;
        Update();
        if (click == c) Plugin.Log.Information($"[HealBoard] {Name(c.ActionId)} -> {c.Label}: held for the next slot.");
        return null;
    }

    private static string? Use(uint actionId, ulong target, string label)
    {
        // Sage: Eukrasian Diagnosis/Prognosis are Eukrasia then the base spell.
        var plain = actionId switch { HealLayouts.EukrasianDiagnosis => HealLayouts.Diagnosis, HealLayouts.EukrasianPrognosis => HealLayouts.Prognosis, _ => 0u };
        return Hold(new Click { ActionId = actionId, Base = plain, Target = target, Label = target == 0xE000_0000 ? "" : $"on {label}" });
    }

    private static string? UseAt(uint actionId, Func<(Vector3? Spot, string Label)> at, string label) =>
        Hold(new Click { ActionId = actionId, Target = 0xE000_0000, At = at, Label = label });

    /// <summary>Seconds until a use besides the GCD: an off-GCD's recast, or a GCD heal's own (Pneuma, Macrocosmos).</summary>
    private static double RecastLeft(ActionManager* am, uint actionId)
    {
        var id = am->GetAdjustedActionId(actionId);
        if (OnGcd(id))
        {
            var group = am->GetRecastGroup((int)ActionType.Action, id);
            if (group is < 0 or 57) return 0;
            var d = am->GetRecastGroupDetail(group);
            return d != null && d->IsActive ? Math.Max(0, d->Total - d->Elapsed) : 0;
        }
        if (!am->IsRecastTimerActive(ActionType.Action, id) || (ActionManager.GetMaxCharges(id, 0) > 1 && am->GetCurrentCharges(id) > 0)) return 0;
        var recast = ActionManager.GetAdjustedRecastTime(ActionType.Action, id) / 1000.0;
        var elapsed = am->GetRecastTimeElapsed(ActionType.Action, id);
        return recast <= 0 ? 0 : Math.Max(0, recast - elapsed % recast);
    }

    private static string Why(Click c) => c.LastCode == 0 ? "no slot, or out of range or sight" : PartyView.Refusal(c.LastCode);

    private static double GcdLeft(ActionManager* am)
    {
        var d = am->GetRecastGroupDetail(57);
        return d != null && d->IsActive ? Math.Max(0, d->Total - d->Elapsed) : 0;
    }

    /// <summary>Every frame: the held click goes out in the first slot it fits.</summary>
    public static void Update()
    {
        var am = ActionManager.Instance();
        var me = Plugin.ObjectTable.LocalPlayer;
        if (am == null || me == null) return;
        var now = DateTime.UtcNow;
        var gcd = GcdLeft(am);
        if (gcd > 0.05) gcdIdleSince = DateTime.MaxValue;
        else if (gcdIdleSince == DateTime.MaxValue) gcdIdleSince = now;
        if (handed is { } h && now >= h.Until) handed = null;
        if (click is not { } c) return;
        if (me.IsDead) { click = null; return; }
        if (now > c.Until)
        {
            click = null;
            Plugin.Log.Information($"[HealBoard] {Name(c.ActionId)} {c.Label}: gave up after {Waits:0}s ({Why(c)}).");
            Plugin.ChatGui.Print($"[Heal Board] {Name(c.ActionId)} didn't go out in {Waits:0} s ({Why(c)}).");
            return;
        }
        if (me.IsCasting || am->AnimationLock > 0.05f || now < c.NextTry) return;

        var step = c.ActionId;
        if (c.Base != 0)
        {
            // Eukrasia is up when the base spell shows as something else (Eukrasian Prognosis II from 96, so not
            // compared with the level 30 id: that never matched there).
            var turned = am->GetAdjustedActionId(c.Base);
            step = turned == c.Base ? HealLayouts.Eukrasia : turned;
        }
        var id = am->GetAdjustedActionId(step);
        var onGcd = OnGcd(id);
        if (onGcd)
        {
            if (gcd > QueueEdge) return;
        }
        // While Combat Pilot flies, an off-GCD waits for room before the next GCD (or for a GCD that isn't being used).
        else if (gcd < WeaveRoom && CombatPilotBridge.Live() && (now - gcdIdleSince).TotalSeconds is not (> 0.3 and < 1e6)) return;
        var target = step == HealLayouts.Eukrasia ? 0xE000_0000 : c.Target;
        c.LastCode = am->GetActionStatus(ActionType.Action, id, target, !onGcd, false);
        if (c.LastCode != 0 || RecastLeft(am, id) > (onGcd ? gcd + 0.05 : 0)) return;

        bool ok;
        var label = c.Label;
        if (c.At != null)
        {
            var (spot, where) = c.At();
            label = where;
            if (spot is not { } p) return;
            ok = am->UseActionLocation(ActionType.Action, id, 0xE000_0000, &p);
        }
        else ok = am->UseAction(ActionType.Action, id, target);
        Plugin.Log.Information($"[HealBoard] {Name(id)} {label}: {(ok ? "pressed" : "not pressed, trying again")} (GCD {gcd:0.00}s left).");
        if (!ok) { c.NextTry = now.AddSeconds(0.3); return; }
        if (step == HealLayouts.Eukrasia)
        {
            // Its heal comes on the next GCD, a second later: still this click.
            c.NextTry = now.AddSeconds(gcd + 0.2);
            c.Until = now.AddSeconds(gcd + 3);
            return;
        }
        click = null;
        handed = (c.ActionId, c.Target, onGcd, now.AddSeconds((onGcd ? gcd : 0) + 0.3));
    }

    // ------------------------------------------------------------------ names for macros

    private static uint namesJob;
    private static Dictionary<string, uint> names = new();

    /// <summary>An action of your job by name (any spacing/case: "Cure II", "cureii") or by ID.</summary>
    public static uint? Find(string text)
    {
        text = text.Trim().Trim('"', '\'');
        if (uint.TryParse(text, out var id)) return id;
        var me = Plugin.ObjectTable.LocalPlayer;
        if (me == null) return null;
        if (namesJob != me.ClassJob.RowId || names.Count == 0)
        {
            namesJob = me.ClassJob.RowId;
            var abbr = me.ClassJob.ValueNullable?.Abbreviation.ExtractText() ?? "";
            names = new Dictionary<string, uint>();
            foreach (var row in Plugin.DataManager.GetExcelSheet<Action>())
            {
                if (!row.IsPlayerAction || row.IsPvP) continue;
                if (!ActionCatalog.CategoryAllows(row.ClassJobCategory.ValueNullable, abbr)) continue;
                var key = Normalize(row.Name.ExtractText());
                if (key.Length > 0 && !names.ContainsKey(key)) names[key] = row.RowId;
            }
            // Sage's Eukrasian heals can't sit on a hotbar, so the sheet doesn't list them as player actions.
            if (abbr == "SGE")
            {
                names["eukrasiandiagnosis"] = HealLayouts.EukrasianDiagnosis;
                names["eukrasianprognosis"] = names["eukrasianprognosisii"] = HealLayouts.EukrasianPrognosis;
            }
        }
        return names.TryGetValue(Normalize(text), out var found) ? found : null;
    }

    private static string Normalize(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
}
