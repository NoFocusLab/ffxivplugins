using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Dalamud.Game.ClientState.JobGauge.Enums;
using Dalamud.Game.ClientState.JobGauge.Types;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using Action = Lumina.Excel.Sheets.Action;

namespace CombatPilot.Jobs;

public sealed partial class JobBinding
{
    private static readonly string[] RaiseNames = { "Raise", "Resurrection", "Ascend", "Egeiro", "Verraise" };

    private const int GcdGroup = 58; // CooldownGroup column value of weaponskills/spells

    public JobBinding(JobDef def, string abbreviation, int level)
    {
        Def = def = def.At(level);
        Abbreviation = abbreviation;
        Level = level;
        var sheet = Plugin.DataManager.GetExcelSheet<Action>();
        var transient = Plugin.DataManager.GetExcelSheet<ActionTransient>();

        // Every non-PvP action any of this file's jobs can use, by name.
        var byName = new Dictionary<string, Action>();
        foreach (var row in sheet)
        {
            if (row.IsPvP || row.ClassJobLevel == 0) continue;
            if (!def.ClassJobs.Any(j => CategoryAllows(row.ClassJobCategory.ValueNullable, j) || OwnAction(row, j))) continue;
            var n = row.Name.ExtractText();
            if (n.Length == 0) continue;
            // Prefer the hotbar version when a name exists twice.
            if (!byName.TryGetValue(n, out var have) || (!have.IsPlayerAction && row.IsPlayerAction)) byName[n] = row;
        }

        foreach (var a in def.Actions)
        {
            if (!byName.TryGetValue(a.Name, out var row)) { Unresolved.Add(a.Name); continue; }
            if (row.ClassJobLevel > level) continue;
            // Replaced by a trait at this level (Berserk -> Inner Release).
            if (a.UpgradedTo != null && byName.TryGetValue(a.UpgradedTo, out var up) && up.ClassJobLevel <= level) continue;
            var press = a.Press != null && byName.TryGetValue(a.Press, out var p) ? p : row;
            var bound = new BoundAction
            {
                Def = a,
                Id = row.RowId,
                PressId = press.RowId,
                Level = row.ClassJobLevel,
                // A sequence (ninjutsu, Ten Chi Jin) takes the GCD slot whatever its last button is.
                IsGcd = row.CooldownGroup == GcdGroup || row.AdditionalCooldownGroup == GcdGroup || a.Sequence != null,
                // Ninjutsu are limited by mudra charges (UsesCharge), not a recast of their own.
                CooldownGroup = row.CooldownGroup == GcdGroup || a.UsesCharge != null ? -1 : row.CooldownGroup,
                Icon = row.Icon,
                CanTargetParty = row.CanTargetParty,
                TargetsEnemy = row.CanTargetHostile,
                Potency = a.Potency * a.PetMult,
                ComboPotency = a.ComboPotency,
                Recast = row.CooldownGroup == GcdGroup ? row.Recast100ms / 10.0 : 0,
            };
            foreach (var also in a.PressAlso)
                if (byName.TryGetValue(also, out var alsoRow)) bound.PressAlsoIds.Add(alsoRow.RowId);
            var tip = TooltipAtLevel(transient.GetRowOrDefault(row.RowId)?.Description);
            // [Assumption] Action sheet: PrimaryCostType 3 = MP, value in hundreds.
            bound.MpCost = a.MpCost ?? (row.PrimaryCostType == 3 ? row.PrimaryCostValue * 100 : 0);
            ReadTooltip(bound, tip);
            ReadCure(bound, tip);
            ReadPositional(bound, tip);
            if (a.Hits > 1) bound.Potency *= a.Hits; // Dream Within a Dream: three hits at the tooltip's potency
            if (level < 100) ApplyLevel(bound, level);
            ReadShape(bound, row, a, tip);
            Actions.Add(bound);
            ByName[a.Name] = bound;
        }

        AliasUpgrades();

        if (byName.TryGetValue("Vercure", out var cure) && cure.ClassJobLevel <= level) VercureId = cure.RowId;

        // The job's raise, if it has one at this level (for the MP reserve).
        foreach (var n in RaiseNames)
            if (byName.TryGetValue(n, out var raise) && raise.ClassJobLevel <= level && raise.PrimaryCostType == 3)
            {
                RaiseName = n;
                RaiseMpCost = raise.PrimaryCostValue * 100;
                RaiseId = raise.RowId;
                break;
            }
    }

