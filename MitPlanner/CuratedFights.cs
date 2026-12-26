using System.Collections.Generic;

namespace MitPlanner;

/// <summary>Hand-checked tags and head markers for a fight. Applied on top of the cactbot-derived defaults.</summary>
public sealed record CuratedFight(
    IReadOnlyDictionary<string, MechanicType> Tags,
    IReadOnlyDictionary<string, uint>? HeadMarkers = null);

/// <summary>
/// The curated layer. cactbot's triggers only tag what they call out (tank busters, raid-wides,
/// stacks...), so fights here fill gaps and fix mistakes. Add a fight when its defaults are wrong.
/// Order of precedence: your in-game edits > this list > cactbot triggers.
/// </summary>
public static class CuratedFights
{
    public static readonly IReadOnlyDictionary<uint, CuratedFight> ByTerritory = new Dictionary<uint, CuratedFight>
    {
        // The Cinder Drift (Ruby Weapon, normal)
        [897] = new(new Dictionary<string, MechanicType>
        {
            ["Stamp"] = MechanicType.TankBuster,
            ["Ruby Claw"] = MechanicType.TankBuster,
            ["Optimized Ultima"] = MechanicType.Raidwide,
            ["Optimized Ultima Enrage"] = MechanicType.Raidwide,
            ["Outrage"] = MechanicType.Raidwide,
            ["High-Powered Homing Lasers"] = MechanicType.Stack,
            ["Ruby Dynamics"] = MechanicType.Mechanic,
            ["Ruby Ray"] = MechanicType.Mechanic,
            ["Homing Lasers"] = MechanicType.Mechanic,
            ["Liquefaction?/Undermine?"] = MechanicType.Mechanic,
            ["Undermine?/Liquifaction?"] = MechanicType.Mechanic,
            ["Ravensflight"] = MechanicType.Mechanic,
            ["Meteor Stream"] = MechanicType.Mechanic,
            ["Magitek Meteor"] = MechanicType.Mechanic,
            ["Bradamante"] = MechanicType.Mechanic,
        }),

        // Castrum Marinum (Emerald Weapon, normal)
        // Tank busters: Emerald Shot (cast on the tank), Divide Et Impera (head marker 00DA on the tank).
        [934] = new(new Dictionary<string, MechanicType>
        {
            ["Emerald Shot"] = MechanicType.TankBuster,
            ["Divide Et Impera"] = MechanicType.TankBuster,
            ["Optimized Ultima"] = MechanicType.Raidwide,
            ["Magitek Magnetism"] = MechanicType.Mechanic,
            ["Emerald Crusher"] = MechanicType.Mechanic,
            ["Split"] = MechanicType.Mechanic,
            ["Sidescathe"] = MechanicType.Mechanic,
            ["Primus Terminus Est"] = MechanicType.Mechanic,
            ["Secundus Terminus Est"] = MechanicType.Mechanic,
            ["Tertius Terminus Est"] = MechanicType.Mechanic,
            ["Legio Phantasmatis"] = MechanicType.Mechanic,
        },
        new Dictionary<string, uint>
        {
            ["Divide Et Impera"] = 0x00DA,
        }),

        // The Cloud Deck (Diamond Weapon, normal). Auri Doomstead is cast on the tank (x2 in phase 2).
        [950] = new(new Dictionary<string, MechanicType>
        {
            ["Auri Doomstead"] = MechanicType.TankBuster,
            ["Diamond Rain"] = MechanicType.Raidwide,
            ["Outrage"] = MechanicType.Raidwide,
            ["Diamond Flash"] = MechanicType.Stack,
            ["Homing Laser"] = MechanicType.Mechanic,
            ["Auri Cyclone 1"] = MechanicType.Mechanic,
            ["Vertical Cleave"] = MechanicType.Mechanic,
            ["Claw Swipe"] = MechanicType.Mechanic,
            ["Adamant Purge"] = MechanicType.Mechanic,
            ["Photon Burst"] = MechanicType.Mechanic,
            ["Diamond Shrapnel"] = MechanicType.Mechanic,
        }),

        // ---- From Combat Recorder logs, 2026-11-04 (one run each; review with more runs).
        // Each: what cactbot left untagged or mis-tagged, and what the log showed it doing.

        // The Lunar Subterrane: Antipodal Assault hit all 4 for ~35% (line stack); Void Dark II spreads
        // hit ~3.7 of 4 for ~28% at once (party mit helps; cactbot: mechanic).
        [1164] = new(new Dictionary<string, MechanicType>
        {
            ["Antipodal Assault"] = MechanicType.Stack,
            ["Void Dark II (spread)"] = MechanicType.Raidwide,
        }),

        // Alexandria: Amalgamight cast on the tank for ~29%; Light of Salvation hit all 4 for ~37%;
        // Quarantine (3 of 4, ~40%) and Overexposure (all 4, ~17%) are stacks.
        [1199] = new(new Dictionary<string, MechanicType>
        {
            ["Amalgamight"] = MechanicType.TankBuster,
            ["Light of Salvation"] = MechanicType.Raidwide,
            ["Quarantine"] = MechanicType.Stack,
            ["Overexposure"] = MechanicType.Stack,
        }),

        // Alexander - The Burden of the Son (A8N): J Kick all 8 for ~34%, Mind Blast all 8 for ~16%,
        // Long Needle a stack (6 of 8, ~27%).
        [523] = new(new Dictionary<string, MechanicType>
        {
            ["J Kick"] = MechanicType.Raidwide,
            ["Mind Blast"] = MechanicType.Raidwide,
            ["Long Needle"] = MechanicType.Stack,
        }),

        // AAC Heavyweight M2 (normal): Hot Impact hit both tanks (11-19%); Deep Impact cast on one tank;
        // Pyrotation hit all 8 for ~16%.
        [1322] = new(new Dictionary<string, MechanicType>
        {
            ["Hot Impact"] = MechanicType.SharedTankBuster,
            ["Deep Impact"] = MechanicType.TankBuster,
            ["Pyrotation"] = MechanicType.Raidwide,
        }),

        // ---- Current tier (patch 7.55), Dec 2026. cactbot calls most of these busters from a head marker,
        // which the bundle can't tie to a timeline line, so the first pull had no buster plan at all.
        // Sources: cactbot's trigger files (ui/raidboss/data/07-dt, Apache-2.0) and BossMod Reborn's
        // modules (BossMod/Modules/Dawntrail, BSD-3), both read 2026-12-20. Labels are cactbot's timeline
        // labels. Each [Assumption] is a reading of those sources, not yet seen in our own logs.

        // AAC Heavyweight M1 (Savage), Vamp Fatale. Hardcore: cactbot "R9S Headmarker Tankbuster" (01D4, tank cleave
        // on you), BMR Hardcore "Tankbuster spread", one bait on each tank (public kills: two tanks hit every time). Raid-wides from
        // BMR's Raidwide states.
        [1321] = new(new Dictionary<string, MechanicType>
        {
            ["Hardcore"] = MechanicType.SharedTankBuster,
            ["Sadistic Screech"] = MechanicType.Raidwide,
            ["Crowd Kill"] = MechanicType.Raidwide,
            ["Insatiable Thirst"] = MechanicType.Raidwide,
            ["Finale Fatale"] = MechanicType.Raidwide,
        }),

        // AAC Heavyweight M2 (Savage), The Xtremes. Hot Impact: cactbot sharedTankBuster (marker 0103), BMR
        // CastSharedTankbuster. Deep Impact: BMR "Baited tankbuster cleave" on one tank. Xtreme Spectacular (big):
        // BMR "Raidwides" after the untargetable phase [Assumption].
        [1323] = new(new Dictionary<string, MechanicType>
        {
            ["Hot Impact"] = MechanicType.SharedTankBuster,
            ["Deep Impact (damage)"] = MechanicType.TankBuster,
            ["Xtreme Spectacular (big)"] = MechanicType.Raidwide,
        }),

        // AAC Heavyweight M3 (Savage), The Tyrant. Raw Steel: cactbot "Raw Steel Trophy Axe/Scythe" call the axe
        // "Tanks Stack" and the scythe "Tank Cleaves" (one on each tank), so both tanks take each. One and Only:
        // cactbot bigAoe (B429).
        [1325] = new(new Dictionary<string, MechanicType>
        {
            ["Raw Steel (Axe)"] = MechanicType.SharedTankBuster,
            ["Raw Steel (Axe)?"] = MechanicType.SharedTankBuster,
            ["Raw Steel x2 (Scythe)"] = MechanicType.SharedTankBuster,
            ["Raw Steel x2 (Scythe)?"] = MechanicType.SharedTankBuster,
            ["One and Only"] = MechanicType.Raidwide,
        }),

        // AAC Heavyweight M4 (Savage), Lindwurm. Visceral Burst: cactbot "R12S Tankbuster" (marker 0158), BMR icon
        // "VisceralBurst tank buster icon"; both tanks at once (public kills). Double Sobat 1: cactbot "shared
        // half-room cleave on tank" (marker 0256, sharedTankBuster), BMR "Half-room buster". Double Sobat 2 is the
        // random-turn follow-up everyone gets behind (cactbot "R12S Double Sobat 2"), not a buster; its line syncs on
        // the Esoteric Finisher cast, which would tag it as one. Esoteric Finisher: cactbot "hits two highest emnity
        // targets" (tankBusterCleaves), BMR "Double tankbuster". Lindwurm's Meteor: BMR Raidwide.
        // Twisted Vision (BBE2) and Netherwrath (B52E/B52F): cactbot calls the stack that follows on them, but the casts
        // themselves never deal damage in 97 public kills; planned as stacks, they took mits from real hits. What follows
        // Netherwrath (Timeless Spite, 1.2 s later) has its own line and hit size.
        [1327] = new(new Dictionary<string, MechanicType>
        {
            ["Visceral Burst x2"] = MechanicType.SharedTankBuster,
            ["Double Sobat 1"] = MechanicType.SharedTankBuster,
            ["Double Sobat 2"] = MechanicType.Mechanic,
            ["Esoteric Finisher"] = MechanicType.SharedTankBuster,
            ["Lindwurm's Meteor"] = MechanicType.Raidwide,
            ["Twisted Vision 1"] = MechanicType.Mechanic,
            ["Twisted Vision 2"] = MechanicType.Mechanic,
            ["Twisted Vision 3"] = MechanicType.Mechanic,
            ["Twisted Vision 4"] = MechanicType.Mechanic,
            ["Twisted Vision 5"] = MechanicType.Mechanic,
            ["Twisted Vision 6"] = MechanicType.Mechanic,
            ["Twisted Vision 7"] = MechanicType.Mechanic,
            ["Twisted Vision 8"] = MechanicType.Mechanic,
            ["Netherwrath Near/Netherwrath Far"] = MechanicType.Mechanic,
        }),

        // Dancing Mad (Ultimate). Light of Judgment hits everyone (BMR RaidwideCast, range 100; cactbot bigAoe).
        // cactbot's buster warning for the Hyperdrives that follow fires on this cast, which tagged it a buster.
        [1363] = new(new Dictionary<string, MechanicType>
        {
            ["Light of Judgment"] = MechanicType.Raidwide,
        }),

        // The Unmaking (Extreme), Enuo. Weight of Nothing (cactbot tankCleave on the targeted tank) is already tagged.

        // Hell on Rails (Extreme), Doomtrain. Lightning Burst: cactbot "Car3/Car4 Tankbuster" (marker 0157), BMR
        // BaitAwayIcon "Tankbusters", one on each tank. Aetherial Ray: a cone at each tank at the same moment (both tanks hit
        // in 78 of 79 casts in the public kills, about 90% of max HP each). Dead Man's
        // Express / Windpipe are the knockback / draw-in (cactbot "Car1" trigger), not busters: the bundle's buster tag
        // there would spend Big on them. Runaway Train / Unlimited Express / Shockwave: BMR Raidwide.
        [1308] = new(new Dictionary<string, MechanicType>
        {
            ["Lightning Burst"] = MechanicType.SharedTankBuster,
            ["Aetherial Ray"] = MechanicType.SharedTankBuster,
            ["Dead Man's Express/Dead Man's Windpipe"] = MechanicType.Mechanic,
            ["Dead Man's Windpipe/Dead Man's Express"] = MechanicType.Mechanic,
            ["Unlimited Express"] = MechanicType.Raidwide,
            ["Runaway Train"] = MechanicType.Raidwide,
            ["Shockwave"] = MechanicType.Raidwide,
        }),

        // The Windward Wilds (normal), Guardian Arkveld. Not a tank buster. cactbot's "Guardian Resonance" lines are mostly the
        // wide line that follows a dash (BMR SiegeflightFollowup, 43836 / 45070: dodged) and once the towers (43853 / 43854).
        // The mechanics library matched the name to the large tower and tagged every one of them.
        [1300] = new(new Dictionary<string, MechanicType>
        {
            ["Guardian Resonance"] = MechanicType.Mechanic,
        }),

        // The Windward Wilds (Extreme), Guardian Arkveld. Guardian Resonance: BMR "tankbuster tower",
        // one tower per tank (public kills: both tanks, about 75% of max HP each; the small towers hit the others for 25%). Roar / Forged Fury: BMR Raidwide.
        [1306] = new(new Dictionary<string, MechanicType>
        {
            ["Guardian Resonance"] = MechanicType.SharedTankBuster,
            ["Roar (raidwide)"] = MechanicType.Raidwide,
            ["Forged Fury"] = MechanicType.Raidwide,
        }),

        // The Minstrel's Ballad: Necron's Embrace. Blue Shockwave 1 then 2: BMR TankSwap ("Tankbuster 1", "Tankbuster 2"),
        // one hit on each tank; "If I'm targeted" decides who mits which.
        [1296] = new(new Dictionary<string, MechanicType>
        {
            ["Blue Shockwave 1"] = MechanicType.TankBuster,
            ["Blue Shockwave 2"] = MechanicType.TankBuster,
        }),

        // Recollection (Extreme), Zelenia. Specter of the Lost: BMR TankbusterTether "Tankbusters" (one tether on each
        // tank). Valorous Ascension x3: BMR Raidwide.
        [1271] = new(new Dictionary<string, MechanicType>
        {
            ["Specter of the Lost"] = MechanicType.SharedTankBuster,
            ["Valorous Ascension x3"] = MechanicType.Raidwide,
        }),
    };
}
