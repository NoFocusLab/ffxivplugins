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
            [12] = new Foe[] { new("", "Thanatos Piece", "Lightning") },   // Guttler the Gutter: no weakness
        },
    };

    /// <summary>
    /// Fights whose enemy casts something worth interrupting (Soul Crush comes from a Soulkin familiar via Borrow):
    /// the Third Board's Sahagin Piece (Dreadwash, Icy Veins).
    /// </summary>
    public static readonly HashSet<(uint, int)> NeedsInterrupt = new() { (1341, 2) };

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
