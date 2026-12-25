# Beastmaster Helper

Levels the Beastmaster limited job by capturing beasts. `/bst` opens the window; `/bst start` / `/bst stop`.

## Capture route
The route is the Beastmaster quests' own levelling tour (from Questionable's notes on *The Wilds Call*):
Ground Squirrel and Lost Lamb first (that quest needs them), then the Middle and Lower La Noscea beasts,
the Central Shroud ones, Western/Central Thanalan and Western La Noscea, about 27 of 50 Bestiary entries and
around level 16 (what *Hearts Aligned* needs). Geshunpest (the crypt in Central Shroud) is at the end.

For each beast that isn't in your Master's Bestiary yet and is at or below your level:
1. **Travel**: teleport to the nearest attuned aetheryte if it's in another zone (or that's faster), wait
   for vnavmesh, mount, fly or ride there.
2. **Find one**: a living one within 60 y that nobody else is fighting, at or below your level (Capture
   doesn't work on higher-level beasts). Not there after 20 s: wander around the spot (5 rounds, then it
   moves on and comes back to it on the next run).
3. **Capture fight**: Combat Pilot is paused for it (its familiar loop and combo finishers would kill the
   beast first). Capture can't kill, so the helper uses nothing but Capture, from 10 y (out of auto-attack
   reach), until the beast is at or below 10% HP: the odds go by the HP left when Capture lands. Then it
   finishes the beast: the capture is decided when it dies. Only higher-level ones about: it levels first.
4. **Check**: the Bestiary's count going up means it worked; otherwise it tries another (4 tries).

When every beast left is above your level, it goes to the lowest one's area and fights mobs at or below your
level until you get there (Combat Pilot fights if it's Live on Beastmaster; otherwise the axe combo).
Mobs that attack you on the way are dealt with the same way.

## Notes
- **Stop Questionable** while it runs: both move you. Start Questionable again for the next quest step.
- A **familiar** that's out keeps attacking, so it can still kill a beast before Capture. If that happens a
  lot, use Parting Blow to send it off before a capture fight (to be automated).
- Spots: Teamcraft's monster spawns; Central Shroud and the Horizon Cactuars (the Sabotender beast) from Icy
  Veins' bestiary (Teamcraft has none there); the rest of the overworld beasts up to 45 (Giant Tortoise, Mossless
  Goobbue, Master Coeurl, Sandstone Golem, Apkallu, Stroper, Colibri, Lake Cobra, plus second spots for Wespe,
  Opo-opo and Vulture) from the FFXIV Wiki's Master's Bestiary. [Assumption] the Rothlyt Pelican counts as Ziz.
- **Board runner** (`/bst board`, or "Run the First Board"): talks to Lauda, picks the First Board, Challenge
  This Board, Commence; on the board walks the recorded route (enemy, enemy, campsite, enemy, treasure, elite,
  campsite, shop, boss); for each fight picks three beasts by the stat the enemies resist less (their Phys./
  Mag. Resistance stars) times HP left and presses Commence Battle; takes all loot; picks the treasure that
  does most for staying alive; rests the two beasts missing the most HP; leaves the shop for now; skips the
  boss cutscene; Continue and Leave on the results.
- **Board runs**: set how many boards to run back to back (1-20); after Leave it goes back to Lauda for the
  next one. End-of-board loot gets Need (a solo duty).
- **Crucible items in fights** (read off the item bar's icons against the XBMItem sheet): Beast Potions (you
  under 45%, the familiar under 35%), Crucible Ash (you and the familiar both under 60%), a Fang when 3+
  enemies are bunched within 12 y, Crucible Tannin on the familiar at the start of a big fight, a Soul Serum
  when poisoned. The familiar is summoned before walking in; a boss's adds are killed before it.
- **Crucible of the Unbroken** (fights, first part): in a Crucible arena, BossMod Reborn's AI moves you
  (`/bmrai on`, `forbidactions on`, `followtarget on`; off when you leave), Combat Pilot fights, and the
  helper swaps a familiar below 30% HP for another Battlehorn, uses Snarl when you're being hit and the
  familiar is healthy, and Challenge when the familiar is low and you aren't. You pick the board spaces for
  now; the Crucible's windows are written to `pluginConfigs/BeastmasterHelper/crucible-ui/` so the board
  runner can be built from their real layouts.
