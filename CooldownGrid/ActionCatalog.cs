using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using Action = Lumina.Excel.Sheets.Action;

namespace CooldownGrid;

/// <summary>An ability the current job can use that has its own cooldown.</summary>
/// <param name="CanTargetAlly">The game lets this target a party member, so it can be sent (OT Sent Mits).</param>
public sealed record CatalogEntry(uint ActionId, string Name, uint Icon, int Level, float RecastSeconds, bool CanTargetAlly);

/// <summary>
/// Builds the list of cooldown abilities for a job straight from game data, so every combat job
/// works without hand-written lists. Rebuilt when your job or level changes.
/// </summary>
public static unsafe class ActionCatalog
{
    /// <summary>
    /// Limit Break isn't a cooldown action: it's GeneralAction row 3, the same button the hotbar
    /// uses (fires whatever LB level the gauge allows). Stored with a high bit so it can't collide
    /// with a real action ID. [Assumption] GeneralAction 3 = Limit Break.
    /// </summary>
    public const uint GeneralActionFlag = 0x8000_0000;
    public const uint LimitBreakGeneralAction = 3;
    public const uint LimitBreakId = GeneralActionFlag | LimitBreakGeneralAction;

    public static bool IsGeneralAction(uint id) => (id & GeneralActionFlag) != 0;

    // Cooldown group 58 is the shared GCD; everything else is a real cooldown.
    private const byte GcdGroup = 58;

    /// <summary>GCD spells allowed on the grid anyway, as upkeep reminders (Regen, Aspected Benefic).</summary>
    public static readonly HashSet<uint> UpkeepGcds = new() { 137, 3595 };

    private static uint cachedJob;
    private static int cachedLevel = -1;
    private static List<CatalogEntry> cached = new();
    private static readonly Dictionary<string, PropertyInfo?> CategoryProps = new();

    public static IReadOnlyList<CatalogEntry> ForCurrentJob()
    {
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) return Array.Empty<CatalogEntry>();

        var jobId = player.ClassJob.RowId;
        var level = (int)player.Level;
        if (jobId == cachedJob && level == cachedLevel) return cached;

        cachedJob = jobId;
        cachedLevel = level;
        cached = Build(jobId, level);
        return cached;
    }

    /// <summary>
    /// An action by any of its ids (base, upgraded or the button's current form), as a grid entry.
    /// GCDs aren't in the catalog, so they're built from the sheet (Combat Pilot's list has a few).
    /// </summary>
    public static CatalogEntry? FindLive(uint actionId)
    {
        var am = ActionManager.Instance();
        var adjusted = am != null ? am->GetAdjustedActionId(actionId) : actionId;
        foreach (var e in ForCurrentJob())
            if (e.ActionId == actionId || (am != null && !IsGeneralAction(e.ActionId) && am->GetAdjustedActionId(e.ActionId) == adjusted))
                return e;
        if (Plugin.DataManager.GetExcelSheet<Action>().GetRowOrDefault(adjusted) is not { } row) return null;
        return new CatalogEntry(actionId, row.Name.ExtractText(), row.Icon, row.ClassJobLevel, row.Recast100ms / 10f, row.CanTargetParty);
    }

    /// <summary>Look up one action's display info (used for icons of placed abilities).</summary>
    public static CatalogEntry? Find(uint actionId) => ForCurrentJob().FirstOrDefault(e => e.ActionId == actionId);

    private static List<CatalogEntry> Build(uint jobId, int level)
    {
        var job = Plugin.DataManager.GetExcelSheet<ClassJob>().GetRowOrDefault(jobId);
        if (job == null) return new();
        var abbreviation = job.Value.Abbreviation.ExtractText();

        var am = ActionManager.Instance();
        var candidates = new List<(Action Row, uint Adjusted)>();

        foreach (var row in Plugin.DataManager.GetExcelSheet<Action>())
        {
            if (!row.IsPlayerAction || row.IsPvP) continue;
            if ((row.Recast100ms == 0 || row.CooldownGroup == GcdGroup) && !UpkeepGcds.Contains(row.RowId)) continue;
            if (row.ClassJobLevel > level) continue;
            if (!CategoryAllows(row.ClassJobCategory.ValueNullable, abbreviation)) continue;

            var adjusted = am != null ? am->GetAdjustedActionId(row.RowId) : row.RowId;
            candidates.Add((row, adjusted));
        }

        // An ability and its upgrade (Vengeance / Damnation) resolve to the same live action.
        // Keep one entry per live action, keyed by the base (lowest) ID, shown with the live icon.
        var entries = new List<CatalogEntry>();
        foreach (var group in candidates.GroupBy(c => c.Adjusted))
        {
            var baseRow = group.OrderBy(c => c.Row.RowId).First().Row;
            var live = Plugin.DataManager.GetExcelSheet<Action>().GetRowOrDefault(group.Key) ?? baseRow;
            entries.Add(new CatalogEntry(
                baseRow.RowId,
                live.Name.ExtractText(),
                live.Icon,
                baseRow.ClassJobLevel,
                live.Recast100ms / 10f,
                live.CanTargetParty));
        }

        // Limit Break for combat jobs (Role 0 = crafters/gatherers).
        if (job.Value.Role != 0 && Plugin.DataManager.GetExcelSheet<GeneralAction>().GetRowOrDefault(LimitBreakGeneralAction) is { } lb)
            entries.Add(new CatalogEntry(LimitBreakId, lb.Name.ExtractText(), (uint)lb.Icon, 1, 0, false));

        return entries.OrderBy(e => e.Level).ThenBy(e => e.Name).ToList();
    }

    /// <summary>ClassJobCategory has one bool column per job abbreviation (WAR, MRD, ...).</summary>
    internal static bool CategoryAllows(ClassJobCategory? category, string abbreviation)
    {
        if (category == null || string.IsNullOrEmpty(abbreviation)) return false;
        if (!CategoryProps.TryGetValue(abbreviation, out var prop))
        {
            prop = typeof(ClassJobCategory).GetProperty(abbreviation, BindingFlags.Public | BindingFlags.Instance);
            CategoryProps[abbreviation] = prop;
        }
        return prop?.GetValue(category.Value) is true;
    }
}
