# Second Master's Board (Crucible of the Unbroken)

The fifth and last board. Beastmaster Helper 0.17.27 has its data. First run 2026-12-22 (0.17.28): move 1 won, then
the explorer couldn't find move 2 and stood until the 120-minute timer ran out; 0.17.29 fixes that (below).

| | |
|---|---|
| Territory | 1343 (confirmed: the game's TerritoryType sheet, f1x5, and the first run) |
| Moves | 14 (13 by the middle lane of the last fork) |
| Sync | rank 25 (recommended 21), item level 135, 120 minutes, roster of 15 |
| Unlock | First Master's Board cleared, then the quest Mastery Rematch |
| Boss | Lauda the Spellcleaver (and Guttler's moves in the same fight) |

Sources (read 2026-12-20): FFXIV Wiki, *Second Master's Board* and its *Moves 1-7* / *Moves 8-14* pages (the
pages are longer than could be read: moves 5-7 and the right side of move 13 are missing); Icy Veins' Crucible
guide (Flauros to the Drake, plus the board's route and 15 beasts; the rest of the page couldn't be read);
Gamer Escape's board page (space types for moves 4-6); BossMod Reborn's `05SecondMasterBoard` scripts
(BSD-3, see THIRD_PARTY_NOTICES) for every fight's adds, kill order, kinship and mechanics; the Daedalus
plugin's release notes (fork preferences).

## Route

| Move | Left | Middle | Right |
|---|---|---|---|
| 1 | Enemy: Flauros | | |
| 2 | Elite: Mindflayer | | Shop |
| 3 | Campsite | Treasure | Random: Boogyman or treasure |
| 4 | Random: Atomos or shop | Enemy: Drake [Assumption] | Treasure |
| 5 | Elite: Durga [Assumption] | | |
| 6 | Campsite | | |
| 7 | Random: Medusa on one side [Assumption: side unknown] | | ? |
| 8 | Treasure | | Treasure |
| 9 | Elite: Chimera | | Enemy: Sphinx |
| 10 | Enemy: Gigantis | | |
| 11 | Shop | | |
| 12 | Random: moogles or treasure | Campsite (one space for moves 12 and 13) | Treasure |
| 13 | Random elite: Behemoth, or shop | | King Ahriman [Assumption] |
| 14 | Boss: Lauda | | |

[Assumption] The forks are moves 2, 3-4, 7-9 and 12-13, with each lane carrying through its fork. That's read
from which spaces the pages list, not from a map; it fits Icy Veins' "four forks" and Daedalus' "avoid any lane
that can only lead into the Drake" (the middle of 3-4).

**Route (Icy Veins, the owner's pick 2026-12-20):** right, left, right, straight - the most consistent path, the
fewest elites, a camp before the boss. As lanes: right at move 2 (shop), left at moves 3-4 (campsite, then Atomos
or a shop), right at moves 7-9 (treasure, Sphinx), middle at the last fork (campsite).

**No walking by hand (0.17.27):** on a board it hasn't learned, the runner finds the spaces itself. For each move
it walks forward along the planned lane in 1.5 y steps (6-12 y past the last space) until the space marker appears
under you, lets the space's event run, and moves on; an empty lane sends it back to try the next (the lane you're
in, the centre, the others). Every step is logged ("Explore: ..."). If no lane has a space it stops and says so,
and walking on by hand still teaches it the rest. After one clear it walks the learned route like any other board.

**What the first run showed (2026-12-22):** space 1 (Flauros) is at (-700, -9); the move-2 shop (the right lane) is
at (-691, -9), in the same row 9 y to the side, not ahead. The way forward-right from space 1 is blocked (the
character stood at about (-698.4, -10.9) for 90 minutes walking at (-695, -15)). 0.17.29's explorer tries the plan's
side of the row first, gives up on a blocked point after 3 s, logs every point, and keeps both spaces of a row.
Where moves 3-14 sit is still unknown.

**First clear (2026-12-23, 0.17.29, with a few hand steps):** 0 KOs. Move 10 (Gigantis) is at (-700, -54), straight
across the row from the Sphinx at (-682, -54); 0.17.29 never tried that point and went diagonally. Durga's four
Spinner-rooks spawn in the corners; the last, at (105, 15), went untargeted for 24 s while it charged Durga, and
Atomic Ray then took about 3,000 HP. Fixed in 0.17.30. Also seen, not fixed yet: Confused in the Drake fight, the
final boss petrified you twice, two familiars KO'd.

### The Sphinx's riddles

- **Numeric Riddle:** a debuff (all evens / odds / primes / threes) says which numbered squares are safe;
  BossMod's AI walks you onto one.
- **Mnemonic Riddle:** the Sphinx names a kin (cloud, scales, beast, water) in a message to the duty; markers
  appear by its Dodo, Puk, Opo-opo and Pugil Pieces, and you interact with the one by the named beast.
  **The helper's own solver** (0.17.27) reads that message itself (director update 0x80000027: 3 cloud = Dodo,
  4 scales = Puk, 5 beast = Opo-opo, 6 water = Pugil, 32 = pick now, 7 solved, 8 failed - the codes as BossMod
  Reborn's script decodes them) and takes the marker nearest the named beast. BossMod's own pick (IPC
  `BossMod.Hints.InteractWithTargetOID`) is the cross-check and the fallback; if they disagree, the solver wins and
  the log says so. Then the helper stops retargeting and pauses Combat Pilot, walks there itself if BossMod's AI
  hasn't got you closer in 3 s, interacts within 3 y, and logs the markers (with the beast each sits by), the
  kin, both picks, every interact and solved / failed. Every director update on the boards goes to the log too.

## Fights

"Scripted" = BossMod Reborn has a module for it (it does the dodging). Kill order is BossMod's, and the helper
now follows it (0.17.27 seeds the names into its priority list).

| Move | Fight | Weak | Kinship (BossMod) | Kill order / rules | What kills | Scripted |
|---|---|---|---|---|---|---|
| 1 | Flauros + Lightning Sprites | Earth | Ash: Erratic Blaster's paralysis | sprites as they come | Erratic Blaster (paralysing tank buster), Charged Lightning (half the arena), Electric Shock (16 y) | yes |
| 2L | Mindflayer + Myconids | Slashing (Myconid: Water) | Ash: Void Paralyze III | Myconids **only inside the water puddles** (helper rule) | Void Thunder III buster + cross, Void Paralyze III, orb lines | yes |
| 3R | Boogyman + Bomb, Deepeye, Light Sprite | Ice (adds: Wind) | Vile (Swing Round), Ash (blind) | Bomb, Deepeye, Light Sprite, boss | bombs' Self-destruct, Deepeye's gaze (petrify), Veil of Darkness hides the adds | yes |
| 4L | Atomos + gremlins, flans, Vodoriga, Dahak | Blunt | Vile (Shockwave, Water III) | Bavarois, Pudding, Flan, Dahak, Red Gremlin, Gremlin, Vodoriga, Atomos | Bavarois' death knockback + puddles, Forsaken Fount orbs | yes |
| 4M | Drake + Barbmole, Morpho, Abaddon | Wind (Barbmole Fire, Morpho Blunt, Abaddon Water) | Wave: Blaze Spikes | never hit the Drake under Blaze Spikes or the Barbmole under Needles Out; Morpho before Abaddon | Mangling Fang (buster), Burning Cyclone, Ball of Fire rings | yes |
| 5 | Durga + Spinner-rooks | Fire (Spinner-rook Blunt) | Vile: Thermobaric Charge (40 y knockback) | Spinner-rooks, Durga | Atomic Ray (raidwide your familiar can't cover - the helper heals first below 70%), missiles | yes |
| 7 (random) | Medusa + Lamias, Cyclopes | Piercing (Cyclops none) | Soul: the Lamias' Raise | Lamias; a petrified Cyclops dies to one hit (helper rule: first); Medusa | Petrifying Regard / Passion (petrified = dead), Cyclops' arena-wide circles | yes |
| 9L | Chimera | Water | Ash: poison, frostbite, paralysis | one target | Toxic Tantrum, the three breaths, Ram's Keeper bait | yes |
| 9R | Sphinx + Dodo/Pugil/Puk/Opo-opo pieces | Slashing | - | the animals, then the Sphinx (pointless under Vulnerability Down); memory riddle: BossMod's marker, helper interacts | Numeric riddle squares, Banish shapes | yes (riddles) |
| 10 | Gigantis + Cyclops, two slimes | none (slimes: Earth / Wind) | Soul: Camaraderie, Rupture | Cyclops, slimes, small slimes, boss | Smashing Stamp lines, Gigantic Rage, towers | yes |
| 12L | Swordsmog / Mogbreaker / Kinged Kupocurer (moogles) | Lightning or Blunt | - | adds-first rule | ? | **no** |
| 13L | Behemoth + Giant, Lightning Sprites | Earth | - | adds-first rule | ? | **no** |
| 13R | King Ahriman + Hapalit, Dirty Eye | Ice (Hapalit Wind) | - | Final Hourglass first | Stare (50 y line at you - BossMod says dismiss the familiar), Mortal Gaze, Curtains for Rank 5 | yes |
| 14 | Lauda the Spellcleaver + Thanatos, blades | none (Thanatos Lightning) | Vile: Beastly Aura, Unseen Force, Guttler Glutter | Magicked / Indefatigable Blades, Thanatos (before Infernal Pain ends), Lauda | Thunderbolt (paralysing line buster), Gluttonous Gutting / Goring, Overpowering Point, Molten Metal, Deadly Demesne | yes |

## Beasts

Icy Veins' 15 for this board: Golem, Worm, Ghost, Behemoth, Karlabos, Raptor, Opo-opo, Drake, Mantis, Colibri,
Cu Sith, Gigantoad, Ice Golem, Adamantoise, Geshunpest. The helper's roster now takes all 15 when you have them.

Per fight, Icy Veins: Flauros - Golem, Worm, Ghost (Ghost first for Scouring Ash, then Golem to tank);
Mindflayer - Behemoth, Worm, Colibri; Boogyman - Behemoth, Worm, Geshunpest (Geshunpest first); Atomos -
Behemoth, Worm, Adamantoise; Drake - Behemoth, Gigantoad, ... (cut off). Every other fight's three in
`Elements.Guide` are [Estimate]: from the 15, by weakness (each enemy's wiki page) and kinship.

Ten beasts need a Kornago Gourd (Master's Bestiary): of the 15, **Worm and Drake** (Into the Crucible, level 30)
and **Behemoth, Karlabos, Ice Golem** (A Beastmaster's Path, level 50), plus **Cu Sith** (Strangers in the
Wood). The rest are overworld captures. The helper can't see your bestiary from here: on the first roster read
at Lauda it now logs "the guide's beasts for this board you don't have yet", with where each comes from.

## Prep

- Heavy raidwides (Atomic Ray, Toxic Tantrum, Curtains for Rank 5 and the rest of BossMod's list): the helper
  drinks a potion first when you're under 70%.
- Paralysis resistance (Icy Veins: helps against the last boss; four fights paralyse). The board's shop and
  treasure scores now favour paralysis resistance and antiparalysis serums; the fight helper drinks an
  antiparalysis serum when you or the familiar are paralysed.
- BossMod Reborn: its Crucible scripts for this board were last updated 2026-12-19 (commit b05066e); keep it current.

## What the helper still doesn't do here

- Dismiss the familiar for King Ahriman's Stare.
- Its own dodges for the moogles and the Behemoth Piece (no BossMod script): only the generic "step out of
  any cast's shape" dodge. The route avoids both.
- Aim the Light Sprite's death cone at the hidden Boogyman.
