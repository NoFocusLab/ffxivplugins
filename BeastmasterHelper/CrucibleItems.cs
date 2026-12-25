using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace BeastmasterHelper;

/// <summary>
/// The Crucible's own items (beast gear, Crucible items, feed) from the game's XBMItem sheet: name, description
/// and icon. Written once to pluginConfigs/BeastmasterHelper/crucible-ui/items.txt so the whole list can be read
/// without screenshots, and used to name the item bar's icons and to score treasure cards and loot.
///
/// The sheet is read column by column rather than by fixed column numbers (0.4.0 read fixed numbers and got
/// nothing): the longest text is the description, the name is the shortest title-case text, and the icon is
/// the number column whose values match the item bar's icons (until the bar has been seen: the number column
/// with the most different values, which is the icon - the sell price and type repeat).
/// </summary>
public static class CrucibleItems
{
    public sealed record Item(uint Row, string Name, string Description, string Type, List<string> Texts, List<uint> Numbers);

    private static List<Item>? items;
    private static int iconColumn = -1;     // index into Item.Numbers
    private static Dictionary<uint, Item>? byIcon;

    public static IReadOnlyList<Item> All => items ??= Load();

    /// <summary>
    /// Which beast classes can eat a feed: its description ends "[Suitable for beastkin, vilekin, ... and ashkin.]"
    /// (the game's own text, XBMItem). Null when the item names none (not a feed, or anyone).
    /// </summary>
    public static HashSet<string>? FoodClasses(Item it)
    {
        var m = System.Text.RegularExpressions.Regex.Match(it.Description, @"Suitable for ([^\]]+?)\.?\]");
        if (!m.Success) return null;
        return System.Text.RegularExpressions.Regex.Split(m.Groups[1].Value, @",\s*and\s+|,\s*|\s+and\s+")
            .Select(x => x.Trim()).Where(x => x.Length > 0)
            .Select(x => char.ToUpperInvariant(x[0]) + x[1..].ToLowerInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The item a window line names ("Feed the yellow egg simular to whom?" -> Yellow Egg Simular).</summary>
    public static Item? Named(string text)
    {
        var t = text.ToLowerInvariant();
        return All.Where(i => i.Texts.Concat(new[] { i.Name }).Any(x => x.Length > 3 && t.Contains(x.ToLowerInvariant())))
                  .OrderByDescending(i => i.Texts.Concat(new[] { i.Name }).Where(x => t.Contains(x.ToLowerInvariant())).Max(x => x.Length))
                  .FirstOrDefault();
    }

    private static List<Item> Load()
    {
        var list = new List<Item>();
        try
        {
            var sheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.RawRow>(name: "XBMItem");
            foreach (var r in sheet)
            {
                var texts = new List<string>();
                var numbers = new List<uint>();
                for (var c = 0; c < 32; c++)
                {
                    object? v;
                    try { v = r.ReadColumn(c); } catch (Exception) { break; }
                    switch (v)
                    {
                        case Lumina.Text.ReadOnly.ReadOnlySeString rs: texts.Add(rs.ExtractText()); break;
                        case string s: texts.Add(s); break;
                        case bool: numbers.Add(0); break;
                        case null: numbers.Add(0); break;
                        default:
                            try { numbers.Add(Convert.ToUInt32(v)); } catch (Exception) { numbers.Add(0); }
                            break;
                    }
                }
                var nonEmpty = texts.Where(t => t.Length > 0).ToList();
                if (nonEmpty.Count == 0) continue;
                var desc = nonEmpty.OrderByDescending(t => t.Length).First();
                // Text columns in order: singular, plural, name, short description, description (items.txt from
                // 0.4.1: "belt of constitution | belts of constitution | Belt of Constitution | Maximum HP +20% | ...").
                var name = texts.Count > 2 && texts[2].Length > 0 ? texts[2]
                    : nonEmpty.Where(t => t != desc && t.Length <= 48).OrderByDescending(t => t.Count(char.IsUpper)).ThenBy(t => t.Length).FirstOrDefault() ?? desc;
                list.Add(new Item(r.RowId, name, desc, "", nonEmpty, numbers));
            }
        }
        catch (Exception ex) { Plugin.Log.Warning(ex, "Beastmaster Helper: XBMItem sheet"); }

        // The type of each item from its place in the sheet: gear first, then Crucible items, then feed
        // (rows 1-75, 76-143, 144+ in 7.x) - only for the log; the rules go by name.
        list = list.Select(i => i with { Type = i.Row <= 75 ? "Beast Gear" : i.Row <= 143 ? "Crucible Item" : "Feed" }).ToList();
        PickIconColumn(list, null);
        Plugin.Log.Information($"Beastmaster Helper Crucible: {list.Count} Crucible items read from the game (icon column {iconColumn}).");
        Write(list);
        return list;
    }

    private static void PickIconColumn(List<Item> list, ICollection<uint>? seen)
    {
        if (list.Count == 0) return;
        var width = list.Max(i => i.Numbers.Count);
        var best = -1; var bestScore = -1;
        for (var c = 0; c < width; c++)
        {
            var vals = list.Select(i => c < i.Numbers.Count ? i.Numbers[c] : 0).Where(v => v > 0).ToList();
            var score = seen != null && seen.Count > 0 ? vals.Count(seen.Contains) * 1000 + vals.Distinct().Count() : vals.Distinct().Count();
            if (score > bestScore) { bestScore = score; best = c; }
        }
        if (best == iconColumn && byIcon != null) return;
        iconColumn = best;
        byIcon = new();
        foreach (var i in list)
            if (iconColumn >= 0 && iconColumn < i.Numbers.Count && i.Numbers[iconColumn] != 0)
                byIcon.TryAdd(i.Numbers[iconColumn], i);
    }

    /// <summary>The item with this icon. Icons that match nothing make the reader look again for the icon column.</summary>
    public static Item? ByIcon(uint icon, ICollection<uint> allSeen)
    {
        var list = All;
        if (byIcon == null || (!byIcon.ContainsKey(icon) && allSeen.Count > 0 && !relooked))
        {
            relooked = true;
            var before = iconColumn;
            PickIconColumn(list as List<Item> ?? list.ToList(), allSeen);
            if (before != iconColumn) Plugin.Log.Information($"Beastmaster Helper Crucible: item icons are in column {iconColumn} (was {before}).");
            else Plugin.Log.Information($"Beastmaster Helper Crucible: item bar icons {string.Join(", ", allSeen)} not in the item table.");
        }
        return byIcon != null && byIcon.TryGetValue(icon, out var it) ? it : null;
    }

    private static bool relooked;

    /// <summary>The item whose name (any of its texts) appears in this text, longest name first.</summary>
    public static Item? InText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        Item? best = null; var bestLen = 0;
        foreach (var i in All)
            foreach (var t in i.Texts)
            {
                if (t == i.Description || t.Length < 4 || t.Length <= bestLen || t.Length > 48) continue;
                if (text.Contains(t, StringComparison.OrdinalIgnoreCase)) { best = i; bestLen = t.Length; }
            }
        return best;
    }

    /// <summary>
    /// How much an item helps clear a board: staying alive first, then speed. Keyword score of its description,
    /// with a few named items set by hand. [Estimate] weights - tune from runs.
    /// </summary>
    public static int Score(Item item) => Score(item.Name + " " + item.Description);

    public static int Score(string text)
    {
        var t = text.ToLowerInvariant();
        var s = 0;
        if (Regex.IsMatch(t, @"damage taken|reduc\w* damage|tough skin")) s += 30;
        if (t.Contains("maximum hp") || t.Contains("max hp") || t.Contains("max. hp")) s += 20;
        if (t.Contains("reraise") || t.Contains("revive") || t.Contains("sandstill")) s += 18;
        if (t.Contains("blink") || t.Contains("auto-potion")) s += 16;
        if (t.Contains("restores") || t.Contains("recover")) s += 15;
        if (t.Contains("potency")) s += 12;
        if (t.Contains("recast") || t.Contains("hasty")) s += 10;
        if (t.Contains("evasion")) s += 8;
        if (t.Contains("damage dealt") || t.Contains("critical") || t.Contains("damage +")) s += 5;
        if (Regex.IsMatch(t, @"inflicts (nightmare|petrification|blind|pollen)|stuns you|stun")) s -= 15;   // feral potions
        if (t.Contains("loot") || t.Contains("token")) s += 2;
        return s;
    }

    private static void Write(List<Item> list)
    {
        try
        {
            var dir = System.IO.Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "crucible-ui");
            System.IO.Directory.CreateDirectory(dir);
            var lines = list.Select(i =>
                $"{i.Row}\t{i.Type}\t{i.Name}\ticon {(iconColumn >= 0 && iconColumn < i.Numbers.Count ? i.Numbers[iconColumn] : 0)}\tscore {Score(i)}\t{i.Description.Replace('\n', ' ').Replace('\r', ' ')}\t[{string.Join(" | ", i.Texts.Where(t => t != i.Description))}] [{string.Join(",", i.Numbers)}]");
            System.IO.File.WriteAllLines(System.IO.Path.Combine(dir, "items.txt"), lines);
        }
        catch (Exception ex) { Plugin.Log.Warning(ex, "Beastmaster Helper: writing items.txt"); }
    }
}
