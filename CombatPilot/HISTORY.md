# Combat Pilot: version notes
What each version changed and why, moved here from the README. It's long: search it by job, ability or
version instead of reading it through. New notes go at the top of the list. The README describes how
Combat Pilot works now; where an older note disagrees with a newer one, the newer one holds.

- **Healing and Mit Planner answer each hit once (0.51.0, with Mit Planner 0.15.0).** Mit Planner now says which planned press
  answers which hit, on whom and until when (`MitPlanner.UpcomingHitsV3`), and Combat Pilot leaves that hit alone while the press
  can still land. It takes over when the press is missed, its shield is gone, or someone is close to dying. A plan alone no
  longer counts as protection. Also: a co-healer's cast counts only for whom it reaches and not before a hit that lands first;
  Dark Knight keeps 3000 MP for a planned The Blackest Night within 15 s and spends Dark Arts as free; an invulnerable boss
  isn't attacked and your opener waits a few seconds for a target that comes back; a stall no longer pauses Combat Pilot, it
  keeps retrying and says so in chat. Your own pause now stays on when you change jobs. Tested offline only.
- **Raid buffs no longer drift out of the party's two-minute burst (0.50.11).** The planner scored your raid buff by your own
  damage only, so it let one slip whenever that was worth a little to you, and the slips added up. Now each second a ready
  raid buff sits unused costs a plan what the rest of the party would lose (`Engine/RaidBuffs.cs`, [Estimate]: about 0.7 s
  of your own damage in a full party, less in a small one, nothing alone or on enemies about to die). It covers all 12 raid
  buffs, and Devilment for your dance partner. In a party two presses also wait for their partner when it's ready or under 20 s
  away, unless it's held on the bar or the enemies die first: Radiant Finale (110 s) goes out right after Battle Voice, Devilment right after the dance
  (new job-file field `with`). Simulated for 520 s, how far the fifth use had slipped, before and after (average of three GCD
  speeds, 2.4 to 2.48): Technical Step 16 to 5 s, Monk 10 to 4, Pictomancer 9 to 4, Red Mage 8 to 3, Dragoon 7 to 3, Ninja
  4 to 2; Radiant Finale 25 s early to 2 s late. Reaper, Summoner, Astrologian and Scholar were already within a second of
  what their GCDs allow. Own damage +0.2% on average (-0.3% Ninja to +1.2% Bard, inside the simulator's noise). Below 100
  Bard loses up to 1.6% of its own in exchange. Alone nothing changes.
  Not tried in game.
- **Your raid buff waits where parties hold theirs (0.50.10).** In four fights top groups keep their 2-minute raid buffs for
  a reason the boss-downtime rule can't see: Guardian Arkveld (extreme; third burst at 271 s instead of 247), Red Hot and Deep
  Blue (M10 savage; fourth, when the boss returns), Enuo (extreme; third, after the adds) and Zelenia (extreme; second, after
  the adds). There Battle Litany, Brotherhood, Arcane Circle, Embolden, Technical Step, Searing Light, Starry Muse, Battle
  Voice, Radiant Finale, Divination, Chain Stratagem and Dokumori wait for that moment, on Mit Planner's clock. The dance
  starts early so its finish lands on time, and Devilment waits with it. Other cooldowns stay with the planner. Your own
  party's learned times win over the table; the wait ends early when half of the party's other raid buffs are out, never
  lasts over 45 s, and doesn't happen without another raid buff in the party. The party's buffs are expected at that time
  too. Times: median Divination / Chain Stratagem press of 14-16 top FFLogs kills a fight. Simulated Arkveld, 11 jobs: the
  buff goes out 0 to 3 s after the party's instead of about 25 s early, for -0.2% of your own damage on average (-1.0% Reaper to
  +0.7% Red Mage, inside the simulator's noise). Radiant Finale is the exception: its 110 s recast has drifted ahead of the
  hold by then. Not tried in game.
- **Auto-move no longer stands just out of reach for lack of a spot (0.50.9).** In Dec 26 runs a melee stood 1-4 y out for
  up to 10 s on safe ground with "no safe spot meets the rules". Three rules could cause that: the "stay near a party member"
  distance when that member is off elsewhere (it now gives way to being on the target; AoEs and floor still never do), a dead
  party member used as that anchor (skipped), and a target range under 2.3 y, which put every melee spot outside its own rule
  (Dragoon had 2 y). The logs don't say which one hit, so "no spot" now counts what each rule turned down. Not tried in game.
- **Monk's chakra as the game gives it (0.50.8).** Checked against a level-100 log (297 weaponskills): Leaping Opo always
  opens a chakra, other weaponskills about 15% of the time (was planned as 30%), and Brotherhood adds one to every
  weaponskill for its whole 20 s (the look-ahead counted it on one weaponskill only). This corrects the forecast; it isn't a
  damage gain: with these rates in the simulated fight, the old and new planner do the same within 0.4%. The gap to EchoSim
  (~6%) was mostly the estimate: the best rotation a search over the whole fight found is about 1.4% ahead of the planner. Saving Perfect
  Balance for Riddle of Fire was tried and left out (-0.4% to +0.5%, no steady gain). The level-sweep floors were re-recorded
  for Monk because the old ones assumed too much chakra, and the 4-enemy check allows up to 2.8 Shadow of the Destroyer a
  minute (was 1.9; 5 presses in 2 minutes, same damage). Not tried in game.
- **Pictomancer's faster casts in Starry Muse (0.50.7).** Starry Muse now gives 5 Hyperphantasia (from level 82) and
  Inspiration: aetherhue spells cast and recast 25% faster and Star Prism recasts 25% faster. Holy in White and Comet in
  Black use a stack but keep their speed (the official job guide lists only aetherhue spells and Star Prism). Rainbow Bright
  now comes from using the fifth stack (from 92) instead of from Starry Muse itself, as in game, and the planner counts 400
  potency against each stack it would leave unused [estimate]. Live, the GCD length is read from a spell Inspiration does
  not shorten, so the haste is not applied twice. Simulator, level 100: single target 264.6 to 272.4 potency/s (+3%),
  packs of 2 to 6 from +0.5% to +4.5%; level 90 single target +2%. Not tried in game.
- **Plans around the boss leaving (0.50.6).** Combat Pilot now asks BossMod Reborn's fight module when the boss will go
  untargetable and when it returns, and uses Mit Planner's timeline when BossMod has nothing. With that it holds a cooldown
  whose buff or stacks the boss would mostly miss, when waiting costs less than pressing (a short wait against a long
  recast), stops counting DoT ticks and damage buff time that fall while the boss is away, and names what it holds in the
  fight log ("held for the boss to come back"). In 63 simulated 8-minute fights with three made-up downtime patterns the
  average gain was 0 to 0.6%; most jobs moved 0 to 1% and a few gained up to 3.7%. Manafication is pressed when half its
  GCDs land, which took Red Mage from losing up to 2.8% to at most 1% (what is left is Embolden waiting for the party,
  whose damage the simulator does not count). With an enemy in front of you that can be hurt, "away now" from either source is
  ignored, and a boss more than 5 s late to leave is no longer waited for; nothing is held when the boss should die before it
  would leave. Not tried in game yet.
- **Sprint out of AoEs (0.50.5).** New bar switch, "Sprint out", on by default. Standing in an AoE while Live, Combat Pilot takes
  the distance to the nearest safe spot and BossMod's time until it goes off, and presses Sprint when walking won't make it and
  Sprint will. Not when even Sprint is too late, and not when your Mit Planner plan has Sprint within the next minute (Mit Planner
  0.14.6 lets a plan hold Sprint). The math goes in the fight log. BossMod Reborn 7.5.8.39 only gives the time of the soonest
  danger zone anywhere, so with several zones it can think there is less time than there is. Not tried in game yet.
- **Auto-move never walks to a friendly (0.50.4).** Targeting a party member by accident with auto-move on could walk you to them:
  auto-move went by the last read of the fight, up to a GCD old, which still said there was an enemy to work on. It now asks the
  game about the target you have now, and a walk already under way also stops if you target a friendly as combat ends.
  Follow is unchanged. The cause is from reading the code; the logs do not record it. Not tried in game yet.
- **Doesn't turn back into a gaze (0.50.3).** In Abyssos: The Eighth Circle (Dec 26, Dragoon, on 0.49.0) a gaze petrified you for
  2.7 s. BossMod had turned you away only about 0.2 s before it hit. Combat Pilot knew nothing about gazes: it turns you to the
  target within 0.3 s of facing away, and before every attack. The log doesn't show whether that is what made the turn late.
  Now, when something else turns you 45 degrees or more away from the target while you stand still, Combat Pilot leaves your
  facing alone and holds attacks for 0.7 s, and the fight log notes it. Heals and buffs still go out. Not tried in game yet.
- **Red Mage walks in for its melee combo, and healers stop healing a swallowed player (0.50.2).** From the owner's Dec 26 runs.
  Red Mage (AAC Heavyweight M3): the enchanted combo was ready for 169 s and out of reach for 87 s of that, 60 s of it standing
  5-9 y out while auto-move said "in range". Auto-move now walks a Red Mage into melee reach once the combo can be pressed, if a spot there is
  safe (job file: `stepInFor`). The planner also learned that the enchanted combo uses up Dualcast (it does in the log), knows Enchanted
  Reprise (only when nothing better can go out, such as on the move), and no longer spends 20/20 mana on Enchanted Moulinet
  against one target while Reprise can go out. Simulator, with that run's walking and time out of reach: about 1% more from the planner
  changes; walking in isn't in that number.
  Red Mage's floors in the level sweep are re-recorded, since the old ones came from a simulator that let the combo keep Dualcast:
  three results sat up to 0.5% under them. With that counted, the planner before and after does about the same at 50-90.
  White Mage (Abyssos: The Fifth Circle): four Regens and a Tetragrammaton went out on a Samurai the boss had swallowed,
  and healed nothing. After two heals in a row that don't move someone's HP, they're left out for 6 s, then tried again (every healer).
  Not tried in game yet.
- **Red Mage raises (0.50.1).** Combat Pilot never pressed Verraise. Live, a dead party member now gets it, only
  instant: with Dualcast or Swiftcast up, else Swiftcast is pressed, else the next cast's Dualcast. With nothing to cast at
  (between pulls) and Swiftcast down, Vercure on yourself makes Dualcast. 3 s after the death, so a healer's raise can land
  first. Not tried in game yet.
- **Dash back (0.50.0).** New bar toggle, off by default: uses the job's dash to its target (damage or not) to get back
  after a mechanic, once you're heading in from 6 y or more. Never into or through an AoE BossMod knows, onto no floor, with a
  knockback within 4 s, or without BossMod. The fight log notes each dash and why one was held. The "Keep ..." switch
  (a charge kept out of the damage plan) now says dash back uses that charge, and shows only on jobs whose dash the plan
  spends for damage (Warrior, Paladin, Red Mage). Not covered: Ninja's Shukuchi (aimed at the ground) and Reaper's Hell's
  Ingress (a fixed distance). Not tried in game yet.
- **Viper keeps an Uncoiled Fury for when you're pushed out (0.49.1).** In San d'Oria: The Second Walk (Dec 26) both
  Rattling Coils went out in melee range, then a mechanic pushed you out and the Pilot pressed Writhing Snap (15 times on
  the last boss). One coil now stays in hand on a single target you can reach, until about 15 s before it dies (job file:
  `keepForRange`). Also, Uncoiled Fury doesn't drop a readied Hunter's or Swiftskin's Coil (seen in the same log); the
  planner thought it did (`keepsReady`). Simulator, on that run's four bosses with the same time out of reach: about 1.5% more
  on average (0 to 2.3% per boss), and no change on a dummy.
  Not tried in game yet.
- **Follow is its own toggle, and works between packs (0.49.0).** Nothing followed the party before: auto-move's
  "stay near a party member" rule only applied with an enemy targeted and a fight on, so it did nothing between
  packs. A new Follow switch on the bar walks you after the party member you're targeting, a name from Settings >
  Movement, or the tank. Auto-move stays as it was. Not tried in game yet.
- **Fewer wasted heals in normal content, and room for the plan (0.48.4).** From the owner's Dec 26 healer runs (three normal
  raids as Astrologian, a dungeon as Scholar). Normal raid-wides and busters were counted at 60% and 100% of max HP; they
  took 25-50% and 20-40%, so full parties got Helios Conjunction, Benefic II and Essential Dignity ahead of them. Mit Planner
  0.14.3 now sends sizes by how hard the content is. A group shield or regen that Mit Planner (or you) pressed counts at once,
  so a second Helios Conjunction no longer follows 2.5 s later. Energy Drain leaves the Aetherflow a planned Sacred Soil
  needs. The healing log also shows upgraded spells going out (Helios Conjunction, Concitation). Not tried in game yet.
