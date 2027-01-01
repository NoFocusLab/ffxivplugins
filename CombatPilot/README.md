# Combat Pilot

Your own damage rotation. Instead of a fixed priority list, Combat Pilot looks a few GCDs ahead from
what's happening right now, scores the possible sequences, and presses the first move of the best one.
It re-plans every GCD, so a missed GCD, walking out for a mechanic, or being out of range simply becomes
the new starting point.

`/pilot` opens the window. `/pilot live | listen | off` sets the mode for your current job,
`/pilot pause | resume` (or the kill-switch key, Ctrl+Shift+End by default) stops and restarts it,
`/pilot report` opens the reports.

**Jobs:** all 21 combat jobs and Beastmaster (see Jobs below). Dragoon notes: both combo branches, Draconian Fire into
Raiden Thrust / Draconian Fury, Firstminds' Focus for Wyrmwind Thrust, Life Surge (a guaranteed crit
on the next weaponskill, valued from your crit stats), Chaotic Spring's damage over time (refreshes
are valued by the ticks they actually add), Life of the Dragon windows for Stardiver/Nastrond, and
your own Battle Litany counted once (not also as a party buff). Elusive Jump and Winged Glide are
never used by the planner, only when you queue them (Cooldown Grid). Opener: The Balance's standard (no Piercing Talon),
True Thrust at the pull.

Paladin notes: the Royal Authority combo with Atonement/Supplication/Sepulchre and Divine Might, Fight
or Flight with Goring Blade, Imperator into Confiteor and the Blade chain (Requiescat-boosted) and Blade
of Honor. Holy Spirit is hard-cast only when nothing melee reaches. Opener: The Balance's standard
(Holy Spirit at -1.75 s).

Ninja notes: each ninjutsu is planned as one GCD (Raiton = Ten, Chi, Ninjutsu: 2.5 s) and pressed
button by button; nothing else is pressed until it's done (gives up after 6 s). Mudra charges are
tracked, Kassatsu makes the next one free and 30% stronger (Hyosho Ranryu), Ten Chi Jin is Fuma, Raiton,
Suiton (don't move). Raiju stacks, Kazematoi (Armor Crush / Aeolian Edge), Bunshin's shadows, Higi into
Zesho Meppo, Meisui, and your own Kunai's Bane / Dokumori on the target are all valued. Opener: The
Balance's standard (4th GCD Kunai's Bane), mudras from -2.4 s so Suiton lands at about -0.9 s.

**RSR and facing:** while a job is Live (paused included), RotationSolver is **unloaded** with
Dalamud's temporary disable, so it can't switch itself on for a countdown or when attacked. It's loaded
again when you leave Live, when Combat Pilot closes, or when the game restarts, and it comes back
**off** (Combat Pilot never starts RSR's rotation: you do); your saved plugin list isn't changed, so Settings Sync doesn't copy it to other PCs.
(Unticking "Unload" falls back to turning it off every time it switches on.) Before any action on the
target, Combat Pilot stops auto-move if it's walking, turns you to face the target (the game's own
auto-face) and then presses; auto-move then stays put for a moment (0.35 s) instead of
walking straight off facing away. While Live and standing still in combat it keeps you facing the
target; if the game's auto-face doesn't turn you within half a second, it sets your facing directly.
True North is only used when walking won't do: not at all while auto-move can reach both the rear and
the flank safely within a GCD; otherwise (auto-move off, a spot unsafe or too far) as the planner sees fit.

**Camera:** while auto-move walks, vnavmesh's "align camera to movement direction" is switched off
(your setting is restored afterwards), and standing still you're only turned to the target when you're
more than 90° off it, so the camera stays put instead of swinging between the walk and the target.

**After-action report:** each fight also writes `fights/<time>-<job>.report.json`: DPS (from Combat
Recorder, if loaded), GCD count and average, every gap longer than a GCD (what came before/after),
positionals landed / missed / near the edge / under True North (judged where you stood as each one went
out), and uses per minute. With Settings Sync this is all that's needed to review a run.

