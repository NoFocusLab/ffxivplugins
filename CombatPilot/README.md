# Combat Pilot

Your own damage rotation. Instead of a fixed priority list, Combat Pilot looks a few GCDs ahead from
what's happening right now, scores the possible sequences, and presses the first move of the best one.
It re-plans every GCD, so a missed GCD, walking out for a mechanic, or being out of range simply becomes
the new starting point.

`/pilot` opens the window. `/pilot live | listen | off` sets the mode for your current job,
`/pilot pause | resume` (or the kill-switch key, Ctrl+Shift+End by default) stops and restarts it,
`/pilot report` opens the reports.

**Jobs:** Warrior, Dragoon, Paladin, Ninja, Summoner, Dark Knight, Gunbreaker, Reaper, Monk, Samurai, Viper, Bard, Machinist, Dancer, Beastmaster (7.55, Beastmaster 7.58 levels 1-30; the jobs added since Summoner are level 100 single target for now). Dragoon notes: both combo branches, Draconian Fire into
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
when to actually raise will be part of the healing module. Black Mage-style cost changes (Astral Fire)
use `mpCostWith`. The Pilot tab shows MP and the reserve.

**Partners:** actions cast on a party member (Dancer's Closed Position, Astrologian cards) go on the
player picked by Settings > Partners, per action: a named player, or the best job present by a job order
you can edit (default [Estimate]: SAM, PCT, VPR, MNK, NIN, DRG, RPR, BLM, RDM, SMN, MCH, BRD, DNC, then
tanks, then healers). Only party members alive, within 30 y and in line of sight count. The bar tooltip
shows who it picked and why.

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
(within its look-ahead). [Estimate] durations, cooldowns and average multipliers. Solo/dummy: none.

**Per fight** (any fight Mit Planner runs a timeline for, e.g. the current tier: M9S-M12S, Hell on
Rails (Extreme), The Unmaking (Extreme)):
- **Learned schedule:** every pull records when your party's buffs went out, by Mit Planner's synced
  timeline clock (so phase pushes and branches line up). Once two pulls agree within 8 s, that's the
  expected time (last 8 pulls kept, `bursts.json`).
- **Downtime rule:** a buff expected while the boss is untargetable is expected when it comes back
  ([Assumption] parties hold 2-minute buffs through downtime).
- The Pilot tab shows each expected buff and its basis (learned / cycle / opener, after downtime).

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
  changed** (Jay). It's weighed against everything else every GCD, only when it adds more than the same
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
constants, and openers written for level 100 aren't used below it (the planner opens instead).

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
   and tanks 3, ranged/casters/healers 25). If an AoE around you would do **15%+** more than single
   target, counting only enemies that live long enough and the walk (heavier for casters, who can't
   cast on the move), go within **Z** y of the pack's centre (default: the AoE's size).
It never cuts a cast, hands back for 1.5 s when you move yourself, and gives up after 4 s.
The Pilot tab shows what it's doing and why.

## Your stats
GCD length (and so opener step timing) comes from your actual recast: skill/spell speed and haste
included. The value of a guaranteed critical direct hit is worked out from your Critical Hit and
Direct Hit stats (as the game shows them, so level sync counts), using the Allagan Studies formulas;
the Pilot tab shows your rates and the result. A fixed value can be used instead (Settings).

## Boss downtime (from Mit Planner)
When Mit Planner is running a fight timeline (bundled cactbot or one it learned), Combat Pilot asks it
for the upcoming untargetable windows (`MitPlanner.Downtime`). Damage planned inside a window counts
as zero, so it won't start a burst just before the boss leaves, and it spends or holds procs around
it. As Mit Planner's timelines get better (learned timelines now record downtime too), this improves
with no change here. The Pilot tab shows the timeline clock and the downtime it sees.

## Safety
- Something usable but nothing pressed for 2 GCDs (or a planner error): **safe mode**, a fixed
  priority from the job file. Still stalled after 2 more GCDs: **pauses** and says so in chat.
- Kill switch: hotkey or `/pilot pause`.

