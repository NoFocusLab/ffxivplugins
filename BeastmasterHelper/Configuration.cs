using System;
using System.Collections.Generic;
using Dalamud.Configuration;

namespace BeastmasterHelper;

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    /// <summary>Capture is used until the beast is at or below this much HP (the odds go by the HP left), then it's finished off.</summary>
    public int FinishBelowPercent { get; set; } = 10;

    /// <summary>Tries per beast before moving on (a failed capture, or it died first).</summary>
    public int TriesPerBeast { get; set; } = 4;

    /// <summary>Seconds to look around a spot before wandering nearby for the beast.</summary>
    public int SearchSeconds { get; set; } = 20;

    /// <summary>Wander rounds around a spot before giving up on that beast for now.</summary>
    public int WanderRounds { get; set; } = 5;

    /// <summary>When the next beast is above your level, fight nearby mobs for EXP until you can capture it.</summary>
    public bool GrindWhenUnderLevel { get; set; } = true;

    /// <summary>Levelling: fight mobs up to this many levels above you (and down to 5 below).</summary>
    public int GrindLevelsAbove { get; set; } = 2;

    /// <summary>Between fights, rest (stand still) when HP is under this much, until it's back to 95%.</summary>
    public int RestBelowPercent { get; set; } = 70;

    /// <summary>Keep your chocobo companion out while levelling (Gysahl Greens from your bags).</summary>
    public bool ChocoboWhileLevelling { get; set; } = true;

    /// <summary>Crucible fights: swap low familiars, Snarl / Challenge.</summary>
    public bool CrucibleCombat { get; set; } = true;

    /// <summary>Crucible fights: BossMod Reborn's AI moves you (dodging), actions forbidden to it.</summary>
    public bool CrucibleUseBossMod { get; set; } = true;

    /// <summary>Crucible fights: swap the familiar out below this much HP.</summary>
    public int CrucibleSwapBelow { get; set; } = 30;

    /// <summary>Crucible fights: Beast Potions from the item bar (you below this HP %, the familiar 10 below it).</summary>
    public bool CruciblePotions { get; set; } = true;
    /// <summary>Walk out of enemy area attacks in the Crucible (BossMod has no modules there).</summary>
    public bool CrucibleDodge { get; set; } = true;
    /// <summary>You move in Crucible fights: no BossMod AI, no dodging or parry walking; callouts in chat instead.</summary>
    public bool CrucibleManualMovement { get; set; } = true;
    /// <summary>Walk to the wall the Third Board's Tsunami comes from (even when you move yourself).</summary>
    public bool CrucibleTsunami { get; set; } = true;

    public int CruciblePotionBelow { get; set; } = 45;

    /// <summary>Crucible enemies to kill first, by name.</summary>
    public List<string> CruciblePriority { get; set; } = new();

    /// <summary>Bone Bishop has been added once (the owner: easier to kill it first on the First Board).</summary>
    public bool CruciblePrioritySeeded { get; set; }
    public bool CrucibleGolemSeeded { get; set; }
    public bool CrucibleMaster1Seeded { get; set; }
    public bool CrucibleSirenSeeded { get; set; }
    public bool CrucibleMaster1KillOrderSeeded { get; set; }
    public bool CrucibleMorbolBossFirst { get; set; }
    public bool CrucibleAddsV2Seeded { get; set; }
    /// <summary>The Second Master's Board's kill orders have been added to <see cref="CruciblePriority"/> once.</summary>
    public bool CrucibleMaster2Seeded { get; set; }
    /// <summary>Every board run's outcome (the owner, 2026-12-19: "a summary of runs that says how many runs made it to
    /// what step"). Newest last, capped at 1,000.</summary>
    public List<BoardRunRecord> RunHistory { get; set; } = new();
    /// <summary>Before each board run: self-repair equipped gear when any piece is below this %.</summary>
    public int CrucibleRepairBelow { get; set; } = 50;
    /// <summary>Each beast's highest true rank seen (the bestiary at Lauda shows ranks synced to the chosen board).</summary>
    public Dictionary<string, int> BeastRanks { get; set; } = new()
    {
        // Seeded from the roster reads of 2026-12-13..15 (Third Board readings under 15 and Second Board readings
        // under 10 are exact; at the cap, at least that). Updated by every read from here on.
        ["Cu Sith"] = 15, ["Pugil"] = 15, ["Opo-opo"] = 15, ["Coblyn"] = 15, ["Diremite"] = 15,
        ["Megalocrab"] = 14, ["Vulture"] = 14, ["Geshunpest"] = 14,
        ["Squirrel"] = 13, ["Wespe"] = 13, ["Crab"] = 13, ["Adamantoise"] = 13, ["Buffalo"] = 13, ["Raptor"] = 11,
    };

    /// <summary>The First Board boss's adds have been added once (the owner: kill adds first on the last boss).</summary>
    public bool CrucibleBossAddsSeeded { get; set; }

    /// <summary>How many boards to run back to back.</summary>
    public int BoardRuns { get; set; } = 1;

    /// <summary>Roll Need on the end-of-board loot (a solo duty).</summary>
    public bool BoardRollNeed { get; set; } = true;
    /// <summary>Which board to run: 1 First Board, 2 Second Board of the Unbroken.</summary>
    public int BoardNumber { get; set; } = 1;
    /// <summary>Board routes learned by walking a board by hand: territory -> spaces (x, z), start first.</summary>
    public Dictionary<string, List<float[]>> LearnedRoutes { get; set; } = new();
    /// <summary>Learned routes walked to the board's end (only these are used).</summary>
    public HashSet<string> LearnedComplete { get; set; } = new();
    /// <summary>0.17.29's one-time repair has run: partial routes saved under the old one-space-per-row rule dropped,
    /// "cleared" runs that never reached their board's boss turned into timeouts.</summary>
    public bool BoardRepair1729 { get; set; }
    /// <summary>0.17.30's one-time repair has run: the Second Master's route got back its (-700, -54) space.</summary>
    public bool BoardRepair1730 { get; set; }
    /// <summary>Levelling: the strongest beasts carry, the lowest-level ones fill the team.</summary>
    public bool BoardLevelBeasts { get; set; }
    public int BoardCarryCount { get; set; } = 2;
    /// <summary>Levelling roster: this many lowest-rank beasts come along for the EXP.</summary>
    public int BoardWeakCount { get; set; } = 5;
    public List<string> BoardLevellers { get; set; } = new();   // the roster's levellers, last built
    /// <summary>Put the guide's beasts for the chosen board into the roster at Lauda (and so into the fights).</summary>
    public bool BoardGuideRoster { get; set; } = true;
    /// <summary>Buy from the board's shop: the best-scored offers, up to this many per visit.</summary>
    public bool BoardShop { get; set; } = true;
    /// <summary>Item bar slot -> its centre on the bar (x, y from the bar's corner), learned from your clicks.</summary>
    public Dictionary<int, float[]> CrucibleItemSlots { get; set; } = new();
    public int BoardShopMax { get; set; } = 3;

    /// <summary>Write the Crucible's windows to pluginConfigs/BeastmasterHelper/crucible-ui/.</summary>
    public bool RecordCrucibleUi { get; set; } = true;

    /// <summary>Let Combat Pilot fight (grinding, and mobs that attack you) when it's Live on Beastmaster.</summary>
    public bool UseCombatPilot { get; set; } = true;

    /// <summary>Mount for travel (Mount Roulette); fly where you can.</summary>
    public bool AutoMount { get; set; } = true;

    /// <summary>Beasts left out of the route (by monster name).</summary>
    public HashSet<string> Skip { get; set; } = new();

    /// <summary>Mobs never to pull (by name): added when one kills you; removable in Settings.</summary>
    public HashSet<string> AvoidMobs { get; set; } = new();

    /// <summary>The first two (from your deaths before the list existed) have been added once.</summary>
    public bool AvoidSeeded { get; set; }

    /// <summary>Echo what the runner does to chat.</summary>
    public bool ChatFeedback { get; set; } = true;

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}

/// <summary>One board run: when, which board, the furthest move reached, the fight there, how it ended.</summary>
[Serializable]
public sealed class BoardRunRecord
{
    public DateTime At { get; set; }
    public uint Board { get; set; }
    public int Move { get; set; }
    public string Fight { get; set; } = "";
    public string Outcome { get; set; } = ""; // "cleared", "KO", "stopped", "timeout" (the board's timer ran out)
    public int Kos { get; set; }
}