**Offline simulator (CombatPilot.Sim):** the same planner, run against a modelled fight with action data
from the public game tables (`tools/sim/build_action_data.py`, once per patch). CI runs every job's
expectations (`CombatPilot.Sim/expect`) on each pull request; a failing check prints the planner's
decisions, the alternatives it weighed, and when the counted actions went out. Fight timelines
(`CombatPilot.Sim/fights`) model downtime, adds, out-of-melee windows and party buffs; per-fight tuning
builds on them. `dotnet run --project CombatPilot.Sim -- run DRG [fight.json]` runs one job.

**MP:** a resource like gauge. Costs come from the game (or the job file when a trait changes them),
MP comes back from natural regen ([Estimate] 200 per 3 s), actions that restore it (Riot Blade, Expiacion)
and MP-over-time buffs (Lucid Dreaming). The planner won't plan what you can't afford, and MP left at the
end of its look-ahead is worth something (job file `mpValue`), so restores get used when they help and
not when you're near full. Jobs with a raise get a bar toggle to keep that much MP back (on by default);
Healers raise from the healing module; Red Mage raises Live with Verraise, only
instant (Dualcast or Swiftcast). Black Mage-style cost changes (Astral Fire)
use `mpCostWith`. The Pilot tab shows MP and the reserve.

**Partners:** actions cast on a party member (Dancer's Closed Position, Astrologian cards) go on the
player picked by Settings > Partners, per action: a named player, or the best job present by a job order
you can edit. Each card has its own default [Estimate]: the Balance goes to melee, then tanks, then ranged,
then healers; the Spear to ranged, then melee, then healers, then tanks. A weakened member comes after everyone
at full strength, one who already has the card last. Only party members alive, within 30 y and in line of sight
count; with none in reach the card waits, and solo it goes on yourself. Settings shows who it would pick now, and
the fight log who each card went on.

## Modes (per job)
- **Live:** Combat Pilot presses the damage buttons. RotationSolver is turned off for that job
  (`/rotation off`) and turned back on (`/rotation auto`) when you switch to a job that isn't Live.
- **Listen:** RotationSolver flies; Combat Pilot plans alongside and logs where it would have differed.
- **Off.**

Mitigation stays with **Mit Planner**: Combat Pilot leaves a weave slot when Mit Planner has a planned
press due (`MitPlanner.PressDueIn`), and never presses over the game's animation lock.

## How it decides
- **Job files** (`Jobs/*.json`) describe each job as data: actions, combos, gauge, buffs, what each
  action grants or uses up. Action and status names are matched to the game's data at load, so files
  carry no ids. Potencies are read from the game's tooltips when they parse cleanly; the Job data tab
  shows where each number came from and flags any tooltip that disagrees with the file (a patch changed it).
- **Planner:** beam search over the next GCDs (6 by default) and the weave slots between them. A
  sequence scores the damage it does (buffs, guaranteed crit/direct hits, AoE targets and falloff)
  plus what it leaves in hand (gauge, buff time, ready procs, combo progress), minus cooldown time
  wasted sitting at full charges.
- **Range:** out of melee range, ranged options (Tomahawk, Primal Rend, Onslaught) compete with
  holding the GCD; Tomahawk and gauge spenders don't break the combo (7.0+), so this works itself out.

## Party buffs
Combat Pilot watches the party's 2-minute buffs (Battle Litany, Brotherhood, Arcane Circle, Embolden,
Technical Finish, Searing Light, Starry Muse, Radiant Finale, Battle Voice, Divination, Chain
Stratagem, Dokumori). Each one seen is expected again one cooldown later; ones not seen yet are
expected in the opener (~7 s in) and dropped if they haven't shown up 30 s into the fight. The
planner scores damage inside those windows higher, so bursts line up when the buffs are close
(within its look-ahead). Your own raid buff going out late counts as damage the others lose, so it
stays on the two-minute rhythm. [Estimate] durations, cooldowns and average multipliers. Solo/dummy: none.

**Per fight** (any fight Mit Planner runs a timeline for, e.g. the current tier: M9S-M12S, Hell on
Rails (Extreme), The Unmaking (Extreme)):
- **Learned schedule:** every pull records when your party's buffs went out, by Mit Planner's synced
  timeline clock (so phase pushes and branches line up). Once two pulls agree within 8 s, that's the
  expected time (last 8 pulls kept, `bursts.json`).
