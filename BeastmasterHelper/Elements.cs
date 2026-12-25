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
        // First Master's Board (FFXIV Wiki, 2026-12-14; 9 moves). [Assumption] territory 1342: BossMod's group ids
        // run 1088-1092 for the five boards as the territories run from 1339 - checked when you first enter.
        [1342] = new()
        {
            [1] = new Foe[] { new("", "Strix Piece", "Piercing") },
            [2] = new Foe[] { new("L", "Morbol Piece", "Slashing"), new("L", "Seedling Piece", "Slashing"), new("L", "Ochu Piece", "Slashing"), new("L", "Carrion Broth", "Ice"),
                              new("R", "Corpse Flower Piece", "Wind"), new("R", "Queen Hawk Piece", "Blunt") },
            [4] = new Foe[] { new("R", "Ice Dragon Piece", "Fire"), new("R", "Ice Sprite", "Fire") },
            [5] = new Foe[] { new("", "Gargoyle Piece", "None") },
            [6] = new Foe[] { new("L", "Administrator Piece", "Lightning"), new("L", "Bug Piece", "Lightning"), new("L", "Footman Piece", "Lightning"),
                              new("L", "Dreadnaught Piece", "Lightning"), new("L", "Drone Piece", "Lightning"), new("L", "Cobra Piece", "Piercing") },
            [7] = new Foe[] { new("L", "Golem Piece", "Water"),
                              new("R", "Treant Piece", "Blunt"), new("R", "Slug Piece", "Blunt"), new("R", "Sapling Piece", "Blunt"), new("R", "Diremite Piece", "Ice"), new("R", "Biloko Piece", "Ice") },
            [8] = new Foe[] { new("L", "Progenitrix Piece", "Wind"), new("L", "Grenade Piece", "Wind"), new("L", "Bomb Piece", "Wind"), new("L", "Snoll Piece", "Fire"), new("L", "Pyrobolus Piece", "Water") },
            [9] = new Foe[] { new("", "Borgny the Venomous", "Earth"), new("", "Toxic Mass", "Water") },
        },
        // Second Master's Board (14 moves; 13 by the middle lane of the last fork). Enemies and weaknesses: FFXIV
        // Wiki's Second Master's Board pages (moves 1-4 and 9-13, read 2026-12-20); which adds come with which boss:
        // BossMod Reborn's 05SecondMasterBoard scripts (GroupID 1092, read 2026-12-20). "M" is a middle lane.
        // [Assumption] territory 1343 (BossMod's group ids 1088-1092 run with the territories from 1339).
        // [Assumption] moves 4M (Drake), 5 (Durga), 7 (Medusa, either side) and 13R (King Ahriman): the wiki's pages
        // for moves 5-7 and 13R couldn't be read; placed from Icy Veins' fight order, Gamer Escape's space list
        // (move 4: random, enemy, treasure; move 5: elite; move 6: campsite) and BossMod's SortOrder. "?" = the
        // weakness isn't known yet. Weaknesses of the Drake, Durga, Medusa, Lauda fights and their adds: each enemy's own
        // wiki page (read 2026-12-20). The wiki calls Medusa's Cyclops "Random 3": move 7 is a random space.
        [1343] = new()
        {
            [1] = new Foe[] { new("", "Flauros Piece", "Earth"), new("", "Lightning Sprite", "Earth") },
            [2] = new Foe[] { new("L", "Mindflayer Piece", "Slashing"), new("L", "Myconid Piece", "Water") },
            [3] = new Foe[] { new("R", "Boogyman Piece", "Ice"), new("R", "Deepeye Piece", "Wind"), new("R", "Bomb Piece", "Wind"), new("R", "Light Sprite", "None") },
            [4] = new Foe[] { new("L", "Atomos Piece", "Blunt"), new("L", "Red Gremlin Piece", "Piercing"), new("L", "Gremlin Piece", "Piercing"),
                              new("L", "Pudding Piece", "Wind"), new("L", "Bavarois Piece", "Lightning"), new("L", "Flan Piece", "Earth"),
                              new("L", "Vodoriga Piece", "Piercing"), new("L", "Menacing Dahak Piece", "Ice"),
                              new("M", "Drake Piece", "Wind"), new("M", "Barbmole Piece", "Fire"), new("M", "Morpho Piece", "Blunt"), new("M", "Abaddon Piece", "Water") },
            [5] = new Foe[] { new("", "Durga Piece", "Fire"), new("", "Spinner-rook Piece", "Blunt") },
            [7] = new Foe[] { new("", "Medusa Piece", "Piercing"), new("", "Lamia Piece", "Piercing"), new("", "Cyclops Piece", "None") },
            [9] = new Foe[] { new("L", "Chimera Piece", "Water"), new("R", "Sphinx Piece", "Slashing") },
            [10] = new Foe[] { new("", "Gigantis Piece", "None"), new("", "Cyclops Piece", "None"), new("", "Congealed Lightning", "Earth"), new("", "Congealed Kindling", "Wind") },
            [12] = new Foe[] { new("L", "Swordsmog Piece", "Lightning"), new("L", "Mogbreaker Piece", "Blunt"), new("L", "Kinged Kupocurer", "Lightning") },
            [13] = new Foe[] { new("L", "Behemoth Piece", "Earth"), new("L", "Giant Piece", "Lightning"), new("L", "Lightning Sprite", "Earth"),
                               new("R", "King Ahriman Piece", "Ice"), new("R", "Hapalit Piece", "Wind"), new("R", "Dirty Eye Piece", "Ice") },
            [14] = new Foe[] { new("", "Lauda the Spellcleaver", "None"), new("", "Thanatos Piece", "Lightning") },
        },
    };

    /// <summary>
    /// Lanes that cover two moves in one space: the Second Master's Board's middle lane at its last fork is one
    /// campsite where the other lanes have moves 12 and 13 (FFXIV Wiki: "13 spaces instead of 14"). Key:
    /// territory, the move where the lane starts. A learned route through it is one space shorter.
    /// </summary>
    public static readonly HashSet<(uint, int)> MiddleSkips = new() { (1343, 12) };

    /// <summary>
    /// The lane to take at each move of a board the runner is still finding (Explore). Guides (Icy Veins, read
    /// 2026-12-20): First Board "left at the first fork, right at the second" (two camps), Second Board right and
    /// right, Third Board right, right, right - all three match their recorded / learned routes already. First
    /// Master's Board: Icy Veins says right, left, right, but its move-2 right is the random card space that killed
    /// two runs (the owner, 2026-12-17), so it stays left there (Forks) and the rest is the learned route. Second Master's
    /// Board: "right at the first fork, left at the second, right at the third, straight at the final fork: the
    /// most consistent path, the fewest elites, and a camp before the final boss" (the owner, 2026-12-20: "Follow Icy
    /// Veins"). [Assumption] its forks are move 2, moves 3-4, moves 7-9 and moves 12-13, each lane running through
    /// its fork - read from the spaces the wiki lists, not from a map; Explore tries the other lanes if one is empty.
    /// "" = the centre (no fork).
    /// </summary>
    public static string PlanLane(uint territory, int move) => territory switch
    {
        1343 => move switch { 2 => "R", 3 or 4 => "L", 7 or 8 or 9 => "R", 12 => "M", _ => "" },
        1339 => move switch { 2 or 3 => "L", 7 => "R", _ => "" },
        _ => "R",   // a board with no plan: right at the forks (the owner)
    };

    /// <summary>A point the explorer walks to, looking for the next move's space marker. Group: probes walked one
    /// after another without going back to the last space between them (one line of points).</summary>
    public sealed record Probe(string Kind, string Group, Vector2 At);

    /// <summary>
    /// Where to look for the next move's space, in order (0.17.29). Beside the last space in its own row first when
    /// the plan's lane points that way (the Second Master's move-2 shop: (-691, -9), 9 y right of space 1 at
    /// (-700, -9)), then ahead along the plan's lane, the lane you're in and the centre (6-12 y on: rows sit
    /// 7.5-9 y apart on every board learned so far), then beside it the other way and ahead in the other lanes.
    /// Lanes: the board's (x -705 / -700 / -695, -710 / -690 in case a fork sits wider) and 5 / 9 y either side of
    /// the last space (the board may not keep to the old lanes). Beside goes 4.5, 9, 13.5 and 18 y along the row
    /// (0.17.30), plus the row's centre line (x -700); with no plan, the side towards the centre comes first. Wide (the
    /// second round): also 22.5 y to the side and up to 16 y ahead. Points within 1.5 y of a learned space are left out.
    /// [Assumption] the next space is in the last space's row or ahead of it (towards -z), as on every board so far.
    /// </summary>
    public static List<Probe> Probes(uint territory, int move, Vector2 last, Vector2[] known, bool wide)
    {
        var plan = PlanLane(territory, move);
        // The plan's side; with no plan (the centre) and the last space off the centre line, towards the centre -
        // 2026-12-23, move 10: from the Sphinx at (-682, -54) the Gigantis space is (-700, -54), straight across the
        // row; 0.17.29 tried ahead first and never had that point on its list (beside went to 9 y only).
        var toCentre = MathF.Abs(last.X + 700f) > 2f ? (last.X < -700f ? 1 : -1) : 0;
        var dir = plan switch { "R" => 1, "L" => -1, _ => toCentre };
        static float[] Board(string lane) => lane switch { "L" => new[] { -705f, -710f }, "R" => new[] { -695f, -690f }, _ => new[] { -700f } };
        var sides = wide ? new[] { 4.5f, 9f, 13.5f, 18f, 22.5f } : new[] { 4.5f, 9f, 13.5f, 18f };
        var aheads = wide ? new[] { 6f, 7.5f, 9f, 10.5f, 12f, 14f, 16f } : new[] { 6f, 7.5f, 9f, 10.5f, 12f };
        var list = new List<Probe>();
        void Add(string kind, string group, float x, float y)
        {
            var p = new Vector2(x, y);
            if (known.Any(k => Vector2.Distance(k, p) < 1.5f) || list.Any(q => Vector2.Distance(q.At, p) < 1.5f) || Vector2.Distance(p, last) < 1.5f) return;
            list.Add(new Probe(kind, group, p));
        }
        void Beside(int side)
        {
            if (side == 0) return;
            foreach (var d in sides) Add(side > 0 ? "beside, right" : "beside, left", $"side{side}", last.X + side * d, last.Y);
            // The centre line of the row, when it's that way.
            if (MathF.Sign(-700f - last.X) == side && MathF.Abs(last.X + 700f) > 2f) Add("beside, centre line", $"side{side}", -700f, last.Y);
        }
        void Ahead(float x, string why)
        {
            foreach (var a in aheads) Add($"ahead, x {x:0.#} ({why})", $"ahead{x:0.#}", x, last.Y - a);
        }
        var lanes = new List<(float X, string Why)>();
        void Lane(float x, string why) { if (!lanes.Any(l => MathF.Abs(l.X - x) < 1f)) lanes.Add((x, why)); }
        foreach (var x in Board(plan)) Lane(x, plan == "" ? "centre" : $"plan {plan}");
        if (dir != 0) { Lane(last.X + dir * 5f, $"plan {plan}, 5 y over"); Lane(last.X + dir * 9f, $"plan {plan}, 9 y over"); }
        Lane(MathF.Round(last.X * 2) / 2, "your lane");
        Lane(-700f, "centre");
        foreach (var x in Board("R").Concat(Board("L"))) Lane(x, "board lane");
        Lane(last.X + 5f, "5 y right"); Lane(last.X - 5f, "5 y left"); Lane(last.X + 9f, "9 y right"); Lane(last.X - 9f, "9 y left");
        if (wide) { Lane(last.X + 14f, "14 y right"); Lane(last.X - 14f, "14 y left"); }
        // The plan's side of the row, then ahead in the plan's lanes, your lane and the centre; then the other side
        // of the row (or both, with no plan), then ahead in every other lane.
        Beside(dir);
        var first = lanes.Where(l => !l.Why.Contains("board lane") && !l.Why.Contains(" y right") && !l.Why.Contains(" y left")).ToList();
        foreach (var l in first) Ahead(l.X, l.Why);
        if (dir == 0) { Beside(1); Beside(-1); } else Beside(-dir);
        foreach (var l in lanes.Except(first)) Ahead(l.X, l.Why);
        return list;
    }

    /// <summary>The move the next space will be, after the learned spaces so far (a double-length middle lane counts two).</summary>
    public static int NextMove(uint territory, Vector2[] known)
    {
        var move = known.Length + 1;
        foreach (var (t, at) in MiddleSkips)
            if (t == territory && move > at && at - 1 < known.Length && MathF.Abs(known[at - 1].X + 700f) < 2.5f) move++;
        return move;
    }

    /// <summary>The walking plan in words (the docs and the log).</summary>
    public static string RouteHint(uint territory) => territory switch
    {
        1343 => "right at move 2 (shop), left at moves 3-4 (campsite, then Atomos or a shop), right at moves 7-9 (treasure, Sphinx), middle at the last fork (campsite)",
        _ => "right at the forks",
    };

    /// <summary>How many spaces a cleared board's route has at least: its moves, less any double-length middle lane.</summary>
    public static int MinSpaces(uint territory) =>
        Math.Max(8, (Boards.TryGetValue(territory, out var b) ? b.Keys.Max() : 8) - MiddleSkips.Count(k => k.Item1 == territory));

    /// <summary>
    /// Forks to take whatever route was learned (the owner, 2026-12-17: First Master's Board move 2 right is the random
    /// card space - a treasure one run, Corpse Flower and Queen Hawk the next, which killed both 10:13 and 10:19
    /// runs; go left). Key: territory, move; value "L" or "R". The space sits 5 y off the centre line
    /// (x -705 left, -695 right, as every learned fork so far).
    /// </summary>
    public static readonly Dictionary<(uint, int), string> Forks = new()
    {
        [(1342, 2)] = "L",
    };

    /// <summary>A learned route (spaces in walking order) with <see cref="Forks"/> applied.</summary>
    public static System.Numerics.Vector2[] WithForks(uint territory, System.Numerics.Vector2[] route)
    {
        var r = (System.Numerics.Vector2[])route.Clone();
        for (var i = 0; i < r.Length; i++)
            if (Forks.TryGetValue((territory, i + 1), out var side))
                r[i] = new System.Numerics.Vector2(side == "L" ? -705f : -695f, r[i].Y);
        return r;
    }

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
        // First Master's Board (Icy Veins' loadouts, 2026-12-14). Route: right, left, right (skips a fight - the
        // right of move 2 is often loot - takes the camp, one normal enemy before the boss, a sure shop).
        [(1342, 1, "")] = new[] { "Mantis", "Damselfly", "Wespe" },             // Strix: burst it
        [(1342, 2, "L")] = new[] { "Behemoth", "Worm", "Geshunpest" },          // Morbol: Geshunpest's Scouring Ash, then Behemoth
        [(1342, 2, "R")] = new[] { "Mantis", "Damselfly", "Wespe" },            // Corpse Flower
        [(1342, 4, "R")] = new[] { "Mantis", "Damselfly", "Geshunpest" },       // Ice Dragon (Ash for Frostbite)
        [(1342, 5, "")] = new[] { "Coblyn", "Behemoth", "Geshunpest" },         // Gargoyle (elite)
        [(1342, 6, "L")] = new[] { "Spriggan", "Adamantoise", "Geshunpest" },   // Administrator: Soul Crush its Confound
        [(1342, 7, "L")] = new[] { "Gigantoad", "Mantis", "Damselfly" },        // Golem (elite): both golems, then the heart
        [(1342, 7, "R")] = new[] { "Spriggan", "Behemoth", "Worm" },            // Treant: Soul Crush, then Behemoth
        [(1342, 8, "L")] = new[] { "Mantis", "Damselfly", "Spriggan" },         // Progenitrix: kill the Grenade early
        [(1342, 9, "")] = new[] { "Coblyn", "Diremite", "Drake" },              // Borgny (boss)
        // Second Master's Board. Moves 1-4L and the board's 15 (Golem, Worm, Ghost, Behemoth, Karlabos, Raptor,
        // Opo-opo, Drake, Mantis, Colibri, Cu Sith, Gigantoad, Ice Golem, Adamantoise, Geshunpest): Icy Veins'
        // loadouts (read 2026-12-20). The rest [Estimate]: from the board's 15, by the fight's weakness and the
        // kinship BossMod's script asks for - Icy Veins' pages for them couldn't be read.
        [(1343, 1, "")] = new[] { "Golem", "Worm", "Ghost" },                   // Flauros: Ghost's Scouring Ash first (paralysis), Golem tanks
        [(1343, 2, "L")] = new[] { "Behemoth", "Worm", "Colibri" },             // Mindflayer: Myconids only inside the water puddles
        [(1343, 3, "R")] = new[] { "Behemoth", "Worm", "Geshunpest" },          // Boogyman: Geshunpest's Ash for the blind, then Behemoth
        [(1343, 4, "L")] = new[] { "Behemoth", "Worm", "Adamantoise" },         // Atomos: Bavarois first
        [(1343, 4, "M")] = new[] { "Behemoth", "Gigantoad", "Ghost" },          // Drake: [Estimate] third - Wind weakness (Ghost), Gigantoad's Wavekin for Blaze Spikes
        [(1343, 5, "")] = new[] { "Drake", "Worm", "Adamantoise" },             // Durga: [Estimate] Fire weakness (Drake), Vilekin (Thermobaric Charge), tank
        [(1343, 7, "")] = new[] { "Colibri", "Cu Sith", "Golem" },              // Medusa: [Estimate] Piercing weakness (Medusa, Lamias), Soulkin for Raise
        [(1343, 9, "L")] = new[] { "Karlabos", "Gigantoad", "Geshunpest" },     // Chimera: [Estimate] Water weakness, Ash cleanses
        [(1343, 9, "R")] = new[] { "Mantis", "Behemoth", "Adamantoise" },       // Sphinx: [Estimate] Slashing weakness
        [(1343, 10, "")] = new[] { "Golem", "Behemoth", "Ice Golem" },          // Gigantis: [Estimate] Soulkin for Camaraderie / Rupture
        [(1343, 12, "L")] = new[] { "Behemoth", "Opo-opo", "Adamantoise" },     // Moogles: [Estimate] Lightning / Blunt
        [(1343, 13, "L")] = new[] { "Golem", "Worm", "Behemoth" },              // Behemoth: [Estimate] Earth weakness
        [(1343, 13, "R")] = new[] { "Raptor", "Ice Golem", "Adamantoise" },     // King Ahriman: [Estimate] Ice weakness
        [(1343, 14, "")] = new[] { "Behemoth", "Worm", "Adamantoise" },         // Lauda: [Estimate] no weakness; Lightning for the Thanatos, Vilekin (knockbacks), tank
        // Not a fight, so never picked by move - listed so the roster carries the whole of Icy Veins' 15.
        [(1343, 0, "")] = new[] { "Drake", "Colibri" },
    };

    public static string[] GuideFor(uint territory, int move, string path) =>
        move <= 0 ? Array.Empty<string>() : Guide.TryGetValue((territory, move, path), out var g) ? g : Guide.TryGetValue((territory, move, ""), out var g2) ? g2 : Array.Empty<string>();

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
        [(1342, 1, "")] = new[] { "Wavekin", "Vilekin" },             // Strix: Ultimate Focus' Magic Damage Up, Aero III
        [(1342, 2, "L")] = new[] { "Vilekin", "Ashkin" },             // Morbol: Tremblor, Carrion Broth's paralysis
        [(1342, 4, "R")] = new[] { "Vilekin" },                       // Ice Dragon: Cauterize
        [(1342, 5, "")] = new[] { "Vilekin" },                        // Gargoyle: Fivefold Fallout
        [(1342, 6, "L")] = new[] { "Soulkin", "Ashkin" },             // Administrator: Confound; Cobra's poison
        [(1342, 7, "L")] = new[] { "Vilekin" },                       // Golem: Obliterate
        [(1342, 7, "R")] = new[] { "Soulkin" },                       // Treant: Biloko's Natural Nurture (Icy Veins)
        [(1342, 8, "L")] = new[] { "Wavekin", "Vilekin", "Ashkin" },  // Progenitrix: Ice Spikes, Meltdown/Fiery Fury, Slow
        [(1342, 9, "")] = new[] { "Vilekin" },                        // Borgny: Touchdown
        // Second Master's Board (BossMod Reborn's [PreferredKinship] on its 05SecondMasterBoard scripts, read 2026-12-20).
        [(1343, 1, "")] = new[] { "Ashkin" },                         // Flauros: Erratic Blaster's paralysis
        [(1343, 2, "L")] = new[] { "Ashkin" },                        // Mindflayer: Void Paralyze III
        [(1343, 3, "R")] = new[] { "Vilekin", "Ashkin" },             // Boogyman: Swing Round's knockback, Ripples of Gloom's blind
        [(1343, 4, "L")] = new[] { "Vilekin" },                       // Atomos: Shockwave, Water III
        [(1343, 4, "M")] = new[] { "Wavekin" },                       // Drake: remove Blaze Spikes
        [(1343, 5, "")] = new[] { "Vilekin" },                        // Durga: Thermobaric Charge
        [(1343, 7, "")] = new[] { "Soulkin" },                        // Medusa: interrupt the Lamias' Raise
        [(1343, 9, "L")] = new[] { "Ashkin" },                        // Chimera: poison, frostbite, Ball Lightning's paralysis
        [(1343, 10, "")] = new[] { "Soulkin" },                       // Gigantis: Camaraderie, the slimes' Rupture
        [(1343, 14, "")] = new[] { "Vilekin" },                       // Lauda: Beastly Aura, Unseen Force, Guttler Glutter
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

    /// <summary>Beasts a board's fights need by name for a mechanic (not a kinship): Buffalo's War Cry stops the Ymir's Blanket Thunder.</summary>
    public static IEnumerable<string> MechanicBeasts(uint territory) => territory switch { 1341 => new[] { "Buffalo" }, _ => Array.Empty<string>() };

    /// <summary>
    /// Where a beast comes from (FFXIV Wiki, Master's Bestiary, read 2026-12-20): the overworld mob and its zone,
    /// or the duty whose boss it's tamed from with the Kornago Gourd from the named quest. Only the beasts the
    /// boards' guides ask for; anything else answers "see the Master's Bestiary".
    /// </summary>
    public static string WhereToGet(string beast) => beast switch
    {
        "Golem" => "Sandstone Golem, Southern Thanalan, lv 29",
        "Worm" => "Sandworm, Southern Thanalan, lv 31 - Worm Gourd from Into the Crucible",
        "Ghost" => "Bogy, Middle La Noscea, lv 7",
        "Behemoth" => "King Behemoth, Labyrinth of the Ancients - Behemoth Gourd from A Beastmaster's Path",
        "Karlabos" => "Karlabos, Sastasha (Hard) - Karlabos Gourd from A Beastmaster's Path",
        "Raptor" => "Anole, Central Shroud, lv 9",
        "Opo-opo" => "Opo-opo, North Shroud, lv 5",
        "Drake" => "Sundrake, Southern Thanalan, lv 32 - Drake Gourd from Into the Crucible",
        "Mantis" => "Killer Mantis, Western La Noscea, lv 16",
        "Colibri" => "Colibri, Eastern La Noscea, lv 33",
        "Cu Sith" => "Cu Sith Gourd from Strangers in the Wood",
        "Gigantoad" => "Rivertoad, Lower La Noscea, lv 4",
        "Ice Golem" => "Wandil, Snowcloak - Ice Golem Gourd from A Beastmaster's Path",
        "Adamantoise" => "Giant Tortoise, Central Thanalan, lv 12",
        "Geshunpest" => "Geshunpest, Central Shroud, lv 14",
        "Damselfly" => "Gadfly, Lost City of Amdapor - Damselfly Gourd from A Beastmaster's Path",
        "Zu" => "Zu, Pharos Sirius - Zu Gourd from A Beastmaster's Path",
        "Hydra" => "the Hydra trial - Hydra Gourd from A Beastmaster's Path",
        "Chimera" => "Chimera, Cutter's Cry - Chimera Gourd from Gobsmacked",
        "Coeurl" => "Master Coeurl, Upper La Noscea, lv 24",
        "Salamander" => "Black Eft, Central Shroud, lv 6",
        "Treant" => "Treant Sapling, Central Shroud, lv 12",
        _ => "see the Master's Bestiary",
    };

    /// <summary>Each board's boss (its last move): the fight that gets every item left.</summary>
    public static readonly HashSet<string> Bosses = new(StringComparer.OrdinalIgnoreCase) { "Pas de Seul", "Loosefrox Inkyjots", "Guttler the Gutter", "Borgny the Venomous", "Lauda the Spellcleaver" };

    /// <summary>Master's Bestiary numbers in order (Beasts is listed No. 1 onward): the game's Battlehorn slots hold these.</summary>
    public static readonly string[] ByNumber = Beasts.Keys.ToArray();

    public static string? ClassOfNumber(int no) => no >= 1 && no <= ByNumber.Length ? Beasts[ByNumber[no - 1]].Class : null;

    /// <summary>The coming fight's enemies from where you stand: the route row nearest you is the move.</summary>
    public static (int Move, string Path, List<Foe> Foes) Fight(uint territory, Vector2[] route, Vector3 me)
    {
        // Nothing learned yet (a new board's first fight: its space is saved a moment after you step on it): move 1.
        if (route.Length == 0) route = new[] { new Vector2(me.X, me.Z) };
        var row = Enumerable.Range(0, route.Length).OrderBy(i => MathF.Abs(route[i].Y - me.Z) + MathF.Abs(route[i].X - me.X) * 0.2f).First();
        var x = route[row].X;
        // Standing on a space the route doesn't have yet (a board still being learned: the space under you is
        // saved about a second after you step on it, and the team window can open first): the move is one past
        // every learned space behind you, and the lane is where you stand.
        var dy = MathF.Abs(route[row].Y - me.Z);
        var dx = MathF.Abs(route[row].X - me.X);
        // On a learned row but in another lane than the one learned (a fork taken the other way this run): your lane.
        if (dy < 3f && dx > 2.5f && dx <= 6f) x = me.X;
        // Not on a learned space (nor another lane of one): one past every learned space behind you or beside you
        // in your row (0.17.29: the Second Master's move-2 shop is in space 1's row, 9 y to the side - 0.17.28 read
        // it as move 1 again).
        else if (dy >= 3f || dx > 6f) { row = route.Count(p => p.Y > me.Z - 3f); x = me.X; }
        // Lanes sit 5 y apart (x -705 / -700 / -695 on every board learned so far); half of that either way.
        var path = x < -702.5f ? "L" : x > -697.5f ? "R" : "";
        var move = row + 1;
        // A middle lane that covers two moves (one space where the side lanes have two): every move after it is one more.
        foreach (var (t, at) in MiddleSkips)
            if (t == territory && move > at && at - 1 < route.Length && MathF.Abs(route[at - 1].X + 700f) < 2.5f) move++;
        if (!Boards.TryGetValue(territory, out var moves)) return (move, path, new());
        // The middle of a three-lane move: "M" where the move lists middle-lane enemies.
        if (path == "" && moves.TryGetValue(move, out var m0) && m0.Any(f => f.Path == "M")) path = "M";
        if (!moves.TryGetValue(move, out var foes)) return (move, path, new());
        return (move, path, foes.Where(f => f.Path == "" || path == "" || f.Path == path).ToList());
    }
}