- **No more stops of about 9 s in fights with helper enemies (0.48.3).** In Abyssos: The Eighth Circle (Astrologian, Dec 26)
  nothing was pressed for about 9 s, four times. The fight spawns enemies with no cast data, reading their cast bar threw
  an error every frame, and each error ended the whole tick. Those enemies are now skipped (`Shared/CastBar.cs`, also in
  Mit Planner 0.14.2, whose timeline stopped syncing in the same moments), and an error in the healing watch no longer
  stops the rotation. Any job could have hit it. Not tried in game yet.
- **Makes room for Mit Planner's planned GCDs (0.48.2).** Healers, Live: while Mit Planner (0.14+) presses a planned GCD
  shield or heal (Eukrasian Prognosis, Afflatus Rapture, Macrocosmos...), the next GCD slot is left to it instead of racing it
  for the slot (IPC `MitPlanner.GcdClaimed`, at most 6 s per press). Weaves go on as usual. Not tried in game yet.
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
- **Level sync, part 6 (0.37.0): healers' damage at every level.** White Mage, Scholar, Astrologian and Sage in
  the level sweep (Astrologian from 30, Sage from 70), with floors.
  - **Openers for 50-90** (Sage 70-90), picked and cut to length as for the other roles: the pre-pull cast
    (Stone, Ruin, Malefic, Dosis and their upgrades) on the pull, then the planner's own sequence.
  - **White Mage below 74.** Thin Air was missing: it's in now (level 58, 2 charges; the next spell costs no
    MP) and is planned below 72, where the MP runs short. Below 72, MP left is worth more to the planner
    ([Estimate] 0.25 potency a point, was 0.03), so Thin Air and Lucid Dreaming get used. Afflatus Solace no
    longer counts toward a Blood Lily below 74 (Transcendent Afflatus, 74), and a Lily is worth nothing to
    damage there, so the planner stops spending GCDs on Solace for damage. Level 70 dummy: 20 s of lost GCDs
    -> none, 119 -> 128 potency/s; level 60: 111 -> 113.
  - **Potency check now fails the build.** A job file potency that differs from the level-100 tooltip, or
    from the end of its own trait table, fails the simulator check (it only printed a note before). A number
    meant differently sets keepPotency with the reason beside it: Reaper's Plentiful Harvest is 1000, the
    full-stack value the tooltip gives ("up to 1,000").
  - Simulator: the cross-level check can take a documented exception (levels.json crossExceptions); Scholar's
    2-enemy pack at 60 has one: in a pack's last seconds the planner swaps Art of War for Broil from 54 up.