- **Downtime rule:** a buff expected while the boss is untargetable is expected when it comes back
  ([Assumption] parties hold 2-minute buffs through downtime).
- **Held bursts:** in Arkveld, Enuo and Zelenia (extreme) and M10 savage, top groups keep one burst for later than the
  2-minute rhythm (`Engine/BurstHolds.cs`). A party buff due in that stretch is expected at its end, and your own raid buff
  waits for it. Your party's learned times win; an early party burst or 45 s of waiting ends it.
- The Pilot tab shows each expected buff and its basis (learned / cycle / top groups hold it / opener, after downtime), and
  what your own raid buff is waiting for.

## AoE vs single target
Worked out per decision, for every job, from the enemies each AoE would actually hit:
- **Area from game data:** shape (circle around you or the target, cone, line) and size come from the
  action's own data; falloff ("50% less for all remaining enemies") from its tooltip. A job file can
  override any of it. Hitboxes count.
- **Which enemies count:** fighting enemies (and your target). Enemies that can't be damaged
  ([Assumption] statuses named Invincibility/Invulnerability) are left out. An AoE that would also hit
  an enemy that isn't fighting yet is not used (setting, on by default: no accidental pulls).
- **Time to live:** each enemy's HP drop rate gives how long it will last; a hit only counts on
  enemies still alive when it lands (no AoE into a pack that dies next GCD).