## Job bar
A bar for your current job (`/pilot bar` shows/hides it):
- **Switches** (iOS style): mode Off/Listen/Live, Running (pause), Engage Wait/Fighting/Any, Burst
  (off = held: the job file's burst list, Warrior: Inner Release and Infuriate; orange when held),
  AoE Off/Auto/Force, Spread DoTs (jobs with a single-target DoT), travel reserve (Warrior: keep 1
  Onslaught), keep raise MP, opener on countdown, auto-move, potions.
- **Layout:** switches stacked vertically by default; the bar's Rows/Stack button flips it (per PC, e.g.
  the Legion Go). The Options button opens Settings.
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
Each job file carries its openers (Warrior: The Balance's All-Around opener, 11 steps). With the bar's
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

## Fight back (0.18.0)
Bar switch **Fight back** (on by default). When you have no enemy targeted, Combat Pilot targets the
nearest enemy (within 30 y) whose target is you, your pet or a party member, and fights it under the
usual engage rules. It never starts a fight with something that isn't already on one of you, and it
leaves an enemy you targeted yourself alone. Each pick is noted in the fight log.

## Jobs
- **Warrior** (and Marauder): patch 7.55 data from the official job guide.
- **Summoner** (0.17.0, first version): level 100, single target. Demis, primals, Energy Drain,
  Necrotize, Searing Light, Lucid Dreaming. Swiftcast is never planned (held for raises; EchoSim never
  uses it either). Pet hits at x0.775 of the tooltip (EchoSim). Carbuncle is summoned whenever it's
  missing (setting "KeepPetOut", on by default): out of combat when you're free, in combat between
  GCDs while standing still and no demi is out. Casts are skipped when BossMod says you'll have to move
  before they finish. Simulator at your 2.34 s GCD: 286 potency/s over 10 min (EchoSim ~279 [Estimate]).

- **Dark Knight, Gunbreaker, Reaper** (0.19.0, first versions; level 100, single target). Potencies
  from the game's tooltips, checked hit by hit against EchoSim on your gear; buttons and statuses as
  RSR presses/reads them. Openers from EchoSim.
  - Dark Knight: Blood and MP (Edge of Shadow keeps Darkside up; Syphon Strike, Carve and Spit and
    Blood Weapon give MP back), Delirium into Scarlet Delirium / Comeuppance / Torcleaver on
    Bloodspiller's button, Living Shadow then Disesteem (Scorn), Salted Earth then Salt and Darkness.
    Darkside is read from the gauge. [Assumption] Living Shadow's simulacrum: 2,870 potency in all,
    counted when summoned. Simulator 291.5 potency/s at 2.50 s (EchoSim ~289.6 without auto-attacks [Estimate]).
  - Gunbreaker: cartridges (6 under Bloodfest), No Mercy, Gnashing Fang combo and Reign of Beasts
    combo on their buttons, Continuations through Continuation's button and always woven right
    after (the next weaponskill ends them), Double Down, Sonic Break, Bow Shock, Blasting Zone.
    Simulator 302.1 potency/s (EchoSim ~303.7 without auto-attacks [Estimate]).
  - Reaper: Soul (kept as stacks of 10) and Shroud, Death's Design on the target, Soul Reaver and
    Executioner into Gibbet/Gallows with their positionals, Enshroud (4 Reapings, Lemure's Slice,
    Sacrificium, Communio, Perfectio), Arcane Circle into Plentiful Harvest and a free Enshroud.
    The last Lemure Shroud is kept for Communio. Harpe and Harvest Moon only when nothing in melee
    reaches. Simulator 364.6 potency/s at 2.47 s (EchoSim ~375 without auto-attacks [Estimate], ~3% short).
- **Monk, Samurai, Viper** (0.20.0, first versions; level 100, single target). Same sources as above.
  - Monk: forms (and Perfect Balance in place of them), the three furies, beast chakra and Nadi into
    Elixir Burst / Rising Phoenix / Phantom Rush on Masterful Blitz's button, Riddle of Fire into Fire's
    Reply, Riddle of Wind into Wind's Reply, Brotherhood, the Forbidden Chakra. Meditates to 5 chakra
    during the countdown. [Estimate] chakra per weaponskill (planned in tenths). Simulator 317 potency/s
    at 1.96 s (EchoSim ~344 without auto-attacks [Estimate], ~8% short).
  - Samurai: the three combos and Sen, Meikyo Shisui (finishers count as combo, Tendo at 100),
    Iaijutsu and Tsubame-gaeshi through their buttons, Higanbana only when its DoT is nearly out,
    Ikishoten into Ogi Namikiri / Kaeshi: Namikiri and Zanshin, Senei, Shinten, Shoha. Meikyo at -14 s
    and True North at -5 s in the countdown. Gyoten (a dash) never planned. Simulator ~337 real potency/s
    at 2.13 s (EchoSim ~370 without auto-attacks [Estimate], ~9% short).
  - Viper: Steel/Reaving Fangs combos with the Honed buffs and the four venoms, Death Rattle,
    Vicewinder into both coils with Twinfang/Twinblood, Uncoiled Fury, Serpent's Ire, Reawaken into the
    four Generations and Legacies and Ouroboros. Simulator ~383 real potency/s at 2.07 s (EchoSim ~397
    without auto-attacks [Estimate], ~3% short).
  - Fuka and Swiftscaled are speed buffs; the planner values them as +13%/+15% damage so it keeps them up.
- **Bard, Machinist, Dancer** (0.21.0, first versions; level 100, single target).
  - Bard: songs (read from the gauge; a new one only when the current has 3 s or less left), Pitch
    Perfect at 3 Repertoire, Hawk's Eye procs, both bites and Iron Jaws, Raging Strikes, Battle Voice,
    Radiant Finale into Radiant Encore, Barrage into Resonant Arrow, Apex/Blast Arrow, Heartbreak Shot,
    Empyreal Arrow, Sidewinder. ~4% short of EchoSim without auto-attacks [Estimate].
  - Machinist: Heat and Battery (stacks of 10), Reassemble on the tools, Hypercharge into five Blazing
    Shots (nothing else while Overheated), Double Check/Checkmate, Wildfire, Barrel Stabilizer into Full
    Metal Field, Chain Saw into Excavator, Automaton Queen ([Estimate] 315 per 10 Battery). Reassemble at
    -1.5 s in the countdown. About level with EchoSim without auto-attacks [Estimate].
  - Dancer: Standard and Technical Step pressed step by step as the gauge asks; Tillana, Dance of the Dawn,
    Finishing Move, Last Dance, Starfall Dance, Saber Dance, the procs and feathers, Fan Dance I/III/IV,
    Flourish, Devilment. ~5% short of EchoSim without auto-attacks [Estimate] (no partner in the simulator).
- **Astrologian: Earthly Star (0.31.0; Jay).** Ground-placed in a weave slot. Dungeons: burst on trash
  pulls, at the pack's centre once it has settled (2+ enemies, not nearly dead); not on dungeon bosses for
  now (to revisit with data). Raids, trials and EX (a Mit Planner timeline running, or 8+ in the party): at
  the arena's centre (the fight map's centre: (100, 100) in M1, M4 and the Gilded Araya), placed 9-13 s
  before a known raidwide so the charged explosion goes off right after the hit; held while a raidwide is
  due inside its recast; otherwise placed for its damage. Set off early when everything in reach is about
  to die. Live solo; with a party (healers not Live yet) it goes in the healing shadow log as a "would".
  Not yet: the pre-pull placement on a countdown (-12 to -4 s).
