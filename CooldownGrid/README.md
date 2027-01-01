# Cooldown Grid

Pick any of your job's cooldown abilities and sort them into groups. Each group
is its own window: a grid of ability icons showing seconds remaining and charges.
**Click an icon to use the ability**, the same as pressing it on a hotbar.

Commands: `/cdgrid` (settings), `/cdgrid lock`, `/cdgrid unlock`, `/cdgrid show`, `/cdgrid hide`.

## Setup
1. `/cdgrid` > **Abilities**: every off-GCD ability with a cooldown that your
   current job can use at your level. Set each one's group, or leave it Hidden.
   Use the arrows to reorder within a group.
2. **Groups**: four defaults (Defensive (self), Defensive (group), Support,
   **OT Sent Mits**) plus any you add. Icons in OT Sent Mits cast on the other
   tank in your party without targeting them (any group can do this: "Cast on
   the other tank"). Each window has its own columns, icon size, lock, title bar and
   background settings.
3. **Send** column: abilities the game lets you cast on a party member get a
   Send box. Ticking it also shows the ability in **OT Sent Mits**, where
   clicking casts it on the other tank. Self-only abilities (Guardian, Rampart,
   ...) have no Send box.
4. Settings are saved **per job**. Every tank starts with a layout (use
   "Reset this job to the starter layout" to apply it to a job you've already set up):

| | Defensive (self) | Defensive (group) | OT Sent Mits |
|---|---|---|---|
| PLD | Rampart, Sentinel/Guardian, Bulwark, (Holy) Sheltron, Hallowed Ground | Reprisal, Divine Veil, Passage of Arms | Intervention, Shirk |
| WAR | Rampart, Vengeance/Damnation, Thrill of Battle, Raw Intuition/Bloodwhetting, Equilibrium, Holmgang | Reprisal, Shake It Off | Nascent Flash, Shirk |
| DRK | Rampart, Shadow Wall/Shadowed Vigil, Oblation, Dark Mind, The Blackest Night, Living Dead | Reprisal, Dark Missionary | The Blackest Night, Shirk |
| GNB | Rampart, Nebula/Great Nebula, Camouflage, Heart of Stone/Corundum, Aurora, Superbolide | Reprisal, Heart of Light | Heart of Corundum, Shirk |

   Support for tanks: Provoke, Interject, Low Blow, Arm's Length, Sprint,
   Limit Break. Shirk lives in OT Sent Mits: it always goes to the other tank,
   whichever group you put it in (0.4.1 moves it there in existing layouts).

**DPS** start with self-heals in **Defensive (self)**, party mitigations in **Defensive (group)**, and Sprint and
Limit Break (plus Arm's Length for melee and physical ranged) in Support. 0.13.0 adds any of the self-heals,
mitigations and Arm's Length you haven't placed to jobs you've already set up.

| | Defensive (self) | Defensive (group) |
|---|---|---|
| MNK | Riddle of Earth, Second Wind, Bloodbath | Feint |
| SAM | Third Eye/Tengentsu, Second Wind, Bloodbath | Feint |
| RPR | Arcane Crest, Second Wind, Bloodbath | Feint |
| DRG, NIN, VPR | Second Wind, Bloodbath | Feint |
| BRD | Second Wind | Troubadour |
| MCH | Second Wind | Tactician, Dismantle |
| DNC | Curing Waltz, Second Wind | Shield Samba |
| BLM, SMN | | Addle |
| RDM | | Addle, Magick Barrier |
| PCT | | Addle, Tempera Coat, Tempera Grassa |

Crafters, gatherers and Blue Mage start with Sprint + Limit Break in Support.

**Healers** (WHM, SCH, AST, SGE) start with a **Tank** group: clicking casts on the tank
who's tanking (the one enemies are attacking), no targeting needed.

| | Tank | Defensive (group) |
|---|---|---|
| WHM | Divine Benison, Aquaveil, Tetragrammaton, Benediction, Regen | Temperance, Plenary Indulgence, Asylum, Liturgy of the Bell |
| SCH | Protraction, Excogitation, Lustrate, Aetherpact | Sacred Soil, Expedient, Fey Illumination, Indomitability, Whispering Dawn, Seraph, Seraphism |
| AST | Essential Dignity, Celestial Intersection, Exaltation, Synastry, Aspected Benefic | Neutral Sect, Collective Unconscious, Earthly Star, Horoscope, Macrocosmos, Celestial Opposition |
| SGE | Kardia, Taurochole, Druochole, Haima, Krasis | Kerachole, Holos, Panhaima, Physis II, Ixochole, Philosophia |

Support: job buffs plus Swiftcast, Lucid Dreaming, Surecast, Rescue, Sprint, Limit Break.
Regen and Aspected Benefic are GCD spells, on the grid only as upkeep reminders.

## Alerts (in combat; Display tab)
Icons pulse gold when they're due:
- **Tank group**, a few seconds (default 5) before a tank buster.
- **Defensive (group)**, before a raidwide or stack (tanks too: Reprisal, Divine Veil...).
- **Regen / Aspected Benefic / Kardia** while yours isn't on the tank.
Buster/raidwide timing comes from Mit Planner's timeline (0.9.7+), or BossMod's when Mit
Planner has none for the fight.

## Plugins button
A small floating **Plugins** button (Display tab: show, only during cutscenes, lock) that stays up during cutscenes.
Click it for a menu: the plugin installer (installed plugins, updates, browse), Dalamud settings, and every loaded
plugin's window or settings, so you don't need its text command. Right-click it for Cooldown Grid's settings.
Cooldown Grid opts out of Dalamud's cutscene hiding for this; the cooldown grids still hide during cutscenes. Other
plugins' windows opened from it follow Dalamud's "Hide plugin UI during cutscenes" setting (Look & Feel tab).

## How the icons read
- Dark with a number: on cooldown (for charge abilities: out of charges; the
  number is time to the next charge).
- Faint red: off cooldown but the game would reject it right now (no target, out
  of range, wrong state). Can be turned off under Display.
- Yellow number bottom-right: current charges (for Limit Break: filled bars).

## Notes
- The ability list comes from game data, so every combat job works.
- Targeting works like a hotbar: self abilities hit you; targeted ones
  (Provoke, Interject...) use your current target. Exceptions: anything in OT
  Sent Mits, and Shirk anywhere, go to the other tank in the party.
- Not yet included: items (potions) and other non-action buttons.

## Unverified (needs an in-game check)
- Plugins button: Dalamud's own installer and settings windows showing during a cutscene.
- Starter-layout action IDs are from memory. A wrong ID just won't show up; tell
  me which ability is missing.
- Clicking should behave exactly like a hotbar press, including targeting.

## Combat Pilot

A sixth default group, **Offense**, shows the damage abilities Combat Pilot lists for your current job
(from its job files), so ability icons and timers live in one place. When Combat Pilot is flying Live,
a click in any group is handed to it and woven into its plan at the next slot it fits (blue border
while queued); actions Combat Pilot doesn't know (mitigation, Sprint, Limit Break) still go straight
to the game. Without Combat Pilot, the Offense group stays empty and hidden.

## Heal Board (healers)

One window for healing: party bars and every heal you use, built for a controller. It shows for
WHM, SCH, AST and SGE (and Conjurer). The game's party list stays as it is; place the board wherever you like, over it included.

**Layout**
- **Tanks** box on top: the tank who's tanking first, then the other tank. Large bars.
- **Party** box: everyone else, you included, smaller bars.
- Each bar: job and name, HP %, shield as a light strip along the bottom of the bar, small icons for
  the mits, shields and HoTs on them (yours first), greyed when dead, faded when far away or not nearby.
- A yellow outline marks who **Lowest** picks right now (also written at the top), a blue outline the
  **selected** person.
- Your heals as buttons underneath, with cooldowns and charges. Ground heals carry a small letter for
  where they go: **S** on you, **T** on the tank, **C** arena centre.

**Casting**
- **Mouse:** plain left-click on a bar casts the heal Combat Pilot's heal rules pick for that person
  (off-GCD heal when they're under its line, else a GCD heal, else the first ready GCD heal; hover to see it),
  (it skips a cooldown or gauge Mit Planner's plan needs before it would be back, unless they're under 30% with no other off-GCD heal; the heal buttons and your fixed heals don't),
  right-click your right-click heal (Heal Board tab). Clicking also selects them. Left-click a button casts it on the
  selected person (single-target heals), on the party (party heals), or at its spot (ground heals).
  Right-click a ground-heal button to change its spot.
- **Clicks are held:** a heal clicked during a cast or while the GCD rolls waits up to 5 s for the first slot it fits, with
  its target ("Next: ..." at the top). The last click counts. With Combat Pilot (0.44+) Live, it goes ahead of Combat
  Pilot's own choice. A heal on a cooldown longer than that isn't held.
- **Controller:** put these in macros on your cross hotbar:
  - `/healboard cast <action> <target>`: target is `tank`, `ot`, `lowest`, `selected` or `self`
    (ground heals also take `centre`). No target = the selected person, or a ground heal's own spot.
  - `/healboard heal <target>`: the same smart pick as a left-click, on `tank`, `ot`, `lowest`, `selected` or `self`.
  - `/healboard select next` / `prev` / `tank` / `ot` / `lowest` / `self` / `none`
  - `/healboard on` / `off`
- Action names ignore spaces and case, so `Cure II`, `cure ii` and `cureii` all work. An action ID works too.
- **Lowest** = the lowest HP % among living party members in range of that heal; a tank wins when
  within 5 points of the lowest.
- Sage: Eukrasian Diagnosis/Prognosis press Eukrasia first, then the heal, on the same target.
- Ground heals at **arena centre** use BossMod Reborn's centre, or the centre you saved in Mit Planner
  for that zone; if neither knows it, they go on the tank and the tooltip says so.

| | Left-click | Right-click | Example macros |
|---|---|---|---|
| WHM | Cure II | Afflatus Solace | `/healboard cast Cure II lowest`, `/healboard cast Tetragrammaton tank` |
| SCH | Adloquium | Lustrate | `/healboard cast Adloquium selected`, `/healboard cast Sacred Soil centre` |
| AST | Benefic II | Essential Dignity | `/healboard cast Essential Dignity lowest`, `/healboard cast Earthly Star centre` |
| SGE | Eukrasian Diagnosis | Druochole | `/healboard cast Druochole lowest`, `/healboard cast Eukrasian Diagnosis tank` |

A selection macro pair for the d-pad side: `/healboard select next` and `/healboard cast Cure II selected`.

**Incoming damage** (look-ahead slider on the Heal Board tab, 2-14 s, default 7):
- The part of each HP bar expected to go in that time is shaded dark red; the bar gets a red outline and red
  HP text when what's coming is more than their HP plus shield.
- A thin strip along the top of the bar has a tick for each timeline hit: orange = tank buster, purple =
  raid-wide or stack, placed by how soon it lands.
- Bosses: busters and raid-wides from Mit Planner's timeline (0.12.2+), sized by its hit table (FFLogs top
  kills). A hit the table doesn't know shows its tick but adds no amount. Busters count on the tank who's
  tanking, or both tanks when the table saw it hit two.
- Every fight, trash included: each person's damage over the last 4 seconds, carried forward.
- Heals and shields count too: HoTs on them tick every 3 s until they end, a scholar's faerie heals whoever
  is lowest every 3 s, and their shield soaks damage until the first of their barriers falls off. A thin green
  strip shows the HP coming back; the red shading goes down to the lowest HP expected after all of that.
- Hover a bar for the breakdown (each hit, each HoT and when it ends, the shield and when it falls off).
  All of it is an estimate: hit sizes assume the usual mitigation (65% of a raid-wide and 40% of a buster gets
  through; the tooltip also shows the size with none), heal sizes use Combat Pilot's HP-per-potency
  figure for your level, and the rolling rate is what's left after heals in that window.

Everything the board presses is written to the plugin log (`/xllog`, filter "HealBoard"): the heal, who or
where it went, and the game's answer.
