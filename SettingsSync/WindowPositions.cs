using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SettingsSync;

/// <summary>
/// Window positions that plugins save inside their settings files, so one PC's can be left as they are
/// while the rest of the file syncs. Plugins have no common format, so this goes by name and shape:
/// <list type="bullet">
/// <item>an {X, Y} pair (no Z: that's a place in the game world) under a name such as AlertPosition,
/// WindowPos, BarOffset or Anchor;</item>
/// <item>a single number named ...PosX, ...PositionY, ...OffsetX, ...WindowY.</item>
/// </list>
/// </summary>
public static class WindowPositions
{
    private static readonly Regex PairName = new("(Pos(?![a-z])|[Pp]osition|[Oo]ffset|[Ll]ocation|[Aa]nchor|[Ww]indow|[Cc]orner)", RegexOptions.Compiled);
    private static readonly Regex NumberName = new("(Pos|Position|Offset|Window)_?[XY]$", RegexOptions.Compiled);

    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// <paramref name="incoming"/> with its window positions replaced by the ones in <paramref name="own"/>.
    /// Returns <paramref name="own"/> itself when nothing else differs, and <paramref name="incoming"/> itself
    /// when there is no position to keep or either side isn't JSON.
    /// </summary>
    public static byte[] Keep(byte[] incoming, byte[] own)
    {
        var target = Parse(incoming);
        var source = Parse(own);
        if (target == null || source == null) return incoming;
        var changed = Copy(target, source);
        if (JsonNode.DeepEquals(target, source)) return own;
        if (!changed) return incoming;
        var text = target.ToJsonString(Pretty);
        // Keep the line endings and byte-order mark the file came with, so only the positions differ.
        if (Array.IndexOf(incoming, (byte)'\r') < 0) text = text.Replace("\r\n", "\n");
        else if (!text.Contains("\r\n")) text = text.Replace("\n", "\r\n");
        if (incoming[^1] == '\n') text += Array.IndexOf(incoming, (byte)'\r') < 0 ? "\n" : "\r\n";
        var body = Encoding.UTF8.GetBytes(text);
        return HasBom(incoming) ? Encoding.UTF8.GetPreamble().Concat(body).ToArray() : body;
    }

    private static bool HasBom(byte[] data) => data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF;

    private static JsonNode? Parse(byte[] data)
    {
        try
        {
            var start = HasBom(data) ? 3 : 0;
            var node = JsonNode.Parse(Encoding.UTF8.GetString(data, start, data.Length - start));
            if (node != null) JsonNode.DeepEquals(node, node);   // walks the tree: a repeated property name throws here
            return node;
        }
        catch (Exception e) when (e is JsonException or ArgumentException) { return null; }
    }

    private static bool Copy(JsonNode target, JsonNode source)
    {
        var changed = false;
        if (target is JsonObject to && source is JsonObject from)
        {
            foreach (var (name, value) in to.ToList())
            {
                if (value == null || !from.TryGetPropertyValue(name, out var mine) || mine == null) continue;
                if (IsPosition(name, value) && IsPosition(name, mine))
                {
                    if (JsonNode.DeepEquals(value, mine)) continue;
                    to[name] = mine.DeepClone();
                    changed = true;
                }
                else changed |= Copy(value, mine);
            }
        }
        else if (target is JsonArray list && source is JsonArray own)
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i] is not { } item) continue;
                // Lists of windows or bars: match by id when there is one, so reordering doesn't swap places.
                var id = IdOf(item);
                var match = id == null ? (i < own.Count ? own[i] : null) : own.FirstOrDefault(o => o != null && IdOf(o) == id);
                if (match != null) changed |= Copy(item, match);
            }
        }
        return changed;
    }

    private static string? IdOf(JsonNode node) =>
        node is JsonObject o ? (o["Id"] ?? o["ID"] ?? o["Guid"] ?? o["Name"])?.ToJsonString() : null;

    private static bool IsPosition(string name, JsonNode value)
    {
        if (value is JsonValue v) return NumberName.IsMatch(name) && v.GetValueKind() == JsonValueKind.Number;
        return value is JsonObject o && PairName.IsMatch(name) && IsNumber(o["X"]) && IsNumber(o["Y"]) &&
               o.All(p => p.Key is "X" or "Y" or "$type");
    }

    private static bool IsNumber(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.Number;
}
