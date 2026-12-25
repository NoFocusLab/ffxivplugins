using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using CombatPilot.Engine.Healing;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using LuminaStatus = Lumina.Excel.Sheets.Status;

namespace CooldownGrid.HealBoard;

/// <summary>A heal expected on a member within the look-ahead (HoT ticks, the faerie).</summary>
public readonly record struct ExpectedHeal(string Name, float Amount, int Ticks, float EndsIn, float Every, bool SizeKnown);

/// <summary>
/// The healing side of the life forecast (the owner, Dec 21: "shields and when they fall off, expected life
/// including HoT ticks (and when they fall off)... for sch, we should account for Eos heals"):
///   - HoTs on the member: each tick until the HoT ends or the look-ahead does.
///   - Shields: the barrier on them, until the first of their barrier statuses runs out.
///   - A scholar's faerie in the party: Embrace on whoever is lowest, every 3 s.
/// Sizes: tooltip potency x Combat Pilot's HP-per-potency estimate at your level (HealPlanner.HpPerPotency).
/// </summary>
public static class IncomingHeals
{
    /// <summary>[Estimate] HoTs tick every 3 s (the game's server tick); their phase isn't known, so the first tick is put at 3 s.</summary>
    public const float TickSeconds = 3f;

    /// <summary>
    /// HoT status name -> cure potency per tick, from the game's tooltips (xivapi datamining ActionTransient,
    /// level 100 values, read Dec 21 2026). [Estimate] below the trait levels the real ticks are smaller.
    /// </summary>
    private static readonly Dictionary<string, float> HotPotency = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Regen"] = 250,                // WHM Regen
        ["Medica II"] = 150,
        ["Medica III"] = 175,
        ["Asylum"] = 100,
        ["Divine Aura"] = 200,          // Divine Caress's follow-up
        ["Aspected Benefic"] = 250,
        ["Aspected Helios"] = 150,
        ["Helios Conjunction"] = 175,
        ["Opposition"] = 100,           // Celestial Opposition's regen
        ["Wheel of Fortune"] = 100,     // Collective Unconscious's regen
        ["Whispering Dawn"] = 80,
        ["Angel's Whisper"] = 80,
        ["Fey Union"] = 300,            // Aetherpact
        ["Seraphism"] = 100,
        ["Sacred Soil"] = 100,          // its regen (level 78+)
        ["Physis II"] = 130,
        ["Kerakeia"] = 100,             // Kerachole's regen
    };

    /// <summary>Faerie's Embrace (Eos/Selene): cure potency 180, recast 3 s (Action sheet, row 802).</summary>
    private const float EmbracePotency = 180f;

    private static readonly Regex BarrierRe = new(@"barrier is (nullifying|preventing) damage", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RegenRe = new(@"(Regenerating HP over time|healing over time)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static uint embraceTarget;
    private static bool faerieOut;

    /// <summary>Every frame: is a scholar's faerie out, and who would her Embrace go to (the lowest member).</summary>
    public static void Update(IEnumerable<BoardMember> members)
    {
        var list = members.Where(m => !m.Dead && m.MaxHp > 0 && m.Chara != null).ToList();
        var schs = list.Where(m => m.Job is "SCH").Select(m => m.EntityId).ToHashSet();
        faerieOut = schs.Count > 0 && Plugin.ObjectTable.OfType<IBattleNpc>().Any(n => n.BattleNpcKind == BattleNpcSubKind.Pet && schs.Contains(n.OwnerId));
        var lowest = list.Where(m => m.Hp < m.MaxHp).OrderBy(m => m.HpFraction).FirstOrDefault();
        embraceTarget = faerieOut && lowest != null ? lowest.EntityId : 0;
    }

    /// <summary>HP one cure potency restores [Estimate]: Combat Pilot's figure from your stats, crits never counted.</summary>
    private static float PerPotency()
    {
        var me = Plugin.ObjectTable.LocalPlayer;
        return me == null ? 0f : (float)HealPlanner.HpPerPotency(me.Level, me.MaxHp, HealGame.Stats(Plugin.DataManager, me.Level));
    }

    /// <summary>HoTs and the faerie on this member over the look-ahead, and how long their barrier lasts.</summary>
    public static (List<ExpectedHeal> Heals, float? ShieldEndsIn) For(BoardMember m, float horizon)
    {
        var heals = new List<ExpectedHeal>();
        float? shieldEnds = null;
        if (m.Chara == null || m.Dead) return (heals, null);
        var per = PerPotency();
        var sheet = Plugin.DataManager.GetExcelSheet<LuminaStatus>();
        var seen = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);

        foreach (var st in m.Chara.StatusList)
        {
            if (st.StatusId == 0 || sheet.GetRowOrDefault(st.StatusId) is not { } row) continue;
            var name = row.Name.ExtractText();
            var desc = row.Description.ExtractText();
            var left = st.RemainingTime > 0 ? st.RemainingTime : horizon;   // no timer (ground effects, Fey Union): the whole look-ahead

            if (BarrierRe.IsMatch(desc))
                shieldEnds = shieldEnds is { } s ? Math.Min(s, left) : left;   // pessimistic: gone with the first barrier

            if (!HotPotency.ContainsKey(name) && !RegenRe.IsMatch(desc)) continue;
            if (seen.TryGetValue(name, out var had) && had >= left) continue;   // same HoT listed twice (ground + member)
            seen[name] = left;
        }

        foreach (var (name, left) in seen)
        {
            var known = HotPotency.TryGetValue(name, out var potency);
            var ticks = (int)Math.Floor(Math.Min(left, horizon) / TickSeconds);
            heals.Add(new ExpectedHeal(name, known ? potency * per * ticks : 0f, ticks, Math.Min(left, horizon), TickSeconds, known));
        }

        if (faerieOut && embraceTarget == m.EntityId)
        {
            var ticks = (int)Math.Floor(horizon / TickSeconds);
            heals.Add(new ExpectedHeal("Faerie's Embrace", EmbracePotency * per * ticks, ticks, horizon, TickSeconds, true));
        }
        return (heals, shieldEnds);
    }
}
