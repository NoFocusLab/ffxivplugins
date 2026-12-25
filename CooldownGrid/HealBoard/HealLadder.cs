using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using CombatPilot.Engine.Healing;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using Newtonsoft.Json.Linq;
using LuminaStatus = Lumina.Excel.Sheets.Status;

namespace CooldownGrid.HealBoard;

/// <summary>
/// The smart left-click (the owner, Dec 21: "Smart ladder"): picks the heal for the member you clicked from
/// Combat Pilot's own heal kit and rules, so the board and Combat Pilot's healing agree. Combat Pilot's
/// planner file (HealModel.cs) is compiled in unchanged and its healer job files (WHM/SCH/AST/SGE) are
/// embedded, so a change there reaches this ladder at the next Cooldown Grid build.
///
/// The ladder, for the clicked member, entries in the kit's own order:
///   1. An off-GCD single/tank heal that's ready and whose line they're under (Combat Pilot's threshold,
///      slid down by HoTs on them), or whose heal fits what they're missing (the kit's fit rule).
///   2. Else a GCD single/tank heal that's ready and whose line they're under.
///   3. Else (you asked for a heal): the first ready GCD single heal in the kit's order, skipping a HoT or
///      barrier they already have.
///   4. Else the job's fixed left-click heal.
/// "Ready" is the game's own check on that member, so heals above your (synced) level, on cooldown or
/// without gauge drop out by themselves. Combat Pilot's party-wide rules (who to heal, AoE, raises,
/// "let the fight end") don't apply: you picked the member.
/// </summary>
public static unsafe class HealLadder
{
    private static readonly Dictionary<string, HealKitDef?> kits = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<uint, double> curePotency = new();
    private static int lastLevel = -1;
    private static readonly Regex CureRe = new(@"Cure Potency:\s*([\d,]+)", RegexOptions.Compiled);

    public readonly record struct Pick(uint ActionId, string Name, string Reason);

