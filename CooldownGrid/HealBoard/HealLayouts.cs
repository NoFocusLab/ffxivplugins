using System.Collections.Generic;
using System.Linq;

namespace CooldownGrid.HealBoard;

/// <summary>
/// Starter Heal Board layouts for the four healers. Action IDs, levels and "ground-placed" flags
/// were checked against the game's Action sheet (xivapi ffxiv-datamining, Dec 20 2026).
/// Base IDs are stored; upgrades (Medica II -> Medica III, Aspected Helios -> Helios Conjunction,
/// Succor -> Concitation) show and cast automatically. Buttons above your level are skipped.
/// </summary>
public static class HealLayouts
{
    private const uint Conjurer = 6, WhiteMage = 24, Scholar = 28, Astrologian = 33, Sage = 40;

    public static bool IsHealer(uint jobId) => jobId is Conjurer or WhiteMage or Scholar or Astrologian or Sage;

    // Sage's Eukrasian heals: Eukrasia first, then the base spell turns into the Eukrasian one.
    public const uint Eukrasia = 24290, Diagnosis = 24284, EukrasianDiagnosis = 24291,
                      Prognosis = 24286, EukrasianPrognosis = 24292;

    /// <summary>Ground-placed heals and the spot they start at (you can change it per button).</summary>
    private static readonly Dictionary<uint, GroundPlacement> GroundDefaults = new()
    {
        [3569] = GroundPlacement.ArenaCentre,   // Asylum
        [25862] = GroundPlacement.Self,         // Liturgy of the Bell (follows you once placed)
        [188] = GroundPlacement.ArenaCentre,    // Sacred Soil
        [7439] = GroundPlacement.ArenaCentre,   // Earthly Star (the owner: arena centre for boss fights)
    };

    public static HealBoardJob For(uint jobId) => jobId switch
    {
        WhiteMage or Conjurer => Make(
            left: 135,    // Cure II
            right: 16531, // Afflatus Solace
            120,          // Cure
            135,          // Cure II
            16531,        // Afflatus Solace
            137,          // Regen
            3570,         // Tetragrammaton
            7432,         // Divine Benison
            25861,        // Aquaveil
            140,          // Benediction
            124,          // Medica
            133,          // Medica II -> Medica III
            131,          // Cure III
            16534,        // Afflatus Rapture
            7433,         // Plenary Indulgence
            16536,        // Temperance
            3569,         // Asylum (ground)
            25862),       // Liturgy of the Bell (ground)

        Scholar => Make(
            left: 185,    // Adloquium
            right: 189,   // Lustrate
            190,          // Physick
            185,          // Adloquium
            189,          // Lustrate
            7434,         // Excogitation
            25867,        // Protraction
            7437,         // Aetherpact
            3585,         // Deployment Tactics
            3586,         // Emergency Tactics
            186,          // Succor -> Concitation
            3583,         // Indomitability
            188,          // Sacred Soil (ground)
            16537,        // Whispering Dawn
            16538,        // Fey Illumination
            25868,        // Expedient
            16542,        // Recitation
            16546,        // Consolation
            16545,        // Summon Seraph
            37014),       // Seraphism

        Astrologian => Make(
            left: 3610,   // Benefic II
            right: 3614,  // Essential Dignity
            3594,         // Benefic
            3610,         // Benefic II
            3595,         // Aspected Benefic
            3614,         // Essential Dignity
            16556,        // Celestial Intersection
            25873,        // Exaltation
            3612,         // Synastry
            3600,         // Helios
            3601,         // Aspected Helios -> Helios Conjunction
            16553,        // Celestial Opposition
            7439,         // Earthly Star (ground)
            3613,         // Collective Unconscious
            16557,        // Horoscope
            16559,        // Neutral Sect
            25874,        // Macrocosmos
            37031),       // Sun Sign

        Sage => Make(
            left: EukrasianDiagnosis,  // Eukrasia + Diagnosis, pressed for you
            right: 24296,              // Druochole
            Diagnosis,
            EukrasianDiagnosis,
            24296,        // Druochole
            24303,        // Taurochole
            24305,        // Haima
            24317,        // Krasis
            24285,        // Kardia
            Prognosis,
            EukrasianPrognosis,
            24299,        // Ixochole
            24298,        // Kerachole
            24302,        // Physis II
            24310,        // Holos
            24311,        // Panhaima
            24294,        // Soteria
            24300,        // Zoe
            24301,        // Pepsis
            37035),       // Philosophia

        _ => new HealBoardJob(),
    };

    public static bool IsGround(uint actionId) => GroundDefaults.ContainsKey(actionId);

    private static HealBoardJob Make(uint left, uint right, params uint[] buttons) => new()
    {
        LeftClick = left,
        RightClick = right,
        Buttons = buttons.Select(id => new HealButton
        {
            ActionId = id,
            Placement = GroundDefaults.TryGetValue(id, out var p) ? p : GroundPlacement.Self,
        }).ToList(),
    };
}