- **Aggro means the tank has hit them (0.30.2; Jay).** The mid-pull tank HoT also needs the tank to have
  damaged every enemy fighting (from Combat Recorder 0.4.11's new "CombatRecorder.LastHit"), not just to be
  targeted by them: a body pull gives the tank aggro, but the first heal tick pulls the mobs off before
  he AoEs. Without Combat Recorder the HoT is held.
- **No HoT on the tank between pulls (0.30.1; Jay).** White Mage Regen and Astrologian Aspected Benefic on the
  tank only mid-pull, once every enemy fighting is targeting a tank, and with the tank under 90%
  [Assumption: starting line]: a HoT ticking while the tank gathers puts enmity on the healer. Never out of
  combat, so never on the approach to the first pack. Sage's tank shield between pulls stays (no ticks).
- **Healing shadow for all four healers (0.30.0).** Heal kits for White Mage, Scholar and Astrologian (RSR's
  priorities), so the shadow log runs on whichever healer you queue as:
  - White Mage: Regen on the tank between pulls; Temperance (60%) > Benediction (30%) > Tetragrammaton >
    Divine Benison (tank 80%); GCDs Afflatus Rapture > Medica II/III > Cure III > Afflatus Solace > Regen > Cure II.
  - Scholar: Indomitability > Fey Blessing > Whispering Dawn > Excogitation (tank 70%) > Lustrate (60%) >
    Protraction (tank 50%); GCDs Succor/Concitation > Adloquium > Physick.
  - Astrologian: Aspected Benefic on the tank between pulls; Celestial Opposition > Essential Dignity >
    Celestial Intersection (tank 80%) > Exaltation (tank 70%); GCDs Aspected Helios/Helios Conjunction >
    Helios > Aspected Benefic > Benefic II. GCD heals only in an emergency with a co-healer (RSR default for
    AST and SGE; on for WHM and SCH).
  - Not yet: ground-targeted heals (Asylum, Sacred Soil, Earthly Star, Liturgy of the Bell), Aetherpact,
    Astrologian cards (Arrow, Ewer), Horoscope and Lady of Crowns.
  - Healing gauges per kit (Lily, Aetherflow, Addersgall); the replay keeps count of them, and
    "heal-replay auto" uses the kit of the healer you played.
- **Healing shadow (0.29.2).** The shadow log no longer lists Eukrasia as a heal (it also goes before
  Eukrasian Dosis). Replay: level sync respected; each real heal shows the party's HP at that moment, with
  a count of real heals by the lowest member's HP and by party average.
- **Healing shadow fixes from the first replays (0.29.1).** Kardia stays on the tank that has it (it
  flipped between two tanks every 5 s in an 8-man replay); a heal with its own line (Holos 50%, Panhaima
  55%) waits for it instead of going out because 3 people were low. Replay: Addersgall spent on 1 s heals,
  its own shields/Kardion count, names as they were at the time.
- **Healing, step 1: shadow mode (0.29.0; Sage first). Nothing is pressed.**
  - A heal planner with RotationSolverReborn's defaults: single heals under 70% (oGCD) / 65% (GCD), AoE
    heals under 75% / 65% party average when the party is evenly hurt (spread under 25%) or 3+ need one;
    tank first under 45%, another healer or you under 40%; thresholds slide down while a HoT is up; no
    heals when every enemy dies within 8 s unless someone is under 30%; GCD heals only in an emergency
    when there's another healer.
  - Sage's kit (job file "heals"): Kardia kept on the tank; between trash pulls Eukrasian Diagnosis on
    the tank only (Jay); oGCDs Kerachole > Ixochole > Physis II > Holos (50%) > Panhaima (55%) >
    Taurochole (tank 80%) > Druochole > Haima (tank 70%) > Krasis; GCDs Pneuma > Eukrasian Prognosis >
    Prognosis > Eukrasian Diagnosis > Diagnosis.
  - While you play a healer in Listen (you or RSR healing), each call it would make is written to
    fights/<time>-SGE.heal.tsv with the party's HP, next to the heals that actually went out. Option on the
    Pilot tab (on by default); the tab shows the current call.
  - Simulator: "heal-replay SGE <recorder log>" plays a Combat Recorder log through the planner as if it
    stood where the real healer did, and compares: calls vs real heals within 3 s, real overhealing, low-HP
    moments and deaths. CI runs it on a "heal-replay/..." branch (logs never go to main).
- **Reaper dungeon fixes (0.28.4; Alexandria run on 0.28.3).**
  - Moving is measured as speed over at least 0.1 s. The state is read several times a frame and the
    second read always said "still", so casts went out on the move: Harpe was started 3-4 times on
    every walk into a pack and broken each time.
  - Harpe (without Enhanced Harpe) isn't used within 8 y of melee range: walking in is as quick. Enhanced
    Harpe (after a Hell's Ingress/Egress you press) makes it instant.
  - Casts aren't started 3.5-8 y out on melee jobs: auto-move or BossMod's AI walks you in and breaks
    them (Communio broken twice that way in one pack).
  - AoE: Reaper's cones (Guillotine, Grim Reaping, Grim Swathe, Lemure's Scythe, Executioner's
    Guillotine) are 180° (they were counted as 90°, so enemies beside you didn't count), and from 3
    targets the AoE versions go out (new job-file field preferAt): Grim Reaping over Void/Cross Reaping,
    Guillotine over Gibbet/Gallows, Soul Scythe, Whorl of Death, Grim Swathe, Lemure's Scythe. Seen:
    Void/Cross Reaping into 5-6 enemies.
  - Positionals: on a pack (3+ enemies) a positional only counts where you already stand (auto-move
    stands for the AoE there), so Gibbet/Gallows aren't credited a bonus they won't get. A tie between
    two positional finishers (Executioner's Gibbet/Gallows with no Enhanced buff) goes to the side you're
    on: Gibbet had gone out from the rear twice.
  - Arcane Crest is pressed in a weave slot 0.4-3 s before a raidwide (option on the Pilot tab, on by
    default): from Mit Planner's timeline, else an enemy casting a room-sized circle around itself
    [Assumption: cast type 2, range 0, radius 30 y+]. Other jobs can use it with "raidwideShield".
  - Limit Break clicked in Cooldown Grid while Live: the Pilot holds its own presses until it goes
    out (at your target). It was refused every time because the Pilot kept the game's action queue busy.
    Cooldown Grid 0.7.2 also sends your target when it presses the Limit Break itself.
- **Fixes from the first savage-floor runs (0.28.3; Reaper M1, Dragoon M4).**
  - Reaper: the Slice and Scythe combos are blocked while Enshrouded (the game answers "Cannot use yet").
    The planner thought Slice was usable on the last Lemure Shroud whenever Communio couldn't be cast,
    stalled on the refused Slice for 2.7-7.7 s (six times in M1) and fell into safe mode. Spinning and
    Nightmare Scythe are blocked the same way [Assumption]: only the Slice combo was seen refused.
  - Safe mode never starts a cast while you're moving (yourself or BossMod's AI) or when a mechanic is
    due before it would finish: it started Communio mid-walk at 210 s, the cast broke and went again 5 s later.
  - Fight report counts of oGCDs: the button's current action is checked against its own cooldown timer.
    Buttons that change (High Jump to Mirage Dive, Geirskogul to Nastrond, Stardiver to Starcross,
    Dragonfire Dive to Rise of the Dragon) were checked against the old one and logged uses that didn't
    happen (36 Mirage Dives reported in M4, 12 in the game's log). Counts only; no rotation change.
- **Positionals from the game's descriptions (0.28.2).** The tooltip is the authority ("400 when executed from
  a target's flank"): live, Combat Pilot reads each action's positional and bonus from it and corrects a job
  file that disagrees (logged as a warning); offline, the action data records them and the simulator check
  fails any job file that differs. Checked: all 22 positional actions across DRG, MNK, NIN, SAM, RPR and VPR
  already match. Nothing about positionals comes from RSR (BossMod's AI gets them from Combat Pilot, 0.28.0).
- **Role actions in every job (0.28.1).** Every job file now lists all of its role's actions (tank, melee,
  physical ranged, caster, healer). True North, Lucid Dreaming and Swiftcast work as before; the rest are
  known but never planned (Mit Planner, Cooldown Grid or you press them). Black Mage was missing Lucid Dreaming;
  Monk, Reaper and Viper True North (0.28.0). The simulator check now fails any job file missing one.
- **Dungeons (0.28.0)**, from Jay's first Mistwake run (Viper, AutoDuty, WAR/DNC/SCH party):
  - **Positionals with AutoDuty:** BossMod's AI (AutoDuty's movement) takes its positional from RSR, which is
    unloaded while Live, so it parked you anywhere: 20 of 43 boss positionals missed, never True North.
    Combat Pilot now sets the AI's positional for the next positional GCD within two (Any on packs) and a
    0.5 y margin from danger zones, through BossMod's temporary settings (never saved; your own values come
    back when Combat Pilot leaves Live). Monk, Reaper and Viper also get True North (it was missing).
  - **Gathering hold:** the job's 2-minute burst list and potions wait while the pull is still being gathered:
    the centre of the fighting enemies moved 1.5 y+ in the last second or one joined in it [Estimate], at most
    10 s from the pull. Judged by the enemies, not by who moves (a fidgety tank doesn't hold it). One enemy never
    holds. The log shows "held: pack gathering (...)".
  - **Auto-move:** spots need BossMod-safe ground 0.5 y around them; standing in an AoE with nothing else moving
    you, it steps out to the nearest such spot, and attacks no longer stop that walk. Pack mode: with 2+
    enemies and an AoE around you next, it goes to the safe spot nearest the pack's centre that reaches the
    most (instant jobs for any enemy more, casters when it beats the walk); positionals and target spacing
    are ignored there. With BossMod's AI only following your target (AutoDuty), that no longer counts as a
    mechanic: the pack walk is Combat Pilot's (BossMod's movement held for that walk only), positionals stay
    BossMod's (fed as above).
- **Dancer dances (0.27.2).** Live 0.26 (Dec 1): Technical Step went out but the press call said no, so
  the sequence waited on step 1 until its 4 s timeout and then took the dance over ("timed out at step 1/6",
  "took over a Technical Step under way"; 6.7 s idle before one Technical Step, the opener off script). The
  sequence now goes by the gauge: once the dance is under way it moves past step 1 whatever the press
  returned. A press that returns false is noted in the fight log with the game's status. The opener allows a
  multi-button step its own length (Technical Step ~7 s) before calling it off script.
- **Dummy-run fixes (0.27.1)**, from Jay's Dec 1 runs (RPR, BLM, DNC, MCH, SGE on 0.26.0):
  - **No AoE on one target when its single-target version is ready.** Job files name it (`aoeOf`:
    Guillotine -> Gibbet/Gallows, Dyskrasia II -> Dosis III, Scattergun -> the Heated combo, High Thunder II ->
    High Thunder, Moulinet -> Riposte, ~60 pairs across all jobs). Live, every one of those AoE presses hit
    only the dummy. The fight log now records "AoE reach N (action)" on every decision.
  - **Reaper: Shadow of Death 7 a minute live** (GCD 2.35 s; the checks ran at 2.47 and missed it). Lemure Shroud's
    end-of-plan value was 550, almost a full Void Reaping, so plans that spent the Enshroud looked worse than
    stalling. Now 300 (gain over a filler, per the job checklist). Simulator at 2.35: 341 -> 389 potency/s;
    level 84: 224 -> 259.
  - **Red Mage at 2.47 s:** a one-target Moulinet left 2 Mana Stacks, which blocked every later melee combo
    (Riposte required no stacks). Now only 3 stacks block it, as in game. 246 -> 281 potency/s at 2.47.
  - **Pictomancer:** Rainbow Bright's end value 800 -> 500, so Rainbow Drip lands inside Starry Muse.
  - Every job checked at GCDs 2.30-2.50: damage now rises as the GCD gets faster for all 21.
  - Combat Recorder 0.4.9: your target counts as an enemy (dummies logged 0 enemies).
- **Level sync, part 2 (0.27.0).**
  - **Potencies at your level from the trait table.** The public game data only has level-100 tooltips, but
    every trait that raises a potency says so ("Melee Mastery II, 94: Heavy Swing to 240"). Job files now
    carry `potencyAt` / `dotPotencyAt` tables (`tools/sim/add_trait_potencies.py`, 179 actions across 19
    jobs). Live: if Dalamud's evaluator already returned the tooltip at your level, the game's number wins;
    if it came back at the level-100 value, the table is used (Job data tab: source "trait"; disagreements
    go to the log). Below a trait's first level the base isn't in the data, so the first trait value is used
    [Estimate: an upper bound]. Combo potencies move by the same amount [Estimate].
  - **Missing low-level actions:** Black Mage Fire and Blizzard (below 60/58) and Fire II / Blizzard II (below
    82); Bard Venomous Bite / Windbite (Iron Jaws refreshes those below 64), Quick Nock, Wide Volley; Machinist
    Rook Autoturret (below 80, [Estimate] 74 potency per 10 Battery); Summoner Aethercharge (below 58) and
    Dreadwyrm Trance (58-69, no pet hits), both pressed on Aethercharge's button like RSR.
  - **Black Mage 60-79 stuck in Umbral Ice** (pre-existing): at a 2.5 s GCD (normal when synced) the Fire
    phase without Despair/Xenoglossy is longer than the 30 s look-ahead, so it spammed Blizzard IV (~20 a
    minute). Look-ahead is now 42 s below 80 (job file `horizonSecondsAt`; level 80+ unchanged). Simulator
    at 60: 134 -> 169 potency/s. Freeze only grants Umbral Hearts from 58.
  - Simulator at level 100 unchanged (all 105 expectations identical). Per-level table in the project doc.
- **Level sync (0.26.0).** Older versions of actions for synced content, from the game data (tooltip
  potencies at the level they're used): healers' fillers and DoTs (Stone→Glare III, Aero→Dia, Ruin→Broil IV,
  Bio→Biolysis, Malefic→Fall Malefic, Combust→Combust III, Dosis/Eukrasian Dosis/Phlegma I-II...), Thunder
  I-IV, Ruin I-II and the Gemshine/Summon I spells, Slug/Clean Shot, Heat Blast, Spread Shot, Bootshine/True
  Strike/Snap Punch with their Fury bonuses, Elixir Field / Flint Strike / Tornado Kick, Verthunder/Veraero/
  Scatter, Fuga, Flood of Darkness, Arm of the Destroyer, Howling Fist. Below 82 the healers had nothing to
  cast; below 96 Viper's Reawaken never started (4 Anguine Tribute, not 5); below 100 Summoner never
  summoned Bahamut; Reaper at 80-89 spends all five Lemure Shroud (no Communio). Names that point at a newer
  action (Blazing Shot's Double Check, Clean Shot's combo) resolve to the older one that's bound.
  Simulator: `SIM_LEVEL=80 dotnet run -- run WHM` (and `trace`); level table in the project doc
  `claude/combat-pilot-level-sync.md` [Estimate: the simulator still uses level-100 numbers for actions
  that only gain potency from traits].
- **Dancer Esprit (0.25.6).** Cascade/Fountain/Windmill/Bladeshower give 5 Esprit, the procs 10 (was 10 for
  everything): the live run spent ~108 Esprit a minute solo, the simulator had ~160. Saber Dance 1.8 a minute
  in the simulator now, 1.7 live.
- **Reaper live fix (0.25.5).** Soul Reaver and Executioner end on any other weaponskill (live: a Soul Slice
  between Unveiled Gibbet and Gibbet lost the Soul Reaver; Executioner's Gibbet/Gallows 0.3 a minute
  instead of ~1.8). Statuses that end on the next GCD now survive a GCD that uses them.
- **Ninja AoE, damage over time on packs (0.25.4).**
  - Ninja: Doton and Hollow Nozuchi added (job-file "minHits": Doton is only worth it on 2+ enemies).
    Icy Veins (7.55) puts the AoE weaponskills at 3 targets; with positionals hit, single target is still
    close at 3 by potency, so the planner mixes them at 3 and goes AoE at 4+ [Estimate].
  - The simulator counts an AoE's damage over time on every enemy it hit (Doton, Bow Shock, Bioblaster).
- **Fixes from Jay's Black Mage and Dancer runs; AoE at 2-5 enemies (0.25.3).**
  - The simulator checks every job alone and on packs of 2, 3, 4 and 5 enemies (fights/pack1-5.json).
  - Black Mage: the fire spells keep the job file's potencies (Astral Fire III's x1.8 included); live the
    tooltips' base numbers replaced them (Fire IV 300 instead of 540), so the planner looped Fire III /
    Paradox (-17% live). Job-file field "keepPotency"; also used for Apex Arrow (its tooltip says 140, the
    minimum) and Viper's Generations (480 in the tooltip, 680 in order).
  - Dancer: a dance finishes only once the gauge counts all its steps (right after a step the next one can
    read 0 for a moment, and Technical Finish went out after 2 of its 4 steps); a dance already over ends
    the sequence; sequence timeouts are noted in the fight log.
  - Scholar: Ruin II only while moving.
- **AoE (0.25.x), role by role.** The planner already chooses single target or AoE by how many enemies
  each action hits; the job files now carry the AoE actions, and the simulator checks every job on a
  trash pack of 3 and of 5 enemies (fights/pack3.json, pack5.json; no opener, as there's no countdown).
  - Tanks (0.25.0): Dark Knight (Unleash / Stalwart Soul, Quietus, Impalement in Delirium, Flood of
    Shadow, Abyssal Drain), Gunbreaker (Demon Slice / Slaughter, Fated Circle into Fated Brand; Double Down
    and the Reign combo fall off per extra enemy); Paladin and Warrior already had theirs.
  - Melee (0.25.1): Monk (Shadow of the Destroyer / Four-point Fury / Rockbreaker by form, Enlightenment),
    Samurai (Fuko, Mangetsu / Oka, Tenka / Tendo Goken and Kaeshi, Kyuten, Guren), Reaper (Spinning /
    Nightmare Scythe, Whorl of Death, Soul Scythe, Grim Swathe, Guillotine, Grim Reaping, Lemure's Scythe),
    Viper (the Maw combo, Last Lash, Vicepit into the Dens and Threshes); Dragoon and Ninja already had theirs.
  - The simulator now reads the "N% less for all remaining enemies" fall-off from tooltips, as the plugin does.
  - Ranged, casters and healers (0.25.2): Bard (Ladonsbite, Shadowbite, Rain of Death), Machinist
    (Scattergun, Auto Crossbow, Bioblaster), Dancer (Windmill / Bladeshower, Rising Windmill, Bloodshower,
    Fan Dance II), Black Mage (High Blizzard II, Freeze, High Fire II, Flare into Flare Star, Foul, High
    Thunder II), Red Mage (Verthunder II / Veraero II, Impact, the Enchanted Moulinet combo), Pictomancer
    (the II colour spells), Summoner (Tri-disaster and the demi Flares, Precious Brilliance, Energy Siphon,
    Painflare), White Mage (Holy III), Scholar (Art of War II), Astrologian (Gravity II), Sage (Dyskrasia II).
- **Fixes from Jay's first run of every job (0.24.0).**
  - Gauge timers (job-file status "every"): Black Mage's Polyglot (30 s), White Mage's lilies and Sage's
    Addersgall (20 s) come from the gauge's own timer, live and in the simulator. Black Mage had been
    switching Fire III / Blizzard III back and forth for Polyglot and Paradox that never came (-22% live);
    Paradox now needs 3 Umbral Hearts.
  - Machinist (and any job whose combo the game reports by its base action, e.g. Split Shot for Heated
    Split Shot): the combo is named by the job's own action, so Heated Slug/Clean Shot are used (live it
    pressed Heated Split Shot 120 times, -15%).
  - Dancer: a dance under way is always finished (taken over if needed; the step timeout restarts on each
    press), and the dance partner is picked and kept: Viper first, then the job order; with "By damage"
    on, whoever does 5%+ more than every other party DPS over 45 s (Combat Recorder's meter). Both
    switches on the bar.
  - Scholar: Eos isn't resummoned during Dissipation (she comes back by herself).
  - Sage: Eukrasia counts as used on yourself (it never went out at 6.6 y: no Eukrasian Dosis all fight).
  - Bard: the Wanderer's Minuet may cut Army's Paeon (the 120 s song cycle).
  - Astrologian: the Balance / the Spear are played (they were held for their own value).
- **White Mage, Scholar, Astrologian, Sage** (0.23.0, first versions; level 100, single target, damage only).
  - Live only solo: with a party they listen instead (job-file "liveSoloOnly"), since nothing here heals.
  - White Mage: Glare III, Dia, Presence of Mind into Glare IV, Assize, lilies (Afflatus Solace on
    yourself) into Afflatus Misery. Scholar: Broil IV, Biolysis, Chain Stratagem into Baneful Impaction,
    Aetherflow/Dissipation into Energy Drain; Eos kept out (pet upkeep). Astrologian: Fall Malefic,
    Combust III, Astral/Umbral Draw with the Balance/the Spear on yourself and Lord of Crowns, Divination
    into Oracle (Earthly Star and Lightspeed left out). Sage: Dosis III, Eukrasia into Eukrasian Dosis III,
    Phlegma III, Psyche, Pneuma; Addersgall to Druochole on yourself for MP.
  - Checked against Jay's EchoSim runs (106.4 damage per potency): White Mage and Scholar level, Astrologian
    ~2.5% short (no Earthly Star), Sage ~2% over [Estimate]. RSR's healer rotations weren't reachable to
    cross-check [Assumption].
- **Fixes from Jay's Red Mage run and job switching (0.22.5).**
  - Openers on countdown fired only on the first countdown after loading: the "already fired" flag was
    only cleared while a countdown was up. Every later countdown (another job, a reset fight) did nothing
    and showed the old job's opener status. Cleared when no countdown is running; a job change also
    resets the opener.
  - Red Mage: Manafication gives Magicked Swordplay (the next enchanted combo free), not mana; Verthunder
    III/Veraero III only instant (the planner had hard-cast them, 4.8 s each, ~26 s lost in 20 min); not
    at 3 Mana Stacks (the button is Verflare) and Jolt III not while Grand Impact is ready (the button is
    Grand Impact). Simulator ~289 potency/s, level with EchoSim [Estimate].
  - Job-file "freeWith" also waives stack costs.
- **Fixes from Jay's second Pictomancer run (0.22.4).**
  - Pictomancer opener: Striking Muse in the countdown (2 s); after the in-combat motif only Starry Muse
    is woven (a 3 s motif leaves room for one). Hammer stacks valued lower so the planner spends them
    before they run out. Downtime motifs are painted while moving out of combat (they're instant then).
  - Red Mage opener: Vercure on yourself at -4 s for Dualcast, Veraero III instant on the pull.
  - Openers hand over to the planner at once when a step can't go (its buff never came), instead of
    waiting two GCDs.
  - status.log (next to the fight logs): every change of what the pilot is doing, with job and mode, so a
    fight that never started can be explained. A chat line on each job change says its mode.
- **Fixes from Jay's Pictomancer / Monk notes (0.22.3).**
  - Downtime upkeep (job-file "downtime"): with no enemy to hit, in or out of combat, Monk builds
    chakra to 5 and Pictomancer paints any missing motif.
  - Pictomancer: Comet in Black pressed by its own id (through Holy in White's button the game sent
    Rainbow Drip instead, which stalled the pilot into a pause); countdown motifs the game refused are
    tried again (up to 5 times, 0.6 s apart) until the canvas shows.
  - A stall pause no longer carries over to another job (Red Mage after Pictomancer "wouldn't run").
- **Live fixes from batch 2 (0.22.2).**
  - Monk: the opo-opo actions only in Opo-opo form (or Perfect Balance / Formless Fist / no form). Live it
    had pressed Dragon Kick 10.6 times a minute, often in Raptor or Coeurl form, skipping Demolish.
  - Samurai: Hissatsu: Senei is a 60 s cooldown in game (the live log shows it every 60-65 s); the data
    dump the simulator uses says 120 s, so the simulator now takes 60 (tools/sim LIVE_FIXES).
- **Live fixes from batch 1 (0.22.1).**
  - Dark Knight: Comeuppance and Torcleaver are lost on any other GCD (the planner had slipped a Syphon
    Strike in and lost Torcleaver 6 times out of 11); they also need Delirium up.
  - Gunbreaker: the same for Noble Blood and Lion Heart (8 of 10 Reign of Beasts chains were broken).
  - Viper: the Generations go in order by Anguine Tribute and Ouroboros comes last (it had pressed
    Ouroboros straight after Reawaken every time); the coils' combo breaks on any other GCD; Uncoiled
    Twinfang before Twinblood; Vicewinder counted as a 3.0 s GCD (the report's 7 s of "lost" time was
    really Vicewinder's longer recast).
  - New job-file field "gcdRecast" for GCDs on charges with a longer recast.
- **Black Mage, Red Mage, Pictomancer** (0.22.0, first versions; level 100, single target).
  - Black Mage: Astral Fire/Umbral Ice, Umbral Hearts, Polyglot and Paradox read from the gauge; Fire III
    in, Fire IV for Astral Soul, Flare Star at 6, Paradox, Despair; Blizzard III/IV in ice; High Thunder
    from Thunderhead (refreshed with 4 s or less left), Xenoglossy, Amplifier, Manafont, Triplecast, Ley
    Lines. Fire III at -4 s in the countdown. ~6% short of EchoSim [Estimate] (Polyglot timer simplified).
  - Red Mage: Black/White Mana and Mana Stacks read from the gauge; Jolt III / Verthunder III / Veraero III
    with Dualcast, Verfire/Verstone procs, Acceleration into Grand Impact, the enchanted combo (only from
    50/50 mana), Verflare/Verholy, Scorch, Resolution, Embolden into Vice of Thorns, Manafication into
    Prefulgence, Fleche, Contre Sixte, Engagement, Corps-a-corps. Mana is kept within 30 of each other.
    Veraero III at -5 s in the countdown. ~4% short of EchoSim [Estimate].
  - Pictomancer: motifs painted during the countdown, the RGB and subtractive combos, Holy/Comet, the
    hammers, Living Muse into Mog of the Ages/Retribution of the Madeen, Starry Muse into Star Prism and
    Rainbow Drip. ~8% short of EchoSim [Estimate] (Starry Muse's faster casts aren't modelled).
- Planner (0.22.0): a grant can be skipped while a status is up ("unlessStatus": Red Mage's Dualcast only
  from hard casts), and a condition can compare two statuses' stacks ("stacksVs"/"maxLead").
- Planner (0.21.0): chance procs (the simulator rolls them with a fixed seed; the look-ahead counts their
  expected worth), several damage-over-time effects per action (Iron Jaws), potency per stack used
  (Automaton Queen), several recasts shortened by one action, effects that pay on every weaponskill
  without using a stack, and the "Dance Step" sequence button.
- Planner (0.20.0): job-file conditions "any"/"all", "maxLeft" (a status about to run out), guaranteed
  crits per action, "comboWith" (Meikyo Shisui), and pre-pull presses during the countdown.
- Planner (0.19.0): a proc the next weaponskill throws away is woven at once (Gunbreaker's
  Continuations); new job-file fields: stack thresholds and stack costs, statuses that end on the
  next GCD, a gauge cap raised by a buff, MP and gauge per weaponskill (Blood Weapon).

## Not done yet / unverified
- Unverified in game: tooltip potency parsing, RSR's `/rotation off|auto` commands, the oGCD-use
  detection used for reports, the 0.65 s weave timing.
- [Estimate] values: party buff multipliers, the
  leftover-value numbers in the job file (gauge point, procs, buff time).
- No targeting (uses your current target; DoT spreads go on other enemies without changing it), no
  prediction of downtime yet, no time-to-kill for bursts (it may start a burst on a dying pack; DoTs do
  use time to kill since 0.32.0).