    /// <summary>Combat Pilot's heal kit for this job (WHM/CNJ share WHM's), or null.</summary>
    public static HealKitDef? Kit(string jobAbbr)
    {
        var file = jobAbbr.ToUpperInvariant() switch { "CNJ" => "WHM", var j => j };
        if (kits.TryGetValue(file, out var kit)) return kit;
        kit = null;
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using var stream = asm.GetManifestResourceStream($"CooldownGrid.Heals.{file}.json");
            if (stream != null)
            {
                using var reader = new StreamReader(stream);
                kit = JObject.Parse(reader.ReadToEnd())["heals"]?.ToObject<HealKitDef>();
                Plugin.Log.Information($"[HealBoard] Combat Pilot heal kit for {file}: {kit?.Entries.Count ?? 0} heals.");
            }
        }
        catch (Exception e)
        {
            Plugin.Log.Warning($"[HealBoard] Couldn't read Combat Pilot's heal kit for {file}: {e.Message}");
        }
        kits[file] = kit;
        return kit;
    }

    /// <summary>What a left-click on this member casts right now, and why.</summary>
    public static Pick Choose(BoardMember who, HealBoardJob layout, bool log)
    {
        var me = Plugin.ObjectTable.LocalPlayer;
        if (me != null && me.Level != lastLevel) { lastLevel = me.Level; curePotency.Clear(); }
        var abbr = me?.ClassJob.ValueNullable?.Abbreviation.ExtractText() ?? "";
        var kit = Kit(abbr);
        var fixedPick = new Pick(layout.LeftClick, HealCaster.Name(layout.LeftClick), "your fixed left-click heal");
        if (me == null || kit == null || who.MaxHp == 0 || who.Dead) return Log(fixedPick, who, log, kit == null ? "no Combat Pilot heal kit for this job" : null);

        var m = Member(who);
        var mine = Member(PartyView.All(PartyView.Read()).FirstOrDefault(x => x.IsMe) ?? who);
        var perPotency = HealPlanner.HpPerPotency(me.Level, me.MaxHp, HealGame.Stats(Plugin.DataManager, me.Level));
        var plan = HealGame.Planned(Plugin.PluginInterface);
        var ruledOut = new List<string>();
        var entries = kit.Entries.Where(e => e.Kind is "single" or "tank" && !e.PreOnly).ToList();

        bool Usable(HealEntry e, out uint id, bool release = false)
        {
            id = 0;
            if (e.Kind == "tank" && !who.IsTank) return false;
            if (HealCaster.Find(e.Action) is not { } found) { ruledOut.Add($"{e.Action}: not your job's"); return false; }
            id = found;
            if (!HealCaster.Unlocked(id)) { ruledOut.Add($"{e.Action}: above your level"); return false; }
            if (e.SkipIfStatus != null && Has(m, e.SkipIfStatus)) { ruledOut.Add($"{e.Action}: already on them"); return false; }
            if (e.TargetHas != null && !Has(m, e.TargetHas)) { ruledOut.Add($"{e.Action}: needs {e.TargetHas} on them"); return false; }
            if (e.NeedsStatus != null && !Has(mine, e.NeedsStatus)) { ruledOut.Add($"{e.Action}: needs {e.NeedsStatus} on you"); return false; }
            if (!release && HealGame.HeldFor(e.Action, kit, plan, HealCaster.Find, Gauge) is { } due) { ruledOut.Add($"{e.Action}: Mit Planner's plan needs it in {due:0}s"); return false; }
            if (!Ready(e, id, who)) { ruledOut.Add($"{e.Action}: not ready"); return false; }
            return true;
        }

        // 1. Off-GCD, 2. GCD: under the kit's line for that heal (or the fit rule for off-GCD heals).
        foreach (var gcd in new[] { false, true })
        {
            // About to die and no free off-GCD heal: one the plan holds, single-target saves only (Combat Pilot's rule).
            if (gcd && plan.Count > 0 && m.Frac < kit.Rules.Emergency)
                foreach (var e in entries.Where(e => e.Saves && !e.Gcd))
                    if (Usable(e, out var held, release: true) && m.Frac < HealPlanner.Threshold(m, e, false, kit))
                        return Log(new Pick(held, e.Action, $"{who.Name} at {m.Frac * 100:0}%, nothing else off the GCD: used although Mit Planner's plan needs it"), who, log, null, ruledOut);
            foreach (var e in entries.Where(e => e.Gcd == gcd))
            {
                if (!Usable(e, out var id)) continue;
                var line = HealPlanner.Threshold(m, e, gcd, kit);
                if (m.Frac < line)
                    return Log(new Pick(id, e.Action, $"{who.Name} at {m.Frac * 100:0}% (HP + shield), under {e.Action}'s line of {line * 100:0}%"), who, log, null, ruledOut);
                var fit = e.Fit ?? kit.Rules.Fit;
                if (!gcd && fit > 0 && m.Frac < kit.Rules.FitCeiling)
                {
                    var heal = CurePotency(id) * perPotency;
                    if (heal > 0 && m.MaxHp - m.Hp - m.Shield >= fit * heal)
                        return Log(new Pick(id, e.Action, $"{e.Action} fits what {who.Name} is missing"), who, log, null, ruledOut);
                }
                ruledOut.Add($"{e.Action}: {who.Name} above its line ({m.Frac * 100:0}% vs {line * 100:0}%)");
            }
        }

        // 3. You asked for a heal: the first ready GCD single heal.
        foreach (var e in entries.Where(e => e.Gcd && e.Kind == "single"))
            if (Usable(e, out var id))
                return Log(new Pick(id, e.Action, $"{who.Name} above every line; first ready GCD heal"), who, log, null, ruledOut);

        return Log(fixedPick, who, log, "nothing in the kit is ready", ruledOut);
    }

    private static Pick Log(Pick p, BoardMember who, bool log, string? note, List<string>? ruledOut = null)
    {
        if (log)
            Plugin.Log.Information($"[HealBoard] Smart click on {PartyView.Describe(who)}: {p.Name} ({p.Reason})" +
                                   (note != null ? $"; {note}" : "") +
                                   (ruledOut is { Count: > 0 } ? $". Ruled out: {string.Join("; ", ruledOut.Distinct())}" : "."));
        return p;
    }

    /// <summary>The game's check on that member; Eukrasian heals (Via Eukrasia): level plus Eukrasia ready.</summary>
    private static bool Ready(HealEntry e, uint id, BoardMember who)
    {
        var am = ActionManager.Instance();
        if (am == null) return false;
        if (e.Via != null)
            return HealCaster.Find(e.Via) is { } via && Ready(am, via, 0xE000_0000);
        var target = HealCaster.CanTargetParty(id) && who.ObjectId != 0 ? who.ObjectId : 0xE000_0000;
        return Ready(am, am->GetAdjustedActionId(id), target);
    }

    /// <summary>
    /// Combat Pilot's rule (HealReady): your own cast or a rolling GCD doesn't rule a heal out, it's when you pick the
    /// next one. Until 0.11.1 both did, and a click in combat mostly fell through to the fixed left-click heal.
    /// </summary>
    private static bool Ready(ActionManager* am, uint id, ulong target)
    {
        var own = 0.0;
        var onGcd = HealCaster.OnGcd(id);
        if (onGcd && am->GetRecastGroup((int)ActionType.Action, id) is var g and >= 0 and not 57)
        {
            var d = am->GetRecastGroupDetail(g);
            if (d != null && d->IsActive) own = Math.Max(0, d->Total - d->Elapsed);
        }
        return HealReady.Check(onGcd, own, recast => ActionManager.Instance()->GetActionStatus(ActionType.Action, id, target, recast, false));
    }

    /// <summary>Healing gauges (Addersgall, Lily, Aetherflow), for the ones Mit Planner's plan needs.</summary>
    private static double Gauge(string name)
    {
        try
        {
            return name switch
            {
                "Addersgall" => Plugin.JobGauges.Get<Dalamud.Game.ClientState.JobGauge.Types.SGEGauge>().Addersgall,
                "Lily" => Plugin.JobGauges.Get<Dalamud.Game.ClientState.JobGauge.Types.WHMGauge>().Lily,
                "Aetherflow" => Plugin.JobGauges.Get<Dalamud.Game.ClientState.JobGauge.Types.SCHGauge>().Aetherflow,
                _ => 99,
            };
        }
        catch (Exception) { return 99; }
    }

    /// <summary>The board's member in Combat Pilot's shape (statuses by name, as Combat Pilot reads them).</summary>
    private static HealMember Member(BoardMember b)
    {
        var m = new HealMember
        {
            Key = b.ObjectId.ToString("X"),
            ObjectId = b.ObjectId,
            Job = b.Job,
            Role = b.IsTank ? HealRole.Tank : (b.Chara?.ClassJob.ValueNullable?.Role ?? 2) == 4 ? HealRole.Healer : HealRole.Dps,
            IsMe = b.IsMe,
            Hp = b.Hp,
            MaxHp = b.MaxHp,
            Shield = b.MaxHp * b.ShieldPercent / 100.0,
            Dead = b.Dead,
        };
        if (b.Chara != null)
        {
            var sheet = Plugin.DataManager.GetExcelSheet<LuminaStatus>();
            foreach (var st in b.Chara.StatusList)
                if (st.StatusId != 0 && sheet.GetRowOrDefault(st.StatusId) is { } row)
                    m.Statuses[row.Name.ExtractText()] = st.RemainingTime;
        }
        return m;
    }

    private static bool Has(HealMember m, string list) => list.Split('|').Any(m.Has);

    /// <summary>The tooltip's direct "Cure Potency" at your level (as Combat Pilot reads it), 0 if none.</summary>
    public static double CurePotency(uint actionId)
    {
        if (curePotency.TryGetValue(actionId, out var p)) return p;
        p = 0;
        try
        {
            if (Plugin.DataManager.GetExcelSheet<ActionTransient>().GetRowOrDefault(actionId)?.Description is { } desc)
            {
                string text;
                try { text = Plugin.SeStringEvaluator.Evaluate(desc).ExtractText(); }
                catch { text = desc.ExtractText(); }
                var match = CureRe.Match(text);
                if (match.Success)
                {
                    var before = text[..match.Index];
                    if (before.Contains("Restores", StringComparison.OrdinalIgnoreCase) && !before.Contains("Regen", StringComparison.Ordinal))
                        p = double.Parse(match.Groups[1].Value.Replace(",", ""));
                }
            }
        }
        catch { /* no tooltip: the fit rule just doesn't apply */ }
        curePotency[actionId] = p;
        return p;
    }
}
