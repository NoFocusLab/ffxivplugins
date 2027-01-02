# Mit Planner

Boss timelines with countdowns, plus a per-job plan of which cooldowns to use on
which mechanics.

Commands: `/mitplan` (settings), `/mitplan on` / `off` (run the plan), `/mitplan auto on` / `auto off`,
`/mitplan preview`, `/mitplan stop`, `/mitplan timeline`.

## How it works
- **Fight detection:** entering any duty cactbot has a timeline for loads it.
  All ~310 cactbot timelines (dungeons, trials, raids, alliance raids, ultimates,
  Eureka/Bozja/Occult) ship inside the plugin as one compressed bundle (~750 KB).
  Only a small index is read at startup; a fight's timeline is unpacked the first
  time you enter it or open it in the Plan tab. Fight names come from the game.
- **Clock:** starts on the pull and syncs to the boss's real abilities using the
  fight's cactbot timeline, so it stays accurate and follows phase changes.
- **Timeline window:** next 5 mechanics (configurable) with countdowns, type
  badges (TB = tank buster, AOE = raid-wide, STK = stack, MECH = mechanic), and
  icons of the cooldowns you planned for each.
- **Plan** (`/mitplan` > Plan): for each mechanic, add one or more cooldowns,
  each with its own lead time (default 3 s before it lands). Repeated mechanics
  are numbered (Stamp #1, #2, #3) so each hit can have a different answer.
  Plans are saved per fight and per job.
- **Callouts:** a few seconds before each press time: "Rampart in 2.0 -> Stamp",
  then "USE Rampart NOW", then "(done)" once you've used it. If the cooldown
  isn't back yet you get a red "still on cooldown!" warning.
- **Auto-use (optional):** tick "Auto" on a plan entry and turn on "Allow
  auto-use" under Display; the plugin then presses it at the planned time.
  Off by default. If the cooldown hasn't started within 0.25 s it presses again,
  every 0.25 s, until it goes off or the mechanic lands (the game queues
  off-GCD presses during animation lock, so repeats are harmless).
- **On/off:** "Plan", "Auto" and "Callouts" buttons on the timeline window.
  Plan off = timeline only, no callouts, no auto-use. Callouts off hides the
  callout window only (auto-use still runs if Auto is on).
- **New cooldowns default to Auto ticked**; nothing auto-presses until the
  Auto: ON switch is on (off by default).
- **Columns:** in both the Plan table and the timeline window, drag a column
  edge to resize and a header to reorder (timeline: right-click a header to
  hide a column). ImGui remembers the layout.
- **Picking a fight:** the Plan tab selects the duty you're in whenever you enter one with a
  timeline. The fight dropdown has a search box (name,
  category such as "DT Raid" or "EW Trial", or zone ID). Newest expansion first.
- **Adding cooldowns:** the "+ Add cooldown" list has a search box and can be
  sorted by cooldown length or A-Z (remembered).

**Sprint** can be placed in a plan like any cooldown, for a mechanic you have to save it for. Combat Pilot's "Sprint out"
leaves Sprint alone when the plan has it within the next minute.

## MT / OT
Plans are kept separately for MT and OT (per fight, per job). The **Role: MT/OT**
button on the timeline window (or `/mitplan mt|ot`) picks which one runs.
Healers have one set of plans per job (no MT/OT).

## Several plans per fight, and Default
Each fight (per job, and per MT/OT for tanks) can have several named plans. The **Plan**
dropdown on the Plan tab (also on the timeline window, between pulls) picks the one that runs.
- **Default (auto):** tanks and healers get one for every fight with a timeline, built by the
  starter-plan rules below from the current timeline and tags. It's rebuilt as that improves
  (entering the zone, changing job, each pull start, and while the Plan tab shows it; never
  mid-pull), so it picks up busters learned in earlier pulls.
- **Editing Default** saves your change as **Default - custom**, which runs from then on.
  Default itself keeps updating; pick it again to switch back.
- **New / Copy / Rename / Delete (Ctrl+click)** for any plan. Deleting Default keeps it away
  until the fight has no plans left (or **Bring back Default**).
- Plans from before 0.10 became a plan called **Custom**, and still run.
- With **Allow auto-use** on, Default's entries are auto-pressed like any other plan's
  (they're generated with Auto ticked). Turn Auto off per entry, or pick an empty plan.

## Healers
Starter plan / Default for WHM, SCH, AST and SGE:
- **The other healer counts for nothing:** the plan covers each hit with your own kit, as Combat Pilot's live healing does.
- **By how hard a hit lands** (see Hit sizes): a raid-wide (or a stack in raids) gets one mit, shield or regen, two from
  60% of max HP, three from 100%. A use that's still up counts. Two-minute cooldowns go on hits of 60%+; from savage and
  extreme up, one that nothing heavier could use goes on a hit that would have nothing. A hit that isn't in the table
  takes the size of the fight's other hits of that name or kind. In a fight with no table, party hits count 1.5 times the
  usual estimate in ultimates and 1.2 in savage; raid-wides in extremes and unreals count as 50% of max HP.
  In normal content, raid-wides and busters count as 40% of max HP (measured in normal raids and a dungeon, Dec 26 2026).
- **One hit, one mit:** where a timeline has "Clawful (cast)" and "Clawful (damage)", only the line where it lands is planned.
- **What top healers press comes first:** on the current savage and the Dawntrail extremes, what at least half of the top
  FFLogs kills press on a hit goes in before anything else (`Data/healerpresses.json`, built by
  `tools/build_healer_presses.py`). The rest is filled by size.
- **Heals after big hits:** a party heal 1.5 s after a hit (or the last of a quick burst) of 50%+ of max HP, a second from
  120%. From savage and extreme up, light hits within 15 s of each other add up to that. Auto-use skips it when nobody is under 90% (a heal on the tank: when that tank isn't). An entry with a negative lead time is one of these. Earthly Star is
  placed so that it's charged by then and set off after the hit.
- **Tank busters:** one shield on the tank, two from 90%, plus the GCD shield from 150% (from 50% when nothing else is back),
  and a heal on the tank after 100%+. Only when the buster targets a tank.
- **GCD shields** (Concitation, Eukrasian Prognosis, Helios Conjunction, Macrocosmos) go on hits of 100%+, and on hits
  of 50%+ that would have nothing.
- **Was it pressed?** `dalamud.log` has one line per planned press: when it went out, or why it didn't
  (search for `plan:`).
- **Aetherflow, Addersgall and Lilies are counted**, one Aetherflow and one Addersgall always left for healing nobody
  planned. A plan that spends more than you have shows a warning, like a cooldown that isn't back.
- **Timing:** each entry is set for when it should be *done*, 3 s before the hit by default
  (Display tab; per entry in the plan). Cast time is added on top, one GCD for a button that
  has to go first (Sage: Eukrasia), one GCD of room for GCD spells before a hit (the GCD may still be
  rolling), and 10 s for Earthly Star to mature before it's detonated.
- **Late healer presses:** while Combat Pilot is Live, a healer mit for before a hit is pressed up to 1 s late (GCD spells:
  after their GCD of room), then Combat Pilot takes the hit over. When the timeline jumps to a new phase past a press time, that second
  starts at the jump. Without Combat Pilot Live it's pressed for as long as it can still land.
- **GCD spells** are pressed by auto-use while Combat Pilot (0.48.2+) is Live: it leaves them the next GCD (IPC
  `MitPlanner.GcdClaimed`). Otherwise they're callouts, unless you tick **GCD auto** on the entry: that can cut off a
  cast or delay your rotation.
- **Placement:** ground heals (Asylum, Liturgy of the Bell, Sacred Soil, Earthly Star) can go
  **on the tank**, **on me**, **on the boss**, or at the **arena center**; single-target
  spells **on the tank** or **on me**. "The tank" = whoever the mechanic targets if that's a
  tank, else the tank the boss is attacking.
- **Arena center** comes from BossMod Reborn when it has a proper module for the boss (checked
  live: its fallback "center" just follows you, so it has to be seen 7+ y from you once
  in the pull), else a center you saved (**Set arena center here** on the Plan tab), else
  where the boss was when first seen in the pull. Unknown: no auto-press, callout only.
- **Unplanned buster markers:** a tank-buster marker on a tank and nothing planned covers it:
  the first off-GCD tank shield that's ready, on that tank.

| Job | Before raid-wides | GCD | After | On the tank |
|---|---|---|---|---|
| WHM | Temperance, Plenary Indulgence, Divine Caress, Liturgy of the Bell, Asylum | none | Afflatus Rapture, Medica II/III | Divine Benison, Aquaveil; Tetragrammaton after |
| SCH | Expedient, Sacred Soil, Summon Seraph + Consolation, Fey Illumination, Whispering Dawn | Succor/Concitation | Fey Blessing, Indomitability | Protraction, Excogitation, Adloquium; Lustrate after |
| AST | Collective Unconscious, Neutral Sect + Sun Sign | Macrocosmos, Aspected Helios/Helios Conjunction | Celestial Opposition, Earthly Star | Exaltation, Celestial Intersection, Aspected Benefic; Essential Dignity after |
| SGE | Kerachole, Holos, Panhaima, Physis II | Eukrasian Prognosis | Ixochole, Pneuma | Haima, Taurochole, Eukrasian Diagnosis; Druochole after |

Left to you or Combat Pilot: Assize (damage first), cards, Horoscope, Dissipation, Recitation, Deployment Tactics,
Seraphism, Philosophia, Benediction.

**Cooldowns kept free for the plan (0.12.3):** IPC `MitPlanner.PlannedUses` lists the plan's cooldowns still to press
and when. Combat Pilot's healing and Cooldown Grid's smart heal click leave one alone when it wouldn't be back in time.

**For Combat Pilot's heal planner (0.12.2):** IPC `MitPlanner.UpcomingHits` gives the tank busters and
raid-wides landing in the next 15 s, each with its size from the hit table (share of max HP before
mitigation; no data: the type's estimate) and whether your plan already has an entry for it. Combat
Pilot uses it to put barriers and top-ups out before heavy hits, and leaves hits your plan covers to the plan.

## Starter plans (DPS)
Every DPS job gets a Default too (0.12): on raid-wides (and stacks in raids), its party mits, pressed 4 s before
the hit, the job's extra 1.25 s after:

| Role / job | Party mit | Extra |
|---|---|---|
| Melee | Feint | MNK Mantra, RPR Arcane Crest |
| Physical ranged | BRD Troubadour, MCH Tactician, DNC Shield Samba | MCH Dismantle |
| Casters | Addle | SMN Radiant Aegis, RDM Magick Barrier, PCT Tempera Coat |

A one-charge cooldown goes on the raid-wides where it's worth the most: each hit counts by how hard it hits
(see Hit sizes) times how much of it this mit takes off (Feint halves only physical damage, Addle only magical),
and one Feint/Addle (15 s from 98) still up covers the next hit. Busters are left to tanks and healers.
Feint, Addle and the ranged 15%s don't stack with another player's of the same kind, so agree in the party
who covers which. Left out: Improvisation (channelled), Tempera Grassa (follow-up), personal dodges and self-heals.

## Hit sizes
All starter plans (tank, healer, DPS) weigh each hit by how hard it lands, so when recasts can't cover
everything the heavy hits keep their mits:
- **With data:** a table bundled with the plugin lists, per fight and timeline line, the median share of max HP
  the hit takes before mitigation over top public FFLogs kills, how many players it hits, and its damage type.
  Current savage (M9S to M12S) and all eight Dawntrail extremes, from
  about 32 top kills per fight (15 for Valigarmanda and Zoraal Ja, 8 for Queen Eternal; fewer for hits some groups never take). Built by `tools/build_hit_weights.py`.
  A `hitweights.json` in Mit Planner's settings folder overrides it. The plugin log says at startup which loaded.
- **With data, untagged heavy hits get tags:** tanks only at 60%+ of max HP = tank buster (both tanks: shared),
  6+ players at 30%+ = raid-wide, 3 to 5 players at 50%+ = stack. Only for lines cactbot left untagged or called
  "mechanic"; curated tags and your edits win.
- **Without data:** [Estimate] tank buster 1.0, raid-wide 0.6, stack 0.4, anything else 0.3 (share of max HP).
- Busters: the look-ahead picks Big or Rampart to protect the heaviest busters. Raid-wides: Reprisal and party
  mits go to the heaviest first, then the rest where they still fit.

## Starter plans (tanks)
Plan tab > **Generate starter plan** builds one from these rules:
- **MT**, every tank buster: Short mit, plus Big if it'll be back in time;
  otherwise Rampart + Secondary.
- **OT**, every tank buster: send the OT Sent Mit to whoever it targets (normally
  the MT), plus Short on yourself only if the buster targets you.
- **Level sync:** plans use the abilities you'll have at the duty's level sync (e.g. a level
  49 duty plans Vengeance, not Damnation, and skips anything learned after 49), in the starter
  plan, the "+ Add cooldown" list, and the cooldown check, even when you edit it at level 100.
- **Stacks in raids** (and ultimates) count as raid-wides for Reprisal / party mit.
- **OT and tank busters:** the OT sends its Sent mit to the MT when the buster isn't on
  it, and uses the full set (Short + Big, or Rampart + Secondary) when it is: many busters hit
  both tanks or swap. **Shared tank busters** (cactbot's "shared tank buster", badge "TB x2")
  get the full set from both tanks, always.
- **Raid-wides: one Reprisal + one party mit on every hit, from different
  tanks.** #1: MT Reprisal + OT party mit. #2: MT party mit + OT Reprisal. Then
  repeat. Both tanks' cooldowns are simulated together, so the MT's and the OT's
  generated plans fit each other. If two raid-wides are too close for that
  (Reprisal 60 s, party mits 90 s), each gets whatever is back and the notes
  list the gaps.
- **Press timing** (seconds before the hit; 1.25 s between presses so they
  don't collide on animation lock): Big 3.25 then Short 2.0; if Big isn't back,
  Rampart takes Big's slot with Secondary 0.75 s ahead of it: Secondary 4.0,
  Rampart 3.25, Short 2.0. Raid-wides: Reprisal 5.0, party mit 3.75. OT Sent Mits 2.0.
- Invulns are never planned. A buster that hits for 2.5 times your max HP or more before mitigation gets a note saying so
  (Double Sobat: one tank takes it with an invuln in nearly every public kill).
- **Shake It Off** ends Warrior's own Thrill of Battle, Damnation and Bloodwhetting, so it's moved off the hits those cover.
- **Both tanks' plans are built together** (raid-wides first, then busters), so the MT's and OT's plans fit
  each other whichever of them you load.
- **Look-ahead on busters:** Big or Rampart is picked by playing the rest of the fight out both ways, so Big
  isn't spent where Rampart would do and the next buster left with neither. The OT keeps its heavy mits for
  shared busters (which certainly hit it) over plain ones (normally on the MT).
- **Still up:** a heavy mit used on a shared buster that's still up at the next buster covers it; a Reprisal,
  Dark Missionary or Heart of Light still up covers the next raid-wide.
- **Nothing heavy back** for a buster: DRK adds Dark Mind, and any tank Reprisal, when that takes nothing
  from a raid-wide or a later buster.
- **Healers in the party:** with regen healers only (no Scholar or Sage), both tanks' party mits go on a
  raid-wide when the next raid-wide won't need them. Read from the party list when the plan is rebuilt
  (zone entry, each pull start).
- Offline check: `MitPlanner.Check` (see its README) generates every current savage/extreme plan for all
  four tanks and every DPS job, and fails CI on a double-booked cooldown, a buster left without Big/Rampart
  that was available, or a raid-wide left without a party mit that was available.

| | Big | Secondary | Short | OT Sent Mit | Party mit |
|---|---|---|---|---|---|
| PLD | Sentinel/Guardian | Bulwark | (Holy) Sheltron | Intervention | Divine Veil |
| WAR | Vengeance/Damnation | Thrill of Battle | Raw Intuition/Bloodwhetting | Nascent Flash | Shake It Off |
| DRK | Shadow Wall/Shadowed Vigil | Oblation | The Blackest Night | TBN on the MT | Dark Missionary |
| GNB | Nebula/Great Nebula | Camouflage | Heart of Stone/Corundum | HoC on the MT | Heart of Light |

All use Rampart when Big isn't back, and split Reprisal / party mit on raid-wides as above. Sheltron (Oath gauge) and TBN (MP) cost
resources the cooldown check can't see.

## OT Sent Mits
Abilities the game lets you cast on a party member (Intervention, Nascent Flash,
TBN, Heart of Corundum, ...) get a **Send** box; self-only ones (Guardian,
Rampart, ...) don't. Tick **Send** to cast it on whoever the mechanic targets instead
of your own target (falls back to the other tank). Pair it with "If I'm NOT
targeted". Callouts read "Send Nascent Flash to <name>".

## "Only if targeted"
Each planned cooldown has a condition: **Always**, **If I'm targeted**, or
**If I'm NOT targeted**. Cooldowns added to a tank buster default to
"If I'm targeted". Who a mechanic targets is checked live, best evidence first:
1. **Head marker** cactbot associates with the mechanic (Castrum Marinum:
   Divide Et Impera's tank-buster marker 00DA).
2. **The boss's cast target** (e.g. Emerald Shot, Stamp).
3. **Aggro**: who the boss is attacking, if neither has happened yet.

Callouts show the verdict and source, e.g. `[on you: cast]`; if it's not for you
the line turns grey ("skip"). Auto-use never fires when the condition fails or the
target can't be determined. Because it's checked live, it follows tank swaps.

## Fight loops
Some fights loop (Castrum Marinum repeats parts of both phases). When the
timeline jumps back, planned cooldowns for the repeated mechanics re-arm.

## Plan QC
The Plan tab checks every planned cooldown against its recharge time (including
abilities with charges, which recharge one at a time). If a use comes before the
cooldown is back, e.g. Rampart twice inside 90 s, it's flagged in red with the time
it's actually ready, and the timeline window shows a red "!" next to its icon.

## Times
The Plan tab shows **fight time** as `m:ss (Ns)`. cactbot puts later phases on
placeholder clocks (phase 2 starts at 1000 s), so long empty gaps are collapsed;
times after a phase change are marked `~` because they depend on kill speed.
QC uses the same fight time.

## Saving and moving plans
Plans and tags save automatically, per fight and per job, in Dalamud's plugin
settings on that PC. To move a plan to another PC (or share it): Plan tab >
**Copy plan to clipboard**, then **Paste as a new plan** on the other PC (same fight, same job).

## Testing without a duty
Display > **Preview** runs the timeline from 0 anywhere (no syncing, no auto-use),
so you can check plans and callout placement before queueing.

## Where the timelines and tags come from
Four layers. Your edits win, then the curated list, cactbot, hit sizes (below) and the library:
1. **cactbot triggers** (automatic, every fight): a mechanic is tagged when
   cactbot's trigger for that ability calls it out as a tank buster, raid-wide,
   stack, or a movement mechanic (spread, knockback, get out/in...). About 280
   of the 310 fights get at least one tag this way.
   Also matched **by ability name** (via game data): cactbot often triggers on the cast
   while the timeline syncs on the damage, which are different action IDs with the same name.
   **Head-marker mechanics** (the tank-buster icon over a tank, used by most newer fights)
   can't be tied to a timeline line ahead of time. The plugin learns them in game: when an
   enemy ability hits someone who had cactbot's tank-buster (or stack) marker, that line is
   tagged and a chat line says so ("Learned: X = tank buster"). Learned tags sit below your
   own edits; change any of them in the Plan tab. They also make "if targeted" conditions work.
   When a tank buster is learned, mits for each hit are **added to your plan** (current role),
   slotted around what's already planned by the cooldown check; chat lists what was added.
   **Safety net:** when cactbot's tank-buster marker lands on you (or its shared-buster marker
   on a tank) and nothing planned or just used covers it, the plugin calls out the best mits
   off cooldown right now (Big, else Rampart + Secondary; plus Short) and presses them if
   auto-use is allowed. Both are on by default (Display tab).
2. **Curated list** (`MitPlanner/CuratedFights.cs`): hand-checked tags and head
   markers: The Cinder Drift, Castrum Marinum, The Cloud Deck, a few fights from Combat Recorder logs,
   and the current tier (patch 7.55): AAC Heavyweight M1-M4 (Savage) and the Dawntrail extremes, whose
   busters cactbot only calls from head markers (so before this the first pull had no buster plan).
3. **Mechanics library** (`MitPlanner/Data/mechanics.json`): what each ability does, read from
   BossMod Reborn's fight modules (BSD 3-Clause, see `THIRD_PARTY_NOTICES.md`). It only fills lines
   nothing else tagged, and skips enrage lines. A tank-buster or stack marker seen in game overrides it.
4. **Your edits** in the Plan tab's type column.

**Updates:** every Tuesday a GitHub job re-bundles the timelines from cactbot.
If anything changed, Mit Planner's version goes up by one in the last digit
(0.8.0.0 to 0.8.0.1) and Dalamud offers the update. Your plans and tag edits
are untouched: they're keyed by mechanic name and hit number (Stamp #2), so a
plan only loses an entry if cactbot renames or removes that mechanic.

## Known limits
- The clock only syncs on boss abilities and cast bars (cactbot's `Ability` and
  `StartsUsing` lines, about 97% of sync lines). Lines that sync on other things
  (system messages, NPC yells, actors appearing) are shown but don't re-sync;
  the next ability sync catches the clock up.
- Tags from cactbot are only as good as its triggers: a buster cactbot doesn't
  call out (or calls out with custom text) stays untagged until you tag it or
  it's added to the curated list.
- Accuracy depends on the cactbot timeline. If the clock drifts, the Status tab
  shows the last sync.

Timelines and default tags from cactbot (Apache-2.0); see
[THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md).

## Trash mode (dungeon pulls)
Automatic tank mitigation for dungeon trash, by rules rather than timelines
(full rules: [docs/DUNGEON_MIT_RULES.md](../docs/DUNGEON_MIT_RULES.md)). Settings: the **Trash mode** tab.
Toggle: `/mitplan trash on|off`. Dungeons and tank jobs only.

- **Pull set:** 3+ mobs on you, standing still 1.5 s, most of them within 5 y. Or HP under 60%
  with 2+ mobs, even while moving.
- **Rotation:** Short every time it's back. Reprisal every pack. One big mit at a time:
  Rampart, or the 40% first on 5+ mob pulls; the 40% only if the pull lasts 12 s+.
  WAR's Rampart waits for Bloodwhetting to wear off. **WAR:** once Raw Intuition /
  Bloodwhetting heals on hit (level 56 by default), it alone carries pulls; other mits and heals
  wait until it has worn off **and** HP is below 70% (both configurable). Refill when it expires
  (Rampart / 40% / Arm's Length), Secondary to fill gaps, heals under 70% (party mits as
  heals allowed; Shake It Off never consumes WAR's buffs). No new big mits with under 6 s left.
- **While gathering:** Short below 80% with 3+ mobs; with no Short to press, Reprisal, then
  Rampart below 70%. Last resort for a big gather when Short, Reprisal and Rampart are all
  down (e.g. a second big pack right after the first, at low level): the 40% with 6+ mobs,
  below 70% and still losing HP (all configurable; switch on the Trash mode tab).
- **Look ahead (big mit):** before the 40% goes out, Trash mode checks what's next: dungeon
  route maps (built from recorded runs; `tools/build_routes.py`) say where the pulls are, how big
  they are, the walk between them and which stops are bosses; without a map, average pacing
  (17 s between pulls, 60 s pulls). It keeps the 40% when it won't be back in time and the next
  pack or boss is clearly worse than this pull, and uses Rampart/Arm's Length now instead.
  Survival always wins (under 45% HP, or 4 s of current damage would take you under 20%).
  Each decision is in the run log as `DECIDE` with its scores. Switch on the Trash mode tab.
- **Emergency** (also while moving): under 35% HP, or a big HP drop rate. **Invuln** when
  2 s (configurable) of incoming damage, with no heals, would kill you and no major mit is
  up or ready. Per-job invuln switches.
- **Bosses:** emergencies only (Mit Planner's plan and tank-buster safety net handle bosses).
- Presses only with **Allow auto-use**; otherwise callouts.
- **Run log** for tuning: `%AppData%\XIVLauncher\pluginConfigs\MitPlanner\trashlog\`,
  one file per dungeon, with the party (healer) noted. It records each pull, a once-a-second snapshot, every press and why,
  what you pressed yourself, skips (and why), emergencies, deaths, and a pull summary.
  `tools/trashlog_report.py <folder>` summarises them and flags wasted, late, overlapping and
  end-of-pull mits.