- **Tablitaurs, last one standing** (0.17.28): once one Tablitaur is dead, the survivor's raidwides can't be
  dodged, so the helper holds BossMod's movement (its Endless Swing / Swipes zones can outlive the enrage) and walks
  you into melee, dodging real casts itself; a swing that's really going is still respected.
- **Second Master's Board** (0.17.27; first run 2026-12-22 won move 1, then the explorer stuck - fixed in 0.17.29): its moves, enemies, weaknesses, guide beasts (Icy Veins' 15)
  and kinships, BossMod Reborn's kill order for every fight (Myconids only in the water puddles, nothing hit under
  Blaze Spikes / Needles Out, a petrified enemy first), its two new arenas, paralysis cures, and a 13-space route
  through the middle lane of the last fork. The Sphinx's memory riddle is solved by the helper itself. A board
  with no route yet is found by the runner (it walks each move's planned lane until the space appears under you):
  no walking by hand. The guide's beasts you don't have are named in the log, with where to get them. Notes:
  `docs/crucible/second-masters-board.md`.
- **Board explorer and watchdog** (0.17.29, from the Second Master's Board's first run): the explorer also looks
  beside the last space in its row (that board's move-2 shop is 9 y to the right of space 1, not ahead of it), gives
  up on a point when you stop getting closer (3 s) and tries the next, and logs every point it tries (where, where
  you are, the distance left, why it ended). A row can hold two spaces of one learned route. A stall watchdog gives
  up on whatever hasn't moved for 45 s, and stops the run (with a chat line) after three in a row, so a run never
  stands still until the board's timer ends. A run that ends alive without beating the boss is recorded as a
  timeout, not a clear. Battlehorns (1 s cast) are pressed standing still: BossMod's AI is held for the cast when
  nothing seen is aimed at you (the Worm took 14 presses on 2026-12-22, each cut off by a dodge step).
- **Adds and walking fixes** (0.17.30, from the Second Master's Board's first clear, 2026-12-23): an add in a far
  corner (up to 70 y, was 50) still counts, and with no target and something up the helper takes one at once
  (the last Spinner-rook charged Durga untouched for 24 s). The explorer walks along the row up to 18 y and to the
  row's centre line, towards the centre first when there's no plan (move 10's space was straight across). A learned
  space that can't be reached in 8 s cuts the route back to where you are and explores the rest. The saved Second
  Master's route gets its missing (-700, -54) space back on update. The same walk isn't re-asked of vnavmesh while
  it's still going (its log lines filled dalamud.log).
- **Quest drills**: job-quest steps on the striking dummy that Questionable doesn't do. "Master of the Lhu…"
  (Quelling Wave and Soul Crush): for each, it summons a familiar of the right class from whichever
  Battlehorn has it (Wavekin: Pugil or Megalocrab; Soulkin: Coblyn), uses Borrow for its kinship, then Beast
  Mode, which has turned into Quelling Wave / Soul Crush. Borrow has a 30 s recast, so the second step waits. The beasts have to
  be assigned to Battlehorns in the Master's Bestiary first.
- **Levelling**: when the next beast is above your level, it levels at the spot for your level from
  `Data/GrindSpots.json` (built by `tools/build_grind_spots.py` from Teamcraft's spawn data: for each level, the
  ARR overworld patch with the most mobs 0-3 levels below it and few above), moving on as you level.
- Not on the route: beasts from dungeons, trials and raids (they need a gourd from a level 30, 40 or 50 quest)
  and Cu Sith (a quest reward).
- [Assumption] the game's Bestiary check takes the Bestiary entry number; the window shows Cu Sith (entry 1,
  the starting beast) as a check. The capture itself is confirmed by the Bestiary count going up either way.
- Requires vnavmesh. Combat Pilot (Live on Beastmaster) is optional.