- **Level sync, part 5 (0.36.0): ranged and casters at every level.** Bard, Machinist, Dancer, Black Mage,
  Summoner, Red Mage and Pictomancer in the level sweep (Dancer from 60, Red Mage from 50, Pictomancer from 80).
  - **Openers for 50-90** (Dancer 60-90, Pictomancer 80 and 90, Machinist also 96). Picked as for melee, then
    each cut to the length that did best against the planner opening by itself at the start, middle and end of
    its level band (with party buffs every 2 minutes). Some are just the pull (Bard 80, Dancer 60 and 70,
    Pictomancer 80, Red Mage 50), where any longer script did worse than the planner. Red Mage's two-step 60
    opener plays from 60 to 89 (it beat the longer 70 and 80 ones there). Bard has none at 50 (even the pull
    alone did 1% less than the planner opening by itself), so below 60 the planner opens.
  - **Black Mage below 92: Thunder.** Thunderhead came only from 92 in the job file, so Thunder and Thunder III
    were never cast below it. The tooltip says Thunderhead comes with every change into Astral Fire or Umbral
    Ice, at any level. With the element traits below, 60-90: +3% to +19%.
  - **Black Mage element traits by level** (Aspect Mastery I-III): Umbral Ice III halves fire casts and Astral
    Fire III halves ice casts (from 35; Fire III out of Umbral Ice was a 3.5 s cast); below 35 Fire II and
    Blizzard II give one stack, ice spells give back 2,500 MP (5,000 from 20), and Fire's potency is Astral
    Fire I's or II's. Triplecast and Swiftcast no longer drop High Fire II and Flare to their tooltip potency
    (100 and 240) when they only remove the cast. Look-ahead 42 s up to 89 (was up to 79). Level 50: 96 ->
    139; level 100: 234 -> 236; packs of 4-5 at 100: +6% to +8%.
  - **Summoner below 30-45: Summon Ruby, Topaz and Emerald** (levels 6, 15 and 22; they become Ifrit, Titan
    and Garuda at 30, 35 and 45). Without them the Arcanums from Aethercharge were never spent below 30.
    Level-100 opener: Searing Flash moved from the sixth Impulse to the third, and the opener now ends after
    Sunflare, so it works at a 2.50 GCD (where the simulator fits five Impulses in Solar Bahamut, not six
    [Assumption: 15 s from the summon press]).
  - **Machinist below 80: Battery** is worth what Rook Autoturret does with it ([Estimate] 47 a stack, from
    Automaton Queen's share at 100), not Queen's 200: Hot Shot no longer beats Spread Shot on 5 enemies.
    Packs at 60-70: +1% to +7%.
  - **Tooltip potencies (7.x):** Machinist Blazing Shot 240 (job file had 260 from EchoSim; -1% at 80-100),
    Pictomancer Holy in White 570 and Mog of the Ages 1000 (had 520 and 1050), Black Mage Paradox 540 (had
    520). Black Mage Fire II stays 144 (80 in Astral Fire III) and is now marked as such.
  - Planner: the time left at the end of an equal-time look-ahead is worth the job's damage rate at your
    level, not level 100's ([Estimate] a generic curve, 20% of level 100 at 1 to 84% at 90); this is what
    stopped Black Mage spamming Freeze at 50. Status values can change by level (terminalValueAt), and cast
    times can change under a status (castTimeWith).
- **Level sync, part 4 (0.35.0): melee at every level.** Dragoon, Monk, Ninja, Samurai and Viper in the level
  sweep (Monk, Ninja, Samurai and Viper at their trait haste: Greased Lightning 15% to 75 and 20% from 76, Ninja
  15% from 45, Fuka 10% to 77 and 13% from 78, Swiftscaled 15%).
  - **Openers for 50-90** (Viper 80 and 90). For each level, two candidates were tried in the simulator (with
    party buffs every 2 minutes from 7 s): the level-100 opener's order with what that level doesn't have left out
    (countdown presses kept: Monk's meditation, Samurai's Meikyo Shisui and True North, Ninja's Suiton), and the
    planner's own sequence after the same pull. The better one was kept; each plays at every level of its band.
  - **Monk below 92: Bootshine under Perfect Balance.** Bootshine (the level-sync version of Leaping Opo) didn't
    use a Perfect Balance stack, so a Perfect Balance gave six form GCDs; the leftover Beast Chakra then blocked
    the next Perfect Balance for the rest of the fight. Bootshine now crits in Opo-opo form and under Perfect
    Balance like Leaping Opo (tooltip: "Opo-opo Form Bonus: Guarantees a critical hit"), which uses the stack.
    Beast Chakra comes from Perfect Balance only from 60 (trait Enhanced Perfect Balance). 50-90: +6% to +11%.
  - **Samurai: Midare Setsugekka and Kaeshi: Setsugekka 680** (job file had 640; the tooltip and the level-94
    trait say 680). Level 100: 384 -> 396 potency/s.
  - Simulator: recast by level from the traits (Senei and Guren 120 s below 94, Manafont 120 s below 84, Contre
    Sixte 45 s below 74, Swiftcast 60 s below 94 for casters and healers). [Assumption] The plugin itself reads
    recasts from the game, so this only changes the simulator: at 100, Black Mage and Pictomancer now get a
    40 s Swiftcast (and Black Mage a 100 s Manafont), and the simulator shows them 1-2% lower on the dummy,
    to be looked at with their batch.
- **Level sync, part 3 (0.34.0): tanks and Reaper at every level.** Checked in the simulator's new level sweep
  (CombatPilot.Sim/levels.json: 50-100, the dummy at two GCDs and packs of 2-6).
  - **Openers for 50, 60, 70, 80 and 90** (Warrior also 54) for Warrior, Paladin, Dark Knight, Gunbreaker and
    Reaper (70, 80, 90). Warrior: The Balance's levelling-guide openers, cut to what 7.x allows (2 Onslaught
    charges below 88). The others have no current guide for these levels, so they come from the simulator: the
    pre-pull action (Shield Lob or Holy Spirit, Unmend, Lightning Shot, Harpe) on the pull, then the planner's
    own first 8 GCDs with party buffs from 7 s; right after the pull only buffs and ranged oGCDs (you're still
    walking in). Countdown-triggered as before; a cancelled countdown still pulls nothing. [Estimate] In the
    simulator they're within 1% of the planner opening on its own, which starts in melee range.
  - **Warrior 72-79: Fell Cleave after Infuriate.** Nascent Chaos only changes Fell Cleave into Inner Chaos from 80
    (trait text); below that the job file blocked Fell Cleave while Nascent Chaos was up, so it pressed Chaotic
    Cyclone on one target. Level 75: 206 -> 215 potency/s.
  - **Planner on packs: procs a single-target GCD uses count for nothing when the AoE combo beats it.** Paladin at
    60-70 held Fight or Flight and Requiescat (and every oGCD) for 105 s of a 120 s pack: Goring Blade Ready and
    Requiescat stacks only feed single-target GCDs, but still counted at the end of each look-ahead, so pressing
    later always looked better. Level 70, 6 enemies: 444 -> 530 potency/s. Level 100 packs: Gunbreaker +1-3%,
    Paladin +1.5% on 3 enemies; single target unchanged for every job.
  - Simulator: charges by level from the traits (Onslaught 2, 3 from 88); AoEs around you miss while you're out
    of melee.
- **Knockbacks (0.46.0): Surecast and Arm's Length, every job.** Pressed up to 3.5 s before a knockback lands, ahead of heals
  and damage.
  - One knockback, or a chain one press covers: pressed for it. A longer chain: the first push is taken to get into position,
    then one press covers the rest, if it can (the three on Thaleia's last boss). Otherwise it isn't pressed.
  - Walking to the right spot for a push that's taken stays with BossMod's movement, or you.
  - It knows a knockback from the cast's ground marker, or from a list of casts read from BossMod Reborn's scripts, which also
    says which ones ignore immunity. Pushes without a cast bar aren't seen. The fight log notes each press, and why not.
- **Every job below level 100 rechecked (0.48.1).** Each job file against the game's own 7.58 tooltips at every level, which
  give the numbers a synced job really has. Simulator only, not yet run in game.
  - **Potencies:** about 300 were wrong below 100, mostly too high (the table took the first upgrade's number for the levels before
    it). They now come straight from the conditional tooltips (`tools/sim/level_potencies.py`), and the simulator check fails if a
    job file and `level_potencies.json` disagree. This replaces 0.27.0's trait table.
  - **Rules that change with level** (mostly job-file `byLevel`): Dark Knight's Delirium, Gunbreaker's cartridges and Bloodfest, Reaper's
    Gluttony, Samurai's Iaijutsu cast, Warrior's second Infuriate at 72-79, and more on Monk, Ninja, Viper, Dragoon, Bard,
    Machinist, Dancer, Black Mage, Pictomancer, Summoner and Paladin.
  - **No area ability on too few enemies** (job-file `minHits`): Kyuten, Guren, Tenka Goken, Rain of Death, Fan Dance II, Flood
    of Shadow, Fated Circle, Hellfrog Medium, Grim Swathe, Orogeny and others are never planned on fewer than it takes to be worth it.
  - **Packs:** a cooldown whose attacks the area filler beats on this pack no longer holds the plan back (Gunbreaker at 60, six
    enemies: 281 -> 292 potency/s). Gunbreaker at 100 on six: 796 -> 833.
    Paladin at 60-69 on three no longer holds Fight or Flight for the first minute: 253 -> 265.
  - **Openers at 50-90** rebuilt against the corrected numbers. Each is played out in the simulator at every level it's used at.
- **From the owner's first runs on 0.47.0 (0.48.0; Ravana as AST, Mistwake as SCH, the Unmaking as WHM).**
  - Regen or Aspected Benefic kept on the tank comes after anyone who needs that GCD more, and not under 3000 MP.
  - A GCD heal the game calls "not yet ready" is tried again at once. It gave its GCD to damage before.
  - Liturgy of the Bell and Asylum are tried again after 0.1 s when the game drops the first press.
  - Lucid Dreaming waits until you're under 8000 MP. White Mage's Thin Air goes before a raise, or makes one possible when
    you're out of MP.
  - No Swiftcast for a raise while you're walking with the body near the edge of reach.
- **The rest of healing (0.47.0), all four healers.** Simulator cases only, not yet run in game.
  - **Tankbusters without a timeline:** one off-GCD mit or shield on the tank up to 5 s before an enemy's cast at them lands,
    when it hit for 25% or more last time, or it's a boss's first one. The tank pressing a mit of their own during the cast
    makes a smaller or unknown one count too. Not when Mit Planner's plan covers it, one is up already, or the tank is
    invulnerable. White Mage: Divine Benison, Aquaveil. Scholar: Protraction, Excogitation. Astrologian: Exaltation,
    Celestial Intersection. Sage: Haima, Taurochole.
  - **Heal sizes from your stats at 61-89** and in duties that list no item level (gear counts at the level's own cap).
    Checked against recordings at 50, 60, 90, 92 and 100; 70 and 80 use published values [Estimate].
  - **Low levels:** Cure until Cure II (30), Benefic until Benefic II (26), Physis until Physis II (60). Medica below 50, and
    after Medica II when the party still needs a heal.
  - **Raises between pulls:** whoever died gets up after the fight, in a duty: Swiftcast first, else a hard cast.
  - **Astrologian's cards:** the Balance and the Spear wait for Divination when it's back at least 4 s before the next draw
    would replace them, and the fight lasts that long.
  - **Sun Sign** (from Neutral Sect) goes out up to 8 s before a raid-wide, else just before Suntouched runs out.
- **Heals sooner, and once (0.44.0).** From the owner's first Live alliance raid as Astrologian (Dec 24), where damage went out
  while people needed heals. Simulator cases for the rules; not yet run in game.
  - **Another healer is no reason to hold back.** Astrologian and Sage left GCD heals to a second healer until someone was
    under 30%; that rule is gone for every healer. Ours waits only while someone else is casting a heal that covers the
    damage on that member (its size is an [Estimate] from the tooltip and your own stats). Instant and off-GCD heals can't be
    seen coming, so they don't count, and someone under 30% gets ours as well.
  - **A regen or barrier goes out once.** It counts as up from the press, not from when it shows: a second Aspected Helios
    went out 2.4 s after the first. Same for Medica II, Succor and Eukrasian Prognosis; then a plain heal if one is needed.
  - **A heal pressed a moment early keeps its GCD** and goes again, instead of losing it to damage.
  - **Lowest first in danger:** the tank, healer and self overrides only choose among those under 30% when anyone is.
  - **Raises:** a Swiftcast pressed for a raise stays the raise's for up to 3 s when the game refuses the first try
    (the body a step out of reach): damage used to take it. Someone in danger still comes first.
  - **Astrologian:** Macrocosmos is a GCD (it was tried as a weave and refused) and may go on a full party ahead of a big
    hit. Earthly Star goes on the pack or the boss when the map's centre is out of reach (alliance raids). The Arrow/Bole and
    the Spire/Ewer are played at the latest 12 s before the next draw replaces them, on whoever is under 70%, else the tank; the
    Spire/Ewer on anyone lowest and under 75%. The planner knows a draw replaces the Balance, the Spear and Lord.
  - **Heal Board clicks** (Cooldown Grid 0.12) get the next slot of their kind, ahead of Combat Pilot's own choice.
  - The healing log has a "damage" line with the party's HP for each damage GCD while someone is under 75%.
- **Four more healing abilities (0.43.0).** Checked against the 7.58 game data; simulator cases only, not yet run in game.
  - **Scholar: Aetherpact** works like White Mage's Regen, on the tank: it starts under 90% with 30 faerie gauge or more
    [Estimate], once the tank holds aggro, and before heals that cost Aetherflow. It stops at 97% HP, after a pull too, so
    the rest of the gauge is kept. It's off the GCD (a weave to start, one to stop); each tick heals 300 potency for 10
    gauge, so a full gauge lasts about 30 s. Another faerie order (Whispering Dawn, Fey Blessing, Seraph) ends it.
  - **Scholar: Seraphism** for heavy party healing: under 50% average, not during Dissipation. While it's up, instant
    Accessions until the party is over 80%, each turned into pure healing by Emergency Tactics.
  - **Astrologian: Lady of Crowns** the first group heal used, under 80% average; or on a lightly hurt party
    (under 95%) when the next draw would replace it within 5 s.
  - **Astrologian: Synastry** goes on the tank (under 60% [Estimate]) right before a single-target GCD heal, whoever
    that heal is for.
- **Live healing (0.42.0): Combat Pilot presses heals.** All four healers heal while Live: solo, with Trust /
  Duty Support NPCs and in real parties (the job-file party lock `liveSoloOnly` is gone). First version: checked in the
  simulator only, not yet run in game.
  - **One decision per slot.** Your own clicks first, then a heal if the heal planner calls one, then the opener and
    damage. Off-GCD heals go in weave slots without clipping, and leave the slot Mit Planner needs; the exception is an
    instant single-target heal for someone under 30%, which goes at once. With the GCD idle (walking, no target)
    off-GCD heals go any time.
  - **Heals for a hit about to land** hold the slot until it lands (at most about 1.5 s) instead of losing it to damage.
  - **No double heals:** a pressed heal counts as landed until the HP shows it (1.5 s after its cast), and a second
    off-GCD group tool waits 2 s after the first.
  - **Sage:** Eukrasia and its heal are one step: the next GCD is that heal, never Eukrasian Dosis. Kardia on the tank,
    and the tank's barrier between pulls (dungeons only).
  - **Ground heals** (Asylum, Sacred Soil, Liturgy of the Bell) are placed at the party's centre, level with you.
  - **Esuna** on removable debuffs with more than 4 s left, when no one is under 30%, at most every 5 s.
  - **Kept for healing in a party** (job file "keep"): Sage's Addersgall (Druochole for MP only at 3), Rhizomata and
    Pneuma; White Mage's Lilies below 3 (a spare one goes on whoever is lowest); Scholar's Aetherflow (Energy Drain only
    for stacks Aetherflow is about to replace) and Dissipation.
  - **Trust NPCs** count as the party (they aren't in the game's party list).
  - **Safety:** the kill switch as before. If the game refuses a heal it's left alone for a second and the rest goes on.
    Someone under 30% for 3 s with nothing pressed for them: a chat message, and the reasons in the healing log.
  - The healing log (`fights/*.heal.tsv`) has a line for each heal pressed or refused, with the reason.
- **Healing toward Live, part 1 (0.38.0): fuller kits, tuned thresholds, look-ahead (shadow only).** Healing
  still never presses anything in party content (healer job files keep `liveSoloOnly`); this is what the
  shadow log now says it would do.
  - **Kits** (RSR's picks and order, read from its rotations; recasts and tooltips from the game data):
    Sage adds Pepsis (once your Eukrasian barriers are on half the party), Soteria (Kardion target under the
    single-heal line), Zoe, Krasis and Philosophia right before the GCD heal they boost, Rhizomata at 1
    Addersgall. White Mage adds Plenary Indulgence (before Rapture, Medica, Cure III), Divine Caress, Aquaveil,
    Asylum and Liturgy of the Bell. Scholar adds Emergency Tactics, Sacred Soil, Summon Seraph and Consolation;
    Aetherflow comes back 3 at a time every 60 s. Astrologian adds Neutral Sect, Macrocosmos (ahead of a big
    hit only), Play II and Play III on the tank (whichever card is drawn).
  - **Every healer:** Lucid Dreaming under 6000 MP in combat; raises (Egeiro, Raise, Resurrection, Ascend) 3 s
    after a death, healer first, then tank, then a Red Mage or Summoner, then anyone: Swiftcast first, a hard
    cast standing still only when Swiftcast is down (Swiftcast is never used for anything else). Scholar keeps
    the faerie out, unless Dissipation or Seraphism sent her away.
  - **Ground heals** (Asylum, Liturgy of the Bell, Sacred Soil) go at the centre of the party members they
    reach; the shadow log gives the spot.
  - **Fit rule (Sage, and Scholar's Lustrate; the owner):** an off-GCD single heal also goes out above the threshold once the HP the target is
    missing takes 80% of the heal. Heal sizes: the tooltip's cure potency at your level times an [Estimate] of
    HP per potency from your own runs (about 0.061% of your max HP at levels 50-60, 0.042% at 90-100).
  - **Thresholds** tuned with heal-replay (`heal-tune`): Sage single 75% off-GCD / 70% GCD, AoE 70% off-GCD.
    Scholar and White Mage moved a little on one run each [Estimate: thin data]; Astrologian stays on RSR's
    defaults (no runs yet).
  - **Look-ahead:** with a Mit Planner timeline running, hits due in the next 6 s (weighed by Mit Planner's hit
    table: share of max HP x [Estimate] 0.65 taken for raid-wides, 0.4 for busters) count as if they'd landed:
    GCD barriers (Eukrasian Prognosis/Diagnosis, Succor, Adloquium, Aspected Helios, Medica II) and top-ups
    go out before the hit, bigger tools only for bigger hits. Plain heals only top up what's already missing.
    Mit Planner plans the party mitigation itself; a hit its plan already covers with your barrier gets no
    second one. Needs Mit Planner 0.12.2 (`MitPlanner.UpcomingHits`); older versions give the next buster and
    raid-wide at an [Estimate] of half max HP. Not while someone is in danger now: healing them comes first.
  - **Simulator:** `heal-replay` reports match (real heals with a planner call within 3 s, and the other way),
    overheal (the real healer's; the planner's as an [Estimate] from the HP missing at each call) and danger
    moments (deaths, under 30% for 1 s+; "burst" when they were at 50%+ a second before; just-raised members
    not counted), with its own heals landing virtually for a moment so it doesn't repeat itself; `heal-table`
    over many logs; `heal-tune` searches a job's thresholds; `heal-check` runs the look-ahead on the current
    savage and extreme timelines with a rough party model (report only, not a CI gate).
- **Astrologian: cards go on the right party member (0.41.2).** The Balance and the Spear always went on yourself:
  the job file never turned on the party pick the README described, and that pick had one order for both cards. Each
  card now has its own order (see Partners in the README; in the job file, `allyOrder`). Checked in the simulator with
  made-up parties; not yet run in game. The planner still picks the moment as if the card were on you.
- **Healing toward Live, part 4 (0.41.0): heal sizes from your stats, and the plan's cooldowns stay free (shadow only).**
  - **Sizes** come from Mind, Determination and weapon damage at levels 50-60 and 90-100 (measured at 100; the others
    are estimates), never counting crits: a crit is a bonus. At 61-89, or level-synced into a duty with no listed
    item level, the old share of max HP. The heal log's first line says which one was used.
  - **Mit Planner first**: a heal is held when pressing it now means its cooldown, charge, Lily, Addersgall or
    Aetherflow isn't back for a use in the plan (needs Mit Planner 0.12.3); the log shows a "held" line.
    One exception (0.41.1): someone under 30% and no other off-GCD heal can go: a held single-target heal is
    used (Benediction, Tetragrammaton, Excogitation, Lustrate, Essential Dignity, Taurochole...), never a group tool.
  - **Group tools are for groups (0.41.1)**: at least half the party (the 4 lowest) must be under the heal's line, so
    Liturgy of the Bell or Temperance never goes out for one person near death.
  - Not yet run in game.
- **Healing toward Live, part 3 (0.40.0): GCD heals no longer go missing (shadow only).** The game answers "not
  ready" for every GCD action while the GCD rolls, and the shadow log took that as "can't be used", so GCD heals
  existed only in the moment between two GCDs: in the 0.38 White Mage run of Dec 23 the planner matched 1 of 29 real
  GCD heals (off-GCD: 31 of 54). The rule is now one shared function (`HealReady`), used by the shadow log, Cooldown
  Grid's Heal Board and `heal-replay`, which now asks the game's way too (`HEAL_READY=0.39` shows the old rule).
  New `heal-live` scores the plugin's own shadow logs from the game. Not yet run in game.
- **Healing toward Live, part 2 (0.39.0): timing after big hits (shadow only).** From the owner's Dec 23 White Mage
  dungeon run in listen mode, where the heals that came late were mostly on the melee right after big hits.
  Healing still presses nothing in party content.
  - **The stop rule reads the last enemy, not the first.** "Every enemy dies within 8 s: let the fight end"
    used the shortest time-to-kill among the enemies fighting, so one mob about to die stopped every heal for
    the whole pack (in that run: no heal call for over a minute of a trash pull while the melee sat at 48-58%).
    It now uses the longest, and never stops with a hit still due before the fight ends.
  - **Enemy cast bars as coming hits.** Dungeon trash and bosses without a Mit Planner timeline gave the
    planner no warning. Now each enemy action's size is learned from what it took off whoever it hit (the HP
    drop in the 2 s after its cast, as a share of max HP; [Estimate]: the larger of the last two), and the next
    cast of it shows as a hit on the cast's target, or on the same one or two members it hit the last two
    times, or on the whole party when it hit three or more (each member's own share from last time). A hit
    that would leave someone under 50% gets top-ups ahead of it like a timeline hit; smaller ones don't.
  - **Heal before damage after a raid-wide or buster.** A hit landing within 1.5 s (on Mit Planner's timeline
    or a cast bar), or one that just landed with the HP not showing it yet, takes the slot for the heal it
    calls for, on the numbers after it, held until it lands ("hold 0.8s" in the shadow log). One answer per
    hit, then the usual rules once its damage shows. In that run a damage GCD started in the second between
    the raid-wide's damage and the party's HP showing it, and Afflatus Rapture went 3 s after the hit.
  - **Shadow log timing:** a heal no longer waits for your own cast and its animation lock to end before it
    shows (up to ~2 s late in the log before).
  - **Simulator:** `heal-replay` reads every enemy's HP for the stop rule, feeds enemy casts to the same hit
    watcher, counts parried and blocked hits as damage, and reports big hits (25%+ of max HP that left the
    member under 60%): seconds to the first planner call and the real healer's heal, and how many had none
    within 2.5 s. `heal-check` holds a heal until the hit it answers lands (it used to land it at once). The
    timing rules have their own cases in `check` (made-up parties, not the owner's logs).
- **Astrologian: Earthly Star (0.31.0; the owner).** Ground-placed in a weave slot. Dungeons: burst on trash
  pulls, at the pack's centre once it has settled (2+ enemies, not nearly dead); not on dungeon bosses for
  now (to revisit with data). Raids, trials and EX (a Mit Planner timeline running, or 8+ in the party): at
  the arena's centre (the fight map's centre: (100, 100) in M1, M4 and the Gilded Araya), placed 9-13 s
  before a known raidwide so the charged explosion goes off right after the hit; held while a raidwide is
  due inside its recast; otherwise placed for its damage. Set off early when everything in reach is about
  to die. Live solo; with a party (healers not Live yet) it goes in the healing shadow log as a "would".
  Not yet: the pre-pull placement on a countdown (-12 to -4 s).
- **Aggro means the tank has hit them (0.30.2; the owner).** The mid-pull tank HoT also needs the tank to have
  damaged every enemy fighting (from Combat Recorder 0.4.11's new "CombatRecorder.LastHit"), not just to be
  targeted by them: a body pull gives the tank aggro, but the first heal tick pulls the mobs off before
  he AoEs. Without Combat Recorder the HoT is held.
- **No HoT on the tank between pulls (0.30.1; the owner).** White Mage Regen and Astrologian Aspected Benefic on the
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
    the tank only (the owner); oGCDs Kerachole > Ixochole > Physis II > Holos (50%) > Panhaima (55%) >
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
- **Dungeons (0.28.0)**, from the owner's first Mistwake run (Viper, AutoDuty, WAR/DNC/SCH party):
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
- **Dummy-run fixes (0.27.1)**, from the owner's Dec 1 runs (RPR, BLM, DNC, MCH, SGE on 0.26.0):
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
    carry `potencyAt` / `dotPotencyAt` tables (179 actions across 19 jobs; from the conditional tooltips since 0.48.1). Live: if Dalamud's evaluator already returned the tooltip at your level, the game's number wins;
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
- **Fixes from the owner's Black Mage and Dancer runs; AoE at 2-5 enemies (0.25.3).**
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
- **Fixes from the owner's first run of every job (0.24.0).**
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
  - Live only solo then: with a party they listened instead (job-file "liveSoloOnly"). Healing Live came in 0.42.0.
  - White Mage: Glare III, Dia, Presence of Mind into Glare IV, Assize, lilies (Afflatus Solace on
    yourself) into Afflatus Misery. Scholar: Broil IV, Biolysis, Chain Stratagem into Baneful Impaction,
    Aetherflow/Dissipation into Energy Drain; Eos kept out (pet upkeep). Astrologian: Fall Malefic,
    Combust III, Astral/Umbral Draw with the Balance/the Spear on yourself and Lord of Crowns, Divination
    into Oracle (Earthly Star and Lightspeed left out). Sage: Dosis III, Eukrasia into Eukrasian Dosis III,
    Phlegma III, Psyche, Pneuma; Addersgall to Druochole on yourself for MP.
  - Checked against the owner's EchoSim runs (106.4 damage per potency): White Mage and Scholar level, Astrologian
    ~2.5% short (no Earthly Star), Sage ~2% over [Estimate]. RSR's healer rotations weren't reachable to
    cross-check [Assumption].
- **Fixes from the owner's Red Mage run and job switching (0.22.5).**
  - Openers on countdown fired only on the first countdown after loading: the "already fired" flag was
    only cleared while a countdown was up. Every later countdown (another job, a reset fight) did nothing
    and showed the old job's opener status. Cleared when no countdown is running; a job change also
    resets the opener.
  - Red Mage: Manafication gives Magicked Swordplay (the next enchanted combo free), not mana; Verthunder
    III/Veraero III only instant (the planner had hard-cast them, 4.8 s each, ~26 s lost in 20 min); not
    at 3 Mana Stacks (the button is Verflare) and Jolt III not while Grand Impact is ready (the button is
    Grand Impact). Simulator ~289 potency/s, level with EchoSim [Estimate].
  - Job-file "freeWith" also waives stack costs.
- **Fixes from the owner's second Pictomancer run (0.22.4).**
  - Pictomancer opener: Striking Muse in the countdown (2 s); after the in-combat motif only Starry Muse
    is woven (a 3 s motif leaves room for one). Hammer stacks valued lower so the planner spends them
    before they run out. Downtime motifs are painted while moving out of combat (they're instant then).
  - Red Mage opener: Vercure on yourself at -4 s for Dualcast, Veraero III instant on the pull.
  - Openers hand over to the planner at once when a step can't go (its buff never came), instead of
    waiting two GCDs.
  - status.log (next to the fight logs): every change of what the pilot is doing, with job and mode, so a
    fight that never started can be explained. A chat line on each job change says its mode.
- **Fixes from the owner's Pictomancer / Monk notes (0.22.3).**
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