- The planner then compares the sequences (combos, gauge, buffs included) and picks what does more.
- **AoE toggle (bar):** auto / **off** (no AoE that hits anything but your target: focus mechanics,
  things that shouldn't be hit) / force (treat AoEs as hitting at least 3).
- The Pilot tab shows the enemies fighting (with time to live) and how many each AoE would hit.

**Warrior break-even points** (7.55 potencies, per target, before time to live):

| Single target | AoE | AoE wins at |
|---|---|---|
| Heavy Swing > Maim > Storm's Path: 1080 / 3 GCDs = 360 per GCD | Overpower > Mythril Tempest: 250 / 2 GCDs = 125 per GCD per target | 3+ |
| Fell Cleave 580 | Decimate 180 per target | 4+ |
| Inner Chaos 700 | Chaotic Cyclone 200 per target (both crit+DH) | 4+ |
| Upheaval 420 | Orogeny 150 per target | 3+ |
| Primal Rend / Ruination / Wrath | already AoE (50% less on others) | always |

Both combos give the same gauge per GCD (10), and Mythril Tempest keeps Surging Tempest up too.

## Beastmaster (0.33.0, first version)
For levelling 1-30 (the Beastmaster helper's FATE loop); higher levels play but aren't tuned yet.
- **What it plays:** Smash Axe > Axeblade Bite > Shieldsplitter on the GCD (TP from the combo). The four TP axes
  have **no cast**: they're weaponskills on their own shared 5 s recast, woven between GCDs once TP is 100+
  (potency 400 at 100 TP up to 1,000 at 250, all TP spent). The familiar: Battlehorn (1 s cast, not while
  moving) > Tempered Release > Borrow > Parting Blow (familiar AoE, sends it back) > Battlehorn again; from 30
  each summon resets Tempered Release (and Borrow from 34), so the loop runs about every 10 s. Trick at 100+
  familiar TP. Rally / Rallying Cheer spend Instinct stacks; Quelling Wave / Soul Crush when your familiar's
  kinship gives them; the defensive kinship skills are yours to press (bar).
- **Hearts:** the Heart up now (from an axe or Trick) is read back each decision, and the axe that completes
  the intentional combo (Sunstrider / Moonstalker) gets the bonus.
- **Out of combat** the First Battlehorn familiar is summoned (setting "Keep pet out"); in combat the planner
  summons.
- **Data:** game data 7.58 (actions, recasts, tooltips, traits) and the gauge from FFXIVClientStructs. Not in the
  public data, so [Estimate] until Listen-mode logs calibrate them: familiar TP from its auto-attacks
  (+8 / 3 s), Trick and Tempered Release damage (300; differs by beast), combo bonuses (+200 intentional,
  +100 other). Which Heart Trick gives depends on the beast (the beast table is the next step).
- **Not yet:** saving TP to 250 for the level-50 upgrades (Brutal Rage and the others); Shield Charge
  charges (36+) and the 90 s Rally recasts (42+/48+).

## Damage over time on packs (0.32.0)
- **Only the ticks that land count:** a DoT is worth its hit plus the ticks before each enemy it hits is
  expected to die (time to live from its HP drop), less what a refresh overwrites. A 30 s Dia on a mob
  with 5 s left is worth its hit and 1 tick, so the filler wins. Enemies with no estimate yet (the first
  ~1.5 s, striking dummies) count as not dying.
- **Spreading (bar switch "Spread DoTs", on by default):** single-target GCD DoTs (Dia, Combust,
  Biolysis, Eukrasian Dosis, the Bard bites and Iron Jaws, High Thunder) can also go on another enemy
  that's fighting you, your pet or your party and is in range: pressed on that enemy, **your target isn't
  changed** (the owner). It's weighed against everything else every GCD, only when it adds more than the same
  press on your target, under the same rotation rules (combos, procs, the job's AoE breakpoint). Your
  DoTs on each enemy are read back from the game, so a refresh follows the job file's rules for that
  enemy. Not spread: combo-step or positional DoTs (Chaotic Spring), area DoTs (they hit everything
  anyway), oGCDs. Considered for the next GCD and the one after (deeper, the planner counted on spreads it
  never made). Another enemy behind a wall (line of sight) isn't reachable.
- **Per job (`spreadUpTo` in the job file):** Bard and Black Mage spread only while 2 or fewer enemies
  are fighting (The Balance: bites on other mobs until Ladonsbite hits 3+; Icy Veins: High Thunder on both
  of 2 targets, High Thunder II from 3). Samurai never spreads Higanbana (no gain measured; it spends Sen a
  Tenka/Tendo Goken would use). Sonic Break stays on your target (worth the same either way).
- **Black Mage MP at the end of a pull (0.32.1):** MP left once every enemy is expected to be dead (all
  with a time to live) is worth nothing to the plan, since Umbral Ice refills it between pulls (job file:
  `mpRefillsBetweenPulls`). Before, a refill scored like two Fire IVs, so it left Astral Fire with 6,800 MP
  22 s before the last enemy died. Black Mage +1% to +4% on packs. Healers keep valuing MP (they carry it
  into the next pull; zeroing it cost Scholar 1-2%).
- **Simulator:** packs of 2-6 enemies dying at different times (`fights/dots2..6`) for every job with a
  single-target DoT: spreads happen, never onto an enemy with under 6 s to live, the target moves on when
  it dies. Against the same model without spreading: White Mage +7% to +9% on long packs (`pack2..5`) and
  +2% to +4% on the staggered ones; Scholar and Astrologian +3% to +9% on 2-4 long-lived enemies, +1% to
  +4% staggered; Sage +2% to +6% on 2-4, under +1% staggered; Bard +7% on 2 long-lived enemies. Nothing
  worse than -0.5%. Black Mage (0.32.1): +0.4% to +0.8% from spreading on 2-enemy packs, counting the
  Polyglot and Astral Soul it banks for the next pull (the simulator now reports potency/s both ways: a
  pull that ends with resources in hand isn't a loss in a dungeon).

## Your level
Everything follows the level you're at (level sync included): actions you don't have yet aren't
considered, trait upgrades swap in (Berserk -> Inner Release), effects a trait adds only count from
that level (job file `minLevel`: e.g. Primal Rend Ready from 90, Burgeoning Fury from 96, Nascent
Chaos from 72), potencies come from the tooltip as the game shows it at your level, or from the trait table in the
job file when the tooltip comes back at its level-100 number (the Job data tab shows "trait"; any
action still on the job file's level-100 number is marked), crit/direct-hit math uses your level's
constants, and each job has an opener for each common sync level (50, 60, 70, 80, 90; see Openers). Above
the level an action is upgraded, its old name means the upgrade (an opener that says Requiescat presses
Imperator at 96), as the game swaps the button.

## Dashes, jumps and danger
Every action that moves you is checked before the planner uses it: dashes/jumps to the target
(`movesToTarget`, Warrior: Onslaught, Primal Rend) and fixed moves from where you face (`moves`:
"back"/"forward" with `moveDistance`, e.g. Elusive Jump or Displacement for other jobs).
- **Floor:** a ray straight down at the landing spot (game collision). No floor there, or floor more
  than 4 y below you, = held ([Assumption] thresholds): no jumping off ledges or the map, any zone.
- **Danger zones:** BossMod (`BossMod.Hints.IsDashSafe`, the same data Rescue Helper uses) for boss
  AoEs, puddles and the arena edge. Without BossMod loaded this part is skipped (the Pilot tab says so).
- Held actions aren't used by the planner and an opener step that would use one is skipped; the Pilot
  tab says which and why. Clicking it on the bar still uses it (your call).

### Dash back
A bar toggle, off by default, one switch for every job with a dash to its target (the job file's `travel`: Onslaught,
Intervene, Shadowstride, Trajectory, Winged Glide, Thunderclap, Hissatsu: Gyoten, Slither, Corps-a-corps, Shield Charge),
whether or not the dash does damage. While Live, 6 y or more from your target's ring and already heading
in (you, Auto-move or BossMod), it dashes the rest. Red Mage: only in the middle of its melee combo.
- It waits when there's an AoE on the way or within 1 y of the landing spot, no floor there, a knockback within 4 s, or a
  mechanic BossMod wants you elsewhere for. Without BossMod loaded it never dashes.
- Standing still or walking away never dashes: you may be out there on purpose.
- With the GCD ready it goes before a plain ranged attack (Writhing Snap), and after anything better (Uncoiled Fury).
- **Keep Onslaught / Intervene / Corps-a-corps** (per job, on by default) keeps one charge out of the damage plan for this.

## Positionals (melee jobs)
Job files mark positional actions (`"positional": "rear"` or `"flank"`, `"positionalBonus"`: the
extra potency) and include True North (`{"name": "True North", "grants": [{"status": "True North",
"duration": 10}]}`). The planner counts the bonus only when it will land:
- **No positionals on this target:** [Assumption] the game's BNpcBase "IsOmnidirectional" flag (many
  trial bosses): every positional counts, nothing moves.
- **Already there** (rear = within 45 degrees of its back, flank = 45-135 degrees), or **True North up**.
- **Auto-move on**: the planner counts on walking there if the spot is reachable before that GCD
  ([Estimate] 6 y/s) and safe; the mover (below) takes you there.
- Otherwise the planner weighs using a True North charge, or just takes the miss.
The Pilot tab shows your side, how far the rear/flank are, and what the mover is doing.

## Auto-move (where to stand)
Bar toggle, off by default. Priorities, in order:
1. **Mechanics: BossMod's AI.** Set BossMod's AI to handle mechanics only (no follow distance). When
   its AI has somewhere it wants you (`BossMod.AI.IsNavigating` / `NaviTargetPos`: towers, stacks,
   dodges), Combat Pilot steps aside and lets it move you. It also holds still when BossMod reports a
   special mechanic within 3 s. [Assumption] BossMod's AI navigates for goal zones like towers.
2. **Safety, always:** a spot needs floor, BossMod has to call it safe, and the path can't cross a
   danger zone. Unsafe spots are never chosen.
3. **Positionals** due in the next two GCDs (melee): rear/flank spot.
4. **Your rules, per job** (Settings > Movement): stay within **X** y of a party member (by role,
   default Tank, or by name; tanks default to just the target), within **Y** y of the target (melee
   and tanks 3, ranged/casters/healers 25). If no safe spot keeps you near both, the party member
   distance is dropped: being on the target comes first. If an AoE around you would do **15%+** more than single
   target, counting only enemies that live long enough and the walk (heavier for casters, who can't
   cast on the move), go within **Z** y of the pack's centre (default: the AoE's size).
It never cuts a cast, hands back for 1.5 s when you move yourself, and gives up after 4 s.
The Pilot tab shows what it's doing and why.

**Sprint out** (its own bar toggle, on by default, works whoever is moving you): standing in an AoE, when walking to the
nearest safe spot won't beat BossMod's timer and Sprint will, it presses Sprint. Held when your Mit Planner plan has
Sprint within the next minute.

## Follow
Its own bar toggle, off by default, apart from Auto-move. In dungeons and raids, while Live, it walks
you after a party member (Trust and Duty Support NPCs too): the one you're targeting, else the name in
Settings > Movement, else the tank. It takes over between packs, when you have no enemy within 25 y to
work on, or when they're over 30 y away, and stops within 3 y of them. It waits for AoEs in the way,
hands back when you move yourself, and leaves you alone while another plugin (AutoDuty) walks you.

## Your stats
GCD length (and so opener step timing) comes from your actual recast: skill/spell speed and haste
included. The value of a guaranteed critical direct hit is worked out from your Critical Hit and
Direct Hit stats (as the game shows them, so level sync counts), using the Allagan Studies formulas;
the Pilot tab shows your rates and the result. A fixed value can be used instead (Settings).

## Boss downtime (BossMod Reborn, else Mit Planner)
Combat Pilot asks BossMod Reborn's fight module when the boss will go untargetable and return
(`BossMod.Timeline.NextDowntimeIn` / `NextDowntimeEndIn`). Where it has nothing coming, it takes the windows
from Mit Planner's running timeline (`MitPlanner.Downtime`). Inside a window, damage, DoT ticks and damage
buff time count as zero. A cooldown whose stacks would run out unused, or a long cooldown whose damage buff
the boss would mostly miss, waits for the boss when waiting costs less than pressing; the fight log names
it. The times are the module's or timeline's predictions, so a phase pushed early or late can differ:
with an enemy you can hurt targeted, "away now" is ignored, and a boss over 5 s late to leave isn't waited for.
Nothing is held when everything should die before the boss leaves.
The Pilot tab shows the timeline clock and the downtime it sees.

## Safety
- Something usable but nothing pressed for 2 GCDs (or a planner error): **safe mode**, a fixed
  priority from the job file. Still stalled after 2 more GCDs: **pauses** and says so in chat.
- Kill switch: hotkey or `/pilot pause`.

## Job bar
A bar for your current job (`/pilot bar` shows/hides it):
- **Switches** (iOS style): mode Off/Listen/Live, Running (pause), Engage Wait/Fighting/Any, Burst
  (off = held: the job file's burst list, Warrior: Inner Release and Infuriate; orange when held),
  AoE Off/Auto/Force, Spread DoTs (jobs with a single-target DoT), travel reserve (Warrior: keep 1
  Onslaught), keep raise MP, opener on countdown, auto-move, follow, dash back, Sprint out, potions.
- **Layout:** switches stacked vertically by default; the bar's Rows/Stack button flips it (per PC, e.g.
  a handheld PC). The Options button opens Settings.
- **"Move to ally" dashes** (any dash the game lets you aim at a party member) clicked in Cooldown Grid
  go to the nearest party member who's alive, in range and line of sight, not standing in a BossMod
  danger zone, reachable by a safe path, at least 3 y away, and not a tank (a Settings option allows the
  tank as a last resort). Works whether or not Combat Pilot is Live.
- **Ability icons and timers are in Cooldown Grid** (its Offense group, filled from this job file's
  `bar` list). Clicking one there **queues** it here: in Live it goes into the next slot it fits (next
  weave for an oGCD, next GCD otherwise), ahead of the plan, which continues around it; it waits up to
  6 s (Settings). Not Live: used right away. IPC: `CombatPilot.Queue(actionId)`, `CombatPilot.Offense()`
  (ids for the grid), `CombatPilot.Live()`, `CombatPilot.Queued()`.
- **Potions** (off by default, per job): the highest potion for your main stat in your bags, or a
  specific one (Settings). [Estimate] valued at +6% damage for 30 s; the planner places it, lining
  it up with party buffs it can see coming.

## Openers (countdown)
Each job file carries its openers (Warrior: The Balance's All-Around opener, 11 steps), one for each sync
level: the one used is the newest one your level has (Warrior at 75: "Level 70"). Each one is checked in the
simulator at every level of its band, up to the next sync level. With the bar's
**Opener: countdown** toggle on (default) and the job on Live, starting an in-game countdown with
an enemy targeted fires the first action at the opener's prepull time (Warrior: Tomahawk at -0.7 s)
and then plays the steps: each GCD with its oGCDs. It overrides the travel reserve (the opener uses
all three Onslaughts) and skips "Potion" when potions are off. It hands back to the planner when
done, or if it goes off script (a step can't be pressed for 2 GCDs, or different GCDs went out
twice). If the countdown is **cancelled**, nothing is pulled: the opener doesn't fire, and Combat
Pilot won't start a fight on its own (whatever the Engage setting) until combat starts some other way
or a new countdown begins. Right-click the toggle to run the opener now (from the next GCD). The toggle's tooltip
lists the steps.

## Starting a fight
Once you're in combat it always fights. Before that, the **Engage** toggle decides (job bar, or
`/pilot engage wait|fighting|any`):
- **Wait** until you're in combat.
- **Fighting** (default): attack your target only if it's already fighting someone.
- **Any**: attack any attackable target you select, starting the fight (pulls, striking dummies).
"Attackable" is the game's own check, so striking dummies count. The status line says why it's
idle (no target, target can't be attacked, waiting for combat...). Each decision and press is also
written to the Dalamud log (`/xllog`, Debug level) as `[Pilot]` lines.

## Reports
Every fight is logged (Live and Listen): each decision, what was wanted, what was pressed, and the
estimated potency difference. One file per fight in the plugin's config folder (`fights/`), the last
100 kept; the Reports tab lists them with the biggest differences first.

## Reviewing logs
`tools/iinact_report.py <Network_*.log> [--split HH:MM]` reviews IINACT/ACT logs per pull: GCD
rolling, DPS, Inner Release stacks expired, Primal Rend to Ruination delay, Infuriate/Onslaught
time at full charges. In Listen reports, an oGCD left unpressed counts once per stretch.

## Fight back: auto-target
Bar switch **Fight back** (on by default). Once a pull has started, Combat Pilot keeps an enemy targeted.
- **Which one (0.45.0, the owner: "most dps first"):** the one your next 4 GCDs do the most total damage from, single target or
  the best AoE around it, counting how long each enemy lives and the walk to it. Equal: the tank's target, then the nearest.
- **Which count:** in a duty, any enemy already fighting within 30 y, so an alliance raid's boss on another party's tank
  too (until 0.45 only enemies on you, your pet or your own party). Outside duties, only those.
- **Changing:** a target you pick yourself stays until it's dead or can't be hurt. One Combat Pilot picked is left for
  another only when that's worth 15% more [Estimate], at most every 3 s. DoT spreading never changes your target.
- It never starts a fight. Each pick is noted in the fight log. Simulator cases only so far, not yet run in game.

## Jobs
- **Damage:** all 21 combat jobs, at every level they can be synced to, plus Beastmaster (above). Each job's
  data and rules are in its own file, `Jobs/<JOB>.json`.
- **Healing while Live:** White Mage, Scholar, Astrologian and Sage: heals, shields and mits ahead of hits, Esuna and
  raises, solo, with Trust NPCs and in parties. Your own clicks come first, then a needed heal, then damage.
- **Version notes:** what changed in each version, per job and why, is in [HISTORY.md](HISTORY.md).

## Not done yet / unverified
- Unverified in game: tooltip potency parsing, RSR's `/rotation off|auto` commands, the oGCD-use
  detection used for reports, the 0.65 s weave timing.
- [Estimate] values: party buff multipliers, the
  leftover-value numbers in the job file (gauge point, procs, buff time).
- No targeting (uses your current target; DoT spreads go on other enemies without changing it), no
  prediction of downtime yet, no time-to-kill for bursts (it may start a burst on a dying pack; DoTs do
  use time to kill since 0.32.0).