    /// <summary>
    /// Below 100: the trait table's potency at your level (LevelPotency), unless the tooltip already
    /// came back at your level (a number different from the job file's level-100 one means Dalamud's
    /// evaluator resolved the tooltip's level checks, and the game's own number wins). Damage over
    /// time always comes from the table (tooltips aren't read for it). Disagreements go to the log.
    /// </summary>
    private static void ApplyLevel(BoundAction b, int level)
    {
        // (Also not when it equals the table's top value: a job file a patch behind would look "resolved".)
        var top = b.Def.PotencyAt.Count > 0 ? b.Def.PotencyAt[b.Def.PotencyAt.Keys.Max()] : b.Def.Potency;
        var tooltipAtLevel = b.PotencySource == "game" && b.TooltipPotency is { } tp && Math.Abs(tp - b.Def.Potency) > 0.01 && Math.Abs(tp - top) > 0.01;
        var (pot, combo, src) = (b.Potency, b.ComboPotency, b.PotencySource);
        LevelPotency.Apply(b, level);
        if (!tooltipAtLevel) return;
        if (b.PotencySource == "trait" && Math.Abs(b.Potency - pot) > 0.01)
            Plugin.Log.Debug($"[Pilot] level {level} {b.Name}: tooltip {pot}, trait table {b.Potency}: using the tooltip");
        (b.Potency, b.ComboPotency, b.PotencySource) = (pot, combo, src);
        b.LevelScaled = true;
    }

