using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace BeastmasterHelper;

/// <summary>
/// Which beast hits which enemy weakness. From the FFXIV Wiki (2026-12-13): each beast's class (kinship) and
/// auto-attack damage type from the Master's Bestiary page, and each board move's enemies and weaknesses from
/// the First/Second/Third Board of the Unbroken pages. The team window doesn't show the coming enemies (and
/// they only appear in the arena after the pick), so the fight is known from where you stand on the board:
/// the route's row is the move (one row per move), its side the path.
/// </summary>
public static class Elements
{
    public sealed record BeastInfo(string Class, string Attack);

    public static readonly Dictionary<string, BeastInfo> Beasts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Cu Sith"] = new("Beastkin", "Piercing"), ["Squirrel"] = new("Beastkin", "Fire"), ["Lamb"] = new("Beastkin", "Blunt"),
        ["Pugil"] = new("Wavekin", "Water"), ["Opo-opo"] = new("Beastkin", "Blunt"), ["Dodo"] = new("Cloudkin", "Earth"),
        ["Coblyn"] = new("Soulkin", "Lightning"), ["Diremite"] = new("Vilekin", "Piercing"), ["Megalocrab"] = new("Wavekin", "Water"),
        ["Wespe"] = new("Vilekin", "Piercing"), ["Vulture"] = new("Cloudkin", "Wind"), ["Mandragora"] = new("Seedkin", "Blunt"),
        ["Geshunpest"] = new("Ashkin", "Lightning"), ["Puk"] = new("Scalekin", "Piercing"), ["Crab"] = new("Wavekin", "Water"),
        ["Mantis"] = new("Vilekin", "Slashing"), ["Slime"] = new("Ashkin", "Unaspected"), ["Dullahan"] = new("Soulkin", "Slashing"),
        ["Bat"] = new("Cloudkin", "Unaspected"), ["Flying Trap"] = new("Seedkin", "Ice"), ["Ziz"] = new("Scalekin", "Ice"),
        ["Sabotender"] = new("Seedkin", "Piercing"), ["Golem"] = new("Soulkin", "Earth"), ["Apkallu"] = new("Cloudkin", "Piercing"),
        ["Adamantoise"] = new("Scalekin", "Lightning"), ["Buffalo"] = new("Beastkin", "Blunt"), ["Uragnite"] = new("Wavekin", "Ice"),
        ["Worm"] = new("Vilekin", "Earth"), ["Spriggan"] = new("Soulkin", "Fire"), ["Goobbue"] = new("Beastkin", "Blunt"),
        ["Gigantoad"] = new("Wavekin", "Blunt"), ["Colibri"] = new("Cloudkin", "Piercing"), ["Coeurl"] = new("Beastkin", "Lightning"),
        ["Raptor"] = new("Scalekin", "Ice"), ["Drake"] = new("Scalekin", "Fire"), ["Treant"] = new("Seedkin", "Earth"),
        ["Antling"] = new("Vilekin", "Slashing"), ["Chimera"] = new("Beastkin", "Slashing"), ["Morbol"] = new("Seedkin", "Blunt"),
        ["Ghost"] = new("Ashkin", "Wind"), ["Salamander"] = new("Wavekin", "Water"), ["Cobra"] = new("Scalekin", "Piercing"),
        ["Hydra"] = new("Scalekin", "Slashing"), ["Damselfly"] = new("Vilekin", "Wind"), ["Rotting Goobbue"] = new("Ashkin", "Earth"),
        ["Zu"] = new("Cloudkin", "Slashing"), ["Ice Golem"] = new("Soulkin", "Ice"), ["Karlabos"] = new("Wavekin", "Water"),
        ["Rafflesia"] = new("Seedkin", "Piercing"), ["Behemoth"] = new("Beastkin", "Lightning"),
    };

    /// <summary>A move's enemies: (path: L, R or "" for both, enemy, weakness).</summary>
    public sealed record Foe(string Path, string Name, string Weak);

    /// <summary>Territory -> move number (1-based) -> enemies. Moves without enemies are left out.</summary>
    public static readonly Dictionary<uint, Dictionary<int, Foe[]>> Boards = new()
    {
        [1339] = new()   // First Board
        {
            [1] = new Foe[] { new("", "Bone Knight", "Blunt"), new("", "Bone Bishop", "Blunt") },
            [2] = new Foe[] { new("L", "Arch Demon Piece", "Lightning"), new("R", "Piscodemon Piece", "Slashing") },
            [4] = new Foe[] { new("", "Banemite Piece", "Ice"), new("", "Miteling Piece", "Ice") },
            [6] = new Foe[] { new("", "Ogre Piece", "Wind"), new("", "Wisp Piece", "Water"), new("", "Great Wisp Piece", "Water") },
            [9] = new Foe[] { new("", "Pas de Seul", "Piercing"), new("", "Succubus Mage", "Fire"), new("", "Succubus Knight", "Fire") },
        },
        [1340] = new()   // Second Board
        {
            [1] = new Foe[] { new("", "Manticore Piece", "Wind") },
            [3] = new Foe[] { new("L", "Taurus Piece", "Piercing"), new("L", "Ahriman Piece", "Ice"), new("R", "Wyvern Piece", "Lightning") },
            [5] = new Foe[] { new("", "Voidmancer Piece", "Earth"), new("", "Zombie Piece", "Ice") },
            [7] = new Foe[] { new("", "Elder Tablitaur Piece", "Fire"), new("", "Younger Tablitaur Piece", "Fire") },
            [8] = new Foe[] { new("L", "Demon Piece", "Slashing"), new("L", "Evil Weapon Piece", "Ice"), new("L", "Devilet Piece", "Earth") },
            [10] = new Foe[] { new("", "Loosefrox Inkyjots", "Blunt"), new("", "Chewchum Popoto", "Water") },
        },
        [1341] = new()   // Third Board
        {
            [1] = new Foe[] { new("", "Cavalier Piece", "Fire"), new("", "Bone Bishop", "Blunt") },
            [2] = new Foe[] { new("", "Ymir Piece", "Ice"), new("", "Sahagin Piece", "Blunt") },
            [4] = new Foe[] { new("L", "Zu Piece", "Earth"), new("L", "Cockerel Piece", "Blunt"), new("L", "Pullet Piece", "Blunt"), new("R", "Catoblepas Piece", "Wind") },
            [6] = new Foe[] { new("", "Lakhamu Piece", "Water"), new("", "Golem Piece", "Water") },
            [8] = new Foe[] { new("", "Siren Piece", "Piercing"), new("", "Shambling Piece", "Fire"), new("", "Crawling Piece", "Fire") },
            [10] = new Foe[] { new("L", "Campeador Piece", "Lightning"), new("L", "Sabotender Piece", "Lightning"), new("L", "Flowertender Piece", "Lightning"),
                               new("L", "Soldado Piece", "Lightning"), new("L", "Guardia Piece", "Ice") },
            [12] = new Foe[] { new("", "Guttler the Gutter", "None"), new("", "Thanatos Piece", "Lightning") },
        },
    };

    /// <summary>
    /// The guide's beasts for each fight (Icy Veins' Crucible guide, Third Board, 2026-12-13), best first. They
    /// go into the team ahead of anything else, when you own them and they're in the roster; beasts you can't
    /// have yet (Behemoth, Ice Golem, Colibri, Damselfly - Kornago Gourd duty beasts or uncaught) are skipped.
    /// Key: territory, move, path ("" = either).
    /// </summary>
    public static readonly Dictionary<(uint, int, string), string[]> Guide = new()
    {
        [(1341, 1, "")] = new[] { "Raptor", "Squirrel", "Behemoth" },           // Cavalier Piece
        [(1341, 2, "")] = new[] { "Buffalo", "Diremite", "Ice Golem" },         // Ymir + Sahagin
        [(1341, 4, "R")] = new[] { "Colibri", "Damselfly", "Wespe" },           // Catoblepas
        [(1341, 4, "L")] = new[] { "Ice Golem", "Damselfly", "Wespe" },         // Zu
        [(1341, 6, "")] = new[] { "Buffalo", "Crab", "Behemoth" },              // Lakhamu + Golem
        [(1341, 8, "")] = new[] { "Behemoth", "Colibri", "Cu Sith" },           // Siren
        [(1341, 10, "L")] = new[] { "Behemoth", "Buffalo", "Adamantoise" },     // Cactuar pieces
        [(1341, 12, "")] = new[] { "Adamantoise", "Colibri", "Cu Sith" },       // Guttler
    };

    public static string[] GuideFor(uint territory, int move, string path) =>
        Guide.TryGetValue((territory, move, path), out var g) ? g : Guide.TryGetValue((territory, move, ""), out var g2) ? g2 : Array.Empty<string>();

    /// <summary>Every guide beast for a board (for the roster).</summary>
    public static IEnumerable<string> GuideBeasts(uint territory) =>
        Guide.Where(kv => kv.Key.Item1 == territory).SelectMany(kv => kv.Value).Distinct();

    /// <summary>
    /// Fights whose enemy casts something worth interrupting (Soul Crush comes from a Soulkin familiar via Borrow):
    /// the Third Board's Sahagin Piece (Dreadwash, Icy Veins).
    /// </summary>
    /// <summary>
    /// The kinships each fight wants, most important first (BossMod Reborn's [PreferredKinship] on its Crucible
    /// scripts, read 2026-12-14). Soul (Soul Crush) interrupts, Vile (Vileskin) ignores knockbacks, Wave (Quelling
    /// Wave) removes enemy buffs, Ash cleanses. Interrupts lead: knockbacks the helper also positions for.
    /// Key: territory, move, path ("" = either).
    /// </summary>
    public static readonly Dictionary<(uint, int, string), string[]> Kinships = new()
    {
        [(1339, 1, "")] = new[] { "Soulkin", "Wavekin", "Ashkin" },   // Bone Knight's Ossify, Damage Up, Windburn
        [(1339, 2, "R")] = new[] { "Wavekin" },                       // Piscodemon's Clear Mind
        [(1339, 4, "")] = new[] { "Ashkin" },                         // Banemite poison
        [(1339, 9, "")] = new[] { "Soulkin", "Wavekin", "Ashkin" },   // Pas de Seul: Fanaticism
        [(1340, 3, "R")] = new[] { "Vilekin" },                       // Wyvern's Typhoon
        [(1340, 7, "")] = new[] { "Soulkin", "Vilekin", "Wavekin" },  // Tablitaurs: Rallying Cheer, Shockwave
        [(1340, 10, "")] = new[] { "Wavekin", "Ashkin" },             // Loosefrox: Popoto Skin, Blind
        [(1341, 1, "")] = new[] { "Vilekin" },                        // Cavalier's Crushing Blade
        [(1341, 2, "")] = new[] { "Soulkin", "Vilekin" },             // Ymir/Sahagin: Dreadwash, Tsunami
        [(1341, 4, "L")] = new[] { "Soulkin" },                       // Zu: Pullet's Caustic Vomit
        [(1341, 6, "")] = new[] { "Vilekin" },                        // Lakhamu's Landslip
        [(1341, 12, "")] = new[] { "Vilekin", "Ashkin" },             // Guttler: Beastly Aura, poison
    };

    public static string[] KinshipsFor(uint territory, int move, string path) =>
        Kinships.TryGetValue((territory, move, path), out var k) ? k : Kinships.TryGetValue((territory, move, ""), out var k2) ? k2 : Array.Empty<string>();

    /// <summary>In a fight: the kinships wanted, from the enemies in sight (the arena has no board position).</summary>
    public static string[] KinshipsForEnemies(uint territory, IEnumerable<string> names)
    {
        if (!Boards.TryGetValue(territory, out var moves)) return Array.Empty<string>();
        var set = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (move, foes) in moves)
            foreach (var f in foes)
                if (set.Contains(f.Name)) return KinshipsFor(territory, move, f.Path);
        return Array.Empty<string>();
    }

    /// <summary>Every kinship a board's fights want (for the roster).</summary>
    public static IEnumerable<string> BoardKinships(uint territory) =>
        Kinships.Where(kv => kv.Key.Item1 == territory).SelectMany(kv => kv.Value).Distinct();

    /// <summary>Each board's boss (its last move): the fight that gets every item left.</summary>
    public static readonly HashSet<string> Bosses = new(StringComparer.OrdinalIgnoreCase) { "Pas de Seul", "Loosefrox Inkyjots", "Guttler the Gutter" };

    /// <summary>Master's Bestiary numbers in order (Beasts is listed No. 1 onward): the game's Battlehorn slots hold these.</summary>
    public static readonly string[] ByNumber = Beasts.Keys.ToArray();

    public static string? ClassOfNumber(int no) => no >= 1 && no <= ByNumber.Length ? Beasts[ByNumber[no - 1]].Class : null;

    /// <summary>The coming fight's enemies from where you stand: the route row nearest you is the move.</summary>
    public static (int Move, string Path, List<Foe> Foes) Fight(uint territory, Vector2[] route, Vector3 me)
    {
        if (route.Length == 0) return (0, "", new());
        var row = Enumerable.Range(0, route.Length).OrderBy(i => MathF.Abs(route[i].Y - me.Z) + MathF.Abs(route[i].X - me.X) * 0.2f).First();
        var x = route[row].X;
        var path = x < -700.5f ? "L" : x > -699.5f ? "R" : "";
        var move = row + 1;
        if (!Boards.TryGetValue(territory, out var moves) || !moves.TryGetValue(move, out var foes)) return (move, path, new());
        return (move, path, foes.Where(f => f.Path == "" || path == "" || f.Path == path).ToList());
    }
}