    private static readonly Regex PosSideRe = new(@"from a target's (rear|flank)|\b(Rear|Flank) (?:Combo |Enhanced )*Potency", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PosPlainRe = new(@"potency of ([\d,]+)\.?\s*([\d,]+) when executed from a target's (?:rear|flank)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// The positional as the game's tooltip gives it ("400 when executed from a target's flank"): the
    /// game is the authority (the owner, Dec 2026), not RSR and not the job file. A job file that disagrees
    /// (a patch moved it) is corrected for this session and the difference logged; the simulator's
    /// check holds the job files to the same data offline.
    /// </summary>
    private static void ReadPositional(BoundAction b, string? tip)
    {
        if (string.IsNullOrEmpty(tip) || PosSideRe.Match(tip) is not { Success: true } m) return;
        var side = (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).ToLowerInvariant();
        var bonus = PosPlainRe.Match(tip) is { Success: true } p ? Num(p.Groups[2].Value) - Num(p.Groups[1].Value) : b.Def.PositionalBonus;
        if (b.Def.Positional == side && (bonus <= 0 || Math.Abs(bonus - b.Def.PositionalBonus) < 0.01)) return;
        Plugin.Log.Warning($"[Pilot] {b.Name}: tooltip says {side} +{bonus}, job file {b.Def.Positional ?? "none"} +{b.Def.PositionalBonus}: using the tooltip");
        b.Def.Positional = side;
        if (bonus > 0) b.Def.PositionalBonus = bonus;
    }

    private static readonly Regex PotencyRe = new(@"(?<!Cure )[Pp]otency of ([\d,]+)", RegexOptions.Compiled);
    private static readonly Regex ComboRe = new(@"Combo Potency: ([\d,]+)", RegexOptions.Compiled);

    /// <summary>
    /// [Assumption] English tooltips read "potency of N" and "Combo Potency: N". Used only when the
    /// text gives exactly one value (level-dependent tooltips can carry several); otherwise the job
    /// file's number stands. Either way the tooltip value is kept for the patch-day check.
    /// </summary>
    private static void ReadTooltip(BoundAction a, string? text)
    {
        if (string.IsNullOrEmpty(text) || a.Def.Potency <= 0) return;
        var values = PotencyRe.Matches(text).Select(m => Num(m.Groups[1].Value)).Distinct().ToList();
        if (values.Count != 1) return;
        a.TooltipPotency = values[0];
        if (a.Def.KeepPotency) return;
        a.Potency = values[0] * a.Def.PetMult;
        a.PotencySource = "game";
        var combos = ComboRe.Matches(text).Select(m => Num(m.Groups[1].Value)).Distinct().ToList();
        if (combos.Count == 1 && a.Def.ComboPotency > 0) a.ComboPotency = combos[0];
    }

    /// <summary>
    /// The tooltip as the game would show it to you now: its level conditions evaluated, so the
    /// potencies are the ones at your (synced) level. [Assumption] Dalamud's string evaluator
    /// resolves the player-level checks in tooltips; if it can't, the raw text is used (and a
    /// tooltip with several values falls back to the job file).
    /// </summary>
    private static string? TooltipAtLevel(Lumina.Text.ReadOnly.ReadOnlySeString? desc)
    {
        if (desc is not { } d) return null;
        try { return Plugin.SeStringEvaluator.Evaluate(d).ExtractText(); }
        catch (Exception) { return d.ExtractText(); }
    }

    private static readonly Regex CureRe = new(@"Cure Potency:\s*([\d,]+)", RegexOptions.Compiled);

    /// <summary>
    /// [Assumption] English tooltips: the first "Cure Potency: N" after "Restores" is the direct heal (a regen's
    /// or a barrier's own numbers don't count). Used only for the heal planner's size estimate.
    /// </summary>
    private static void ReadCure(BoundAction a, string? text)
    {
        if (CureIn(text) is > 0 and var cure) a.CurePotency = cure;
    }

    private static double CureIn(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var m = CureRe.Match(text);
        if (!m.Success) return 0;
        var before = text[..m.Index];
        if (!before.Contains("Restores", StringComparison.OrdinalIgnoreCase) || before.Contains("Regen", StringComparison.Ordinal)) return 0;
        return Num(m.Groups[1].Value);
    }

    private static readonly Dictionary<(uint, int), double> cures = new();
    /// <summary>Any action's direct cure potency (another healer's cast), from its tooltip at your level; 0: not a heal.</summary>
    public static double CureOf(uint id, int level)
    {
        if (cures.TryGetValue((id, level), out var c)) return c;
        return cures[(id, level)] = CureIn(TooltipAtLevel(Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.ActionTransient>().GetRowOrDefault(id)?.Description));
    }

    private static readonly Regex FalloffRe = new(@"(\d+)% less for all remaining enemies", RegexOptions.Compiled);

    /// <summary>
    /// The action's area from game data. [Assumption] CastType 1 = single target, 2/5 = circle
    /// (around you when the action has no range, else around the target), 3/13 = cone, 4/12 = line
    /// (XAxisModifier = width). Job file fields override (shape, radius, angle, width, falloff).
    /// </summary>
    private static void ReadShape(BoundAction b, Action row, ActionDef a, string? tip)
    {
        b.Radius = row.EffectRange;
        b.Width = row.XAxisModifier;
        b.Shape = row.CastType switch
        {
            2 or 5 => row.Range == 0 ? Shape.CircleSelf : Shape.CircleTarget,
            3 or 13 => Shape.Cone,
            4 or 12 => Shape.Line,
            _ => Shape.Single,
        };
        if (row.EffectRange == 0 && b.Shape != Shape.Single) b.Shape = Shape.Single;
        if (a.Aoe != null)
            b.Shape = a.Aoe switch { "self" => Shape.CircleSelf, "target" => Shape.CircleTarget, "cone" => Shape.Cone, "line" => Shape.Line, _ => Shape.Single };
        if (a.Radius > 0) b.Radius = a.Radius;
        if (a.Width > 0) b.Width = a.Width;
        if (a.Angle > 0) b.Angle = a.Angle;
        b.Falloff = a.Falloff;
        if (tip != null && FalloffRe.Match(tip) is { Success: true } m && double.TryParse(m.Groups[1].Value, out var pct)) b.Falloff = pct / 100;
    }

    private static double Num(string s) => double.TryParse(s.Replace(",", ""), out var v) ? v : 0;

    private static readonly Dictionary<string, PropertyInfo?> CategoryProps = new();

    private static readonly Dictionary<string, uint> JobIds = new();

    /// <summary>
    /// The action belongs to the job itself (its ClassJob column). The fallback for jobs newer than the
    /// ClassJobCategory schema: Lumina has no BST column yet (its columns end VPR, PCT, Unknown0...), so
    /// without this no Beastmaster action was bound and Combat Pilot held every press.
    /// </summary>
    private static bool OwnAction(Action row, string abbreviation)
    {
        if (!JobIds.TryGetValue(abbreviation, out var id))
        {
            id = Plugin.DataManager.GetExcelSheet<ClassJob>()
                .FirstOrDefault(c => c.Abbreviation.ExtractText() == abbreviation).RowId;
            JobIds[abbreviation] = id;
        }
        return id != 0 && row.ClassJob.RowId == id;
    }

    /// <summary>ClassJobCategory has one bool column per job abbreviation (WAR, MRD, ...).</summary>
    private static bool CategoryAllows(ClassJobCategory? category, string abbreviation)
    {
        if (category == null) return false;
        if (!CategoryProps.TryGetValue(abbreviation, out var prop))
        {
            prop = typeof(ClassJobCategory).GetProperty(abbreviation, BindingFlags.Public | BindingFlags.Instance);
            CategoryProps[abbreviation] = prop;
        }
        return prop?.GetValue(category.Value) is true;
    }

    public const string PotionName = "Potion";
    public const string MedicatedName = "Medicated";
    /// <summary>Recast group key used for the potion (items have no action recast group).</summary>
    public const int PotionGroup = 100_000;

    /// <summary>Add (or replace) the potion as an oGCD the planner can place. 0 removes it.</summary>
    public void SetPotion(uint itemIdWithHq, string itemName)
    {
        Actions.RemoveAll(a => a.IsItem);
        ByName.Remove(PotionName);
        if (itemIdWithHq == 0) return;
        // [Estimate] a current-tier strength potion is worth about +6% damage for 30 s.
        Def.Statuses.TryAdd(MedicatedName, new StatusDef { DamageMult = 1.06 });
        var def = new ActionDef
        {
            Name = PotionName,
            Grants = new() { new Grant { Status = MedicatedName, Duration = 30 } },
        };
        var bound = new BoundAction
        {
            Def = def, Id = itemIdWithHq, PressId = itemIdWithHq, Level = 1, IsGcd = false,
            CooldownGroup = PotionGroup, IsItem = true, PotencySource = itemName,
        };
        Actions.Add(bound);
        ByName[PotionName] = bound;
    }

    private readonly Dictionary<uint, string?> comboAliases = new();

    /// <summary>
    /// The game sometimes reports the combo as the base action (Machinist: Split Shot, #2866, after Heated
    /// Split Shot). Name it by the bound action whose combo step names that id in the game data.
    /// </summary>
    public string? ComboAlias(uint id)
    {
        if (comboAliases.TryGetValue(id, out var known)) return known;
        string? name = null;
        var sheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>();
        foreach (var a in Actions)
        {
            if (a.Def.ComboFrom == null) continue;
            var row = sheet.GetRowOrDefault(a.Id);
            if (row?.ActionCombo.RowId == id) { name = a.Def.ComboFrom.Split('|')[0]; break; }
        }
        comboAliases[id] = name;
        return name;
    }

    /// <summary>Sequence step meaning "the dance step the gauge asks for" (Dancer's Standard/Technical Step).</summary>
    public const string DanceStep = "Dance Step";

    /// <summary>The action id of Dancer's next dance step, 0 when not dancing or all steps are done.</summary>
    public uint NextDanceStep()
    {
        try
        {
            var g = Plugin.JobGauges.Get<DNCGauge>();
            return g.IsDancing ? g.NextStep : 0;
        }
        catch (Exception) { return 0; }
    }

    /// <summary>Dancer: steps already danced in the current dance.</summary>
    public int DanceStepsDone()
    {
        try { return Plugin.JobGauges.Get<DNCGauge>().CompletedSteps; }
        catch (Exception) { return 0; }
    }

    /// <summary>Dancer: a Standard or Technical Step under way (steps still to do or the finish).</summary>
    public bool IsDancing()
    {
        if (Def.Job != "DNC") return false;
        try { return Plugin.JobGauges.Get<DNCGauge>().IsDancing; }
        catch (Exception) { return false; }
    }

    /// <summary>The job's gauge value now (one small reader per job: gauges are job-specific).</summary>
    public int ReadGauge()
    {
        try
        {
            return Def.Job switch
            {
                "WAR" => Plugin.JobGauges.Get<WARGauge>().BeastGauge,
                "DRG" => Plugin.JobGauges.Get<DRGGauge>().FirstmindsFocusCount,
                "NIN" => Plugin.JobGauges.Get<NINGauge>().Ninki,
                "SMN" => Plugin.JobGauges.Get<SMNGauge>().AetherflowStacks,
                "DRK" => Plugin.JobGauges.Get<DRKGauge>().Blood,
                "GNB" => Plugin.JobGauges.Get<GNBGauge>().Ammo,
                // Reaper's planned gauge is Shroud (Enshroud's cost); Soul is kept as stacks (AddGaugeStatuses).
                "RPR" => Plugin.JobGauges.Get<RPRGauge>().Shroud,
                // Monk's chakra in tenths, so a weaponskill's average chance to open one can be planned (MNK.json).
                "MNK" => Plugin.JobGauges.Get<MNKGauge>().Chakra * 10,
                "SAM" => Plugin.JobGauges.Get<SAMGauge>().Kenki,
                "VPR" => Plugin.JobGauges.Get<VPRGauge>().SerpentOffering,
                "BRD" => Plugin.JobGauges.Get<BRDGauge>().SoulVoice,
                "MCH" => Plugin.JobGauges.Get<MCHGauge>().Heat,
                "DNC" => Plugin.JobGauges.Get<DNCGauge>().Esprit,
                "BLM" => Plugin.JobGauges.Get<BLMGauge>().AstralSoulStacks,
                "PCT" => Plugin.JobGauges.Get<PCTGauge>().PalleteGauge,
                "BST" => BeastmasterTp(),
                _ => 0,
            };
        }
        catch (Exception) { return 0; }
    }

    /// <summary>
    /// Effects the game keeps on the job gauge rather than as a status. [Assumption] Dragoon's Life
    /// of the Dragon may show only on the gauge; if it's also a status, the status wins.
    /// </summary>
    public void AddGaugeStatuses(Dictionary<string, (double Left, int Stacks)> statuses)
    {
        try
        {
            if (Def.Job == "DRG")
            {
                var g = Plugin.JobGauges.Get<DRGGauge>();
                if (g.IsLOTDActive && !statuses.ContainsKey("Life of the Dragon"))
                    statuses["Life of the Dragon"] = (g.LOTDTimer / 1000.0, 1);
            }
            else if (Def.Job == "NIN")
            {
                // Kazematoi is a second gauge (0-5), handled as stacks of a status.
                var k = Plugin.JobGauges.Get<NINGauge>().Kazematoi;
                if (k > 0) statuses["Kazematoi"] = (999, k);
            }
            else if (Def.Job == "SMN") AddSummonerGauge(statuses);
            else if (Def.Job == "BST") AddBeastmasterGauge(statuses);
            else if (Def.Job == "WHM")
            {
                var g = Plugin.JobGauges.Get<WHMGauge>();
                if (g.Lily > 0) statuses["Lily"] = (999, g.Lily);
                // Next lily: the gauge counts up to 20 s (only in combat).
                statuses["Lily Timer"] = (Math.Max(0.1, 20 - g.LilyTimer / 1000.0), 1);
                if (g.BloodLily > 0) statuses["Blood Lily"] = (999, g.BloodLily);
            }
            else if (Def.Job == "SGE")
            {
                var sg = Plugin.JobGauges.Get<SGEGauge>();
                var a = sg.Addersgall;
                if (a > 0) statuses["Addersgall"] = (999, a);
                statuses["Addersgall Timer"] = (Math.Max(0.1, 20 - sg.AddersgallTimer / 1000.0), 1);
            }
            else if (Def.Job == "SCH")
            {
                var a = Plugin.JobGauges.Get<SCHGauge>().Aetherflow;
                if (a > 0) statuses["Aetherflow"] = (999, a);
            }
            else if (Def.Job == "DRK")
            {
                // Darkside lives on the gauge in Dawntrail. [Assumption] timer in milliseconds, like Dragoon's.
                var drk = Plugin.JobGauges.Get<DRKGauge>();
                var left = drk.DarksideTimeRemaining / 1000.0;
                if (left > 0) statuses["Darkside"] = (left, 1);
                // TBN broken: the next Edge/Flood spends this rather than MP.
                if (drk.HasDarkArts) statuses["Dark Arts"] = (999, 1);
            }
            else if (Def.Job == "MNK")
            {
                var g = Plugin.JobGauges.Get<MNKGauge>();
                var beast = new[] { g.BeastChakra1, g.BeastChakra2, g.BeastChakra3 };
                var opo = beast.Count(b => b == BeastChakra.OpoOpo);
                var raptor = beast.Count(b => b == BeastChakra.Raptor);
                var coeurl = beast.Count(b => b == BeastChakra.Coeurl);
                if (opo > 0) statuses["Opo Chakra"] = (999, opo);
                if (raptor > 0) statuses["Raptor Chakra"] = (999, raptor);
                if (coeurl > 0) statuses["Coeurl Chakra"] = (999, coeurl);
                if (opo + raptor + coeurl > 0) statuses["Beast Chakra"] = (999, opo + raptor + coeurl);
                if (g.Nadi.HasFlag(Nadi.Lunar)) statuses["Lunar Nadi"] = (999, 1);
                if (g.Nadi.HasFlag(Nadi.Solar)) statuses["Solar Nadi"] = (999, 1);
                if (g.OpoOpoFury > 0) statuses["Opo-opo's Fury"] = (999, g.OpoOpoFury);
                if (g.RaptorFury > 0) statuses["Raptor's Fury"] = (999, g.RaptorFury);
                if (g.CoeurlFury > 0) statuses["Coeurl's Fury"] = (999, g.CoeurlFury);
            }
            else if (Def.Job == "SAM")
            {
                var g = Plugin.JobGauges.Get<SAMGauge>();
                if (g.HasSetsu) statuses["Setsu"] = (999, 1);
                if (g.HasGetsu) statuses["Getsu"] = (999, 1);
                if (g.HasKa) statuses["Ka"] = (999, 1);
                if (g.MeditationStacks > 0) statuses["Meditation"] = (999, g.MeditationStacks);
            }
            else if (Def.Job == "VPR")
            {
                var g = Plugin.JobGauges.Get<VPRGauge>();
                if (g.RattlingCoilStacks > 0) statuses["Rattling Coil"] = (999, g.RattlingCoilStacks);
                if (g.AnguineTribute > 0) statuses["Anguine Tribute"] = (30, g.AnguineTribute);
                // [Assumption] DreadCombo after Vicewinder: 1 = both coils to come, 2 = Hunter's Coil used
                // (Swiftskin's to come), 3 = Swiftskin's Coil used (Hunter's to come).
                var dread = (int)g.DreadCombo;
                if (dread is 1 or 3) statuses["Hunter's Coil Ready"] = (30, 1);
                if (dread is 1 or 2) statuses["Swiftskin's Coil Ready"] = (30, 1);
            }
            else if (Def.Job == "BRD")
            {
                // Songs live on the gauge; Repertoire and Coda too.
                var g = Plugin.JobGauges.Get<BRDGauge>();
                var left = g.SongTimer / 1000.0;
                // By name: the enum's member names differ between Dalamud versions.
                var sn = g.Song.ToString();
                var song = sn.Contains("Wanderer") ? "the Wanderer's Minuet" : sn.Contains("Mage") ? "Mage's Ballad" : sn.Contains("Army") ? "Army's Paeon" : null;
                if (song != null && left > 0) statuses[song] = (left, 1);
                if (g.Repertoire > 0) statuses["Repertoire"] = (999, g.Repertoire);
                var coda = g.Coda.Count(c => c.ToString() != "None");
                if (coda > 0) statuses["Coda"] = (999, coda);
            }
            else if (Def.Job == "MCH")
            {
                var g = Plugin.JobGauges.Get<MCHGauge>();
                if (g.Battery >= 10) statuses["Battery"] = (999, g.Battery / 10);
                // [Assumption] Overheated lasts 10 s for 5 Blazing Shots: stacks left ~ one per 2 s.
                if (g.IsRobotActive) statuses["Queen Active"] = (Math.Max(1, g.SummonTimeRemaining / 1000.0), 1);
                if (g.IsOverheated) statuses["Overheated"] = (Math.Max(1, g.OverheatTimeRemaining / 1000.0), Math.Clamp(g.OverheatTimeRemaining / 2000 + 1, 1, 5));
            }
            else if (Def.Job == "DNC")
            {
                var g = Plugin.JobGauges.Get<DNCGauge>();
                if (g.Feathers > 0) statuses["Fourfold Feather"] = (999, g.Feathers);
            }
            else if (Def.Job == "BLM")
            {
                var g = Plugin.JobGauges.Get<BLMGauge>();
                if (g.InAstralFire) statuses["Astral Fire"] = (999, g.AstralFireStacks);
                if (g.InUmbralIce) statuses["Umbral Ice"] = (999, g.UmbralIceStacks);
                if (g.UmbralHearts > 0) statuses["Umbral Hearts"] = (999, g.UmbralHearts);
                if (g.PolyglotStacks > 0) statuses["Polyglot"] = (999, g.PolyglotStacks);
                if (g.IsParadoxActive) statuses["Paradox Ready"] = (999, 1);
                // Next Polyglot (Enochian): counts down from 30 s while in Astral Fire or Umbral Ice.
                if ((g.InAstralFire || g.InUmbralIce) && g.EnochianTimer > 0) statuses["Polyglot Timer"] = (g.EnochianTimer / 1000.0, 1);
            }
            else if (Def.Job == "RDM")
            {
                var g = Plugin.JobGauges.Get<RDMGauge>();
                if (g.BlackMana > 0) statuses["Black Mana"] = (999, g.BlackMana);
                if (g.WhiteMana > 0) statuses["White Mana"] = (999, g.WhiteMana);
                if (g.ManaStacks > 0) statuses["Mana Stack"] = (999, g.ManaStacks);
            }
            else if (Def.Job == "PCT")
            {
                var g = Plugin.JobGauges.Get<PCTGauge>();
                if (g.Paint > 0) statuses["White Paint"] = (999, g.Paint);
                if (g.CreatureMotifDrawn) statuses["Creature Canvas"] = (999, 1);
                if (g.WeaponMotifDrawn) statuses["Weapon Canvas"] = (999, 1);
                if (g.LandscapeMotifDrawn) statuses["Landscape Canvas"] = (999, 1);
                if (g.MooglePortraitReady || g.MadeenPortraitReady) statuses["Portrait"] = (999, 2);
            }
            else if (Def.Job == "RPR")
            {
                // Soul (0-100) as stacks of 10; Lemure and Void Shroud while Enshrouded.
                var g = Plugin.JobGauges.Get<RPRGauge>();
                if (g.Soul >= 10) statuses["Soul"] = (999, g.Soul / 10);
                if (g.LemureShroud > 0) statuses["Lemure Shroud"] = (Math.Max(1, g.EnshroudedTimeRemaining / 1000.0), g.LemureShroud);
                if (g.VoidShroud > 0) statuses["Void Shroud"] = (Math.Max(1, g.EnshroudedTimeRemaining / 1000.0), g.VoidShroud);
            }
        }
        catch (Exception) { }
    }
}

public sealed partial class JobBinding
{
    /// <summary>
    /// Summoner keeps its phases on the gauge and on its buttons, not as statuses. Mapped to the
    /// statuses SMN.json plans with:
    /// - which demi is out: what Ruin III's button shows (Umbral/Astral Impulse, Fountain of Fire), for the summon timer;
    /// - which demi is next: the gauge's flags (Solar Bahamut bit 8, Phoenix bit 4, as BossMod reads them);
    /// - arcanums: the gauge's ready flags, good until the next demi is ready (the simulator's 60 s);
    /// - attunement: type, count and timer.
    /// [Assumption] the summon and attunement timers are in milliseconds, like Dragoon's.
    /// </summary>
    private static uint crucibleTerritory, checkedTerritory;

    /// <summary>
    /// In a Crucible of the Unbroken board (the territory's place name says Unbroken): the familiar is the
    /// tank there and keeps its HP between fights, so Parting Blow (which sends it away) is off (BST.json).
    /// </summary>
    private static bool InCrucible()
    {
        var t = Plugin.ClientState.TerritoryType;
        if (t != checkedTerritory)
        {
            checkedTerritory = t;
            var name = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().GetRowOrDefault(t)?.PlaceName.ValueNullable?.Name.ExtractText() ?? "";
            // The Master's Boards' place names don't say Unbroken ("First Master's Board"): 2026-12-17 Parting
            // Blow sent every familiar off there seconds after its summon (Combat Recorder). Territories 1339-1343
            // are the five boards, and the names are a fallback for any later one.
            crucibleTerritory = t is >= 1339 and <= 1343
                                || name.Contains("Unbroken", System.StringComparison.OrdinalIgnoreCase)
                                || name.Contains("Master's Board", System.StringComparison.OrdinalIgnoreCase)
                                || name.Contains("Crucible", System.StringComparison.OrdinalIgnoreCase) ? t : 0;
        }
        return crucibleTerritory != 0 && crucibleTerritory == t;
    }

    /// <summary>Beastmaster's TP (0-250). Dalamud has no wrapper yet: FFXIVClientStructs' BeastmasterGauge.</summary>
    private static unsafe int BeastmasterTp()
    {
        var m = FFXIVClientStructs.FFXIV.Client.Game.JobGaugeManager.Instance();
        return m == null ? 0 : m->Beastmaster.TPGauge;
    }

    /// <summary>
    /// Beastmaster: familiar TP and the Instinct stacks as stacks, whether a familiar is out (your pet in
    /// the object table, or the gauge's active Battlehorn), and the familiar's TP timer while it's out
    /// ([Estimate] +8 every 3 s, BST.json). Instinct stacks are bitfields (Natural bits 0-1, Mastered 2-3),
    /// read from the raw byte so it doesn't depend on generated properties.
    /// </summary>
    private unsafe void AddBeastmasterGauge(Dictionary<string, (double Left, int Stacks)> statuses)
    {
        var m = FFXIVClientStructs.FFXIV.Client.Game.JobGaugeManager.Instance();
        if (m == null) return;
        var g = m->Beastmaster;
        if (g.PetTPGauge > 0) statuses["Familiar TP"] = (999, g.PetTPGauge);
        var natural = g.InstinctState & 0x3;
        var mastered = (g.InstinctState >> 2) & 0x3;
        if (natural > 0) statuses["Natural Instinct"] = (999, natural);
        if (mastered > 0) statuses["Mastered Instinct"] = (999, mastered);
        var me = Plugin.ObjectTable.LocalPlayer;
        var petOut = g.ActiveBattlehorn != 0;
        if (!petOut && me != null)
            foreach (var o in Plugin.ObjectTable)
                if (o is Dalamud.Game.ClientState.Objects.Types.IBattleNpc n && n.OwnerId == me.EntityId &&
                    n.BattleNpcKind == Dalamud.Game.ClientState.Objects.Enums.BattleNpcSubKind.Pet) { petOut = true; break; }
        if (InCrucible()) statuses["In Crucible"] = (999, 1);
        if (petOut)
        {
            statuses["Familiar Out"] = (999, 1);
            statuses["Familiar TP Timer"] = (1.5, 1);
            // The familiar's class decides which kinship Borrow gives (BST.json's Borrow grants by it).
            var slot = g.ActiveBattlehorn - 1;
            var pets = FFXIVClientStructs.FFXIV.Client.Game.ActionManager.Instance()->BeastmasterPets;
            if (slot >= 0 && slot < pets.Length && KinOf(pets[slot]) is { } kin) statuses[$"Familiar {kin}"] = (999, 1);
        }
    }

    /// <summary>
    /// Each Master's Bestiary beast's class (FFXIV Wiki, Master's Bestiary, Dec 2026): Borrow gives that class's
    /// kinship and Beast Mode turns into its action (Wavekin: Quelling Wave, Soulkin: Soul Crush, ...).
    /// [Assumption] Puk (14) Scalekin from the wiki's class column (its Borrow wasn't shown).
    /// </summary>
    private static string? KinOf(byte pet) => pet switch
    {
        1 or 2 or 3 or 5 or 26 or 30 or 33 or 38 or 50 => "Beastkin",
        4 or 9 or 15 or 27 or 31 or 41 or 48 => "Wavekin",
        6 or 11 or 19 or 24 or 32 or 46 => "Cloudkin",
        7 or 18 or 23 or 29 or 47 => "Soulkin",
        8 or 10 or 16 or 28 or 37 or 44 => "Vilekin",
        12 or 20 or 22 or 36 or 39 or 49 => "Seedkin",
        14 or 21 or 25 or 34 or 35 or 42 or 43 => "Scalekin",
        13 or 17 or 40 or 45 => "Ashkin",
        _ => null,
    };

    private unsafe void AddSummonerGauge(Dictionary<string, (double Left, int Stacks)> statuses)
    {
        var g = Plugin.JobGauges.Get<SMNGauge>();
        var am = ActionManager.Instance();
        if (am == null) return;
        bool Shows(string pressName, string shown) =>
            ByName.TryGetValue(pressName, out var p) && ByName.TryGetValue(shown, out var s) && am->GetAdjustedActionId(p.PressId) == s.Id;

        var summon = g.SummonTimerRemaining / 1000.0;
        foreach (var (impulse, demi) in new[] { ("Umbral Impulse", "Solar Bahamut Summoned"), ("Astral Impulse", "Bahamut Summoned"), ("Fountain of Fire", "Phoenix Summoned") })
            if (summon > 0 && Shows("Ruin III", impulse))
            {
                // Below 70 Astral Impulse is Dreadwyrm Trance's (its own status, read as usual): no Bahamut, no pet hits.
                if (Level >= 70 || demi != "Bahamut Summoned") statuses[demi] = (summon, 20);
                statuses["Demi Summoned"] = (summon, 1);
            }
        // Next demi from the gauge's flags (BossMod's reading): 8 = Solar Bahamut next, 4 = Phoenix next, neither = Bahamut.
        var flags = (int)g.AetherFlags;
        if ((flags & 8) == 0) statuses["Lesser Next"] = (999, 1);
        if ((flags & 4) != 0) statuses["Phoenix Primed"] = (999, 1);

        var demiCd = am->GetRecastGroupDetail(9); // cooldown group 10 (demi summons), zero-based
        var untilDemi = demiCd != null && demiCd->IsActive ? Math.Max(3, demiCd->Total - demiCd->Elapsed) : 3;
        if (g.IsTitanReady) statuses["Titan's Arcanum"] = (untilDemi, 1);
        if (g.IsIfritReady) statuses["Ifrit's Arcanum"] = (untilDemi, 1);
        if (g.IsGarudaReady) statuses["Garuda's Arcanum"] = (untilDemi, 1);

        var count = g.AttunementCount;
        var left = g.AttunementTimerRemaining / 1000.0;
        if (count > 0 && left > 0)
        {
            var name = g.AttunementType switch
            {
                SummonAttunement.Titan => "Titan Attuned",
                SummonAttunement.Ifrit => "Ifrit Attuned",
                SummonAttunement.Garuda => "Garuda Attuned",
                _ => null,
            };
            if (name != null) statuses[name] = (left, count);
        }
    }
}

/// <summary>Status names by id (the engine works in names, so job files never carry ids).</summary>
public static class StatusNames
{
    private static readonly Dictionary<uint, string> cache = new();

    public static string Of(uint id)
    {
        if (cache.TryGetValue(id, out var n)) return n;
        n = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Status>().GetRowOrDefault(id)?.Name.ExtractText() ?? "";
        cache[id] = n;
        return n;
    }
}
