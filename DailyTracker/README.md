# Daily Tracker

A small movable checklist of what's left today and this week, plus an **Allied Societies** window that sets up
allied society dailies for **Questionable** to run.

Commands: `/dailies` (show/hide the tracker), `/dailies settings`, `/allied` (Allied Societies).

## The tracker
Each line reads the game's own state (refreshed every second):

| Line | From | Click |
|---|---|---|
| Allied societies: N/12 left | daily allowances shared by all societies | opens Allied Societies |
| Custom deliveries: N/12 left | weekly allowances | opens **vsatisfy** (or runs `/vsatisfy`) |
| Gathering map: ready / in 5h 12m | the 18-hour timeworn map timer | - |
| Wondrous Tails | journal held, stickers placed, expiry | - |
| Tomestones: N/cap | this week's capped tomestones | - |
| Leve allowances: N/100 | shown as to-do near the cap | - |
| Mini / Jumbo Cactpot | counts kept by **Saucer Run** (read from its settings file) | opens Saucer Run |
| Your own items | you tick them; they clear at the daily or weekly reset | ticks / unticks |

`[ ]` = to do, `[x]` = done, ` - ` = information, ` ? ` = not known yet. Settings: pick which lines show,
hide finished lines, lock the window, show or hide it in combat and duties, add your own items.
Resets: daily 15:00 UTC, weekly Tuesday 08:00 UTC.

## Allied Societies
One row per society (all expansions): rank, reputation (or Max), quest-line progress (non-daily quests done),
dailies done today (and accepted but unfinished), and how many quests are **offered today**
(hover for the names).

Tick the societies you want, then **Queue dailies and start Questionable**. For each ticked society it:
1. keeps any of its dailies you've already accepted;
2. adds today's offered quests up to *Dailies per society* (default 3, minus what's done or accepted),
   while allowances last;
3. puts them on Questionable's priority list (optionally emptying that list first) and starts Questionable.

**Stop Questionable** stops it. Ticks are remembered.

### BossMod
Questionable won't start a quest while **BossMod Reborn** is loaded. With **Use BossMod instead of BossMod Reborn
while running** on (default), queuing turns BMR off and BossMod on, then starts the run. BMR comes back only once every queued daily is
complete (and Questionable has been idle for 30 seconds, out of combat). If Questionable stops or stalls first,
BossMod stays on: queue again, or press **Put BossMod Reborn back**. It uses `/xldisableplugin` and `/xlenableplugin`, so both need to be installed. A reload or game restart in
the middle keeps watching the same quests.
- [Verify] in game: the swap, and that Questionable starts after it.

### Stopping when done
Questionable carries on to other quests after the queued ones. Daily Tracker stops it as soon as every queued
daily is complete.

### Switching class
Questionable doesn't change class for society dailies, so a crafter or gatherer society's quest (or a combat
society's quest while you're on a crafter) stalls. With **Switch class for each daily** on (default):
- the queue is ordered so quests your current class can take come first, then grouped by class;
- while Questionable runs, Daily Tracker watches the quest it's on. If your class can't take it, it stops
  Questionable, waits until you're free (not in combat, a cutscene, talking to an NPC, crafting...), equips a
  gearset for that class and starts Questionable again on the same quest;
- the class comes from the quest's ClassJobCategory (crafter/gatherer dailies name one class). Dailies that
  allow any class are treated as combat: your **Combat gearset** pick, or the highest-level combat gearset;
- no gearset for the class: it stops and says which class is missing. A gearset that won't equip after 3 tries
  (gear missing) also stops it. Each switch is printed in chat and logged (`/xllog`).

Watching ends 20 seconds after Questionable stops.

### At the tomestone cap
Turning in a daily while capped on tomestones asks "You will not be able to receive all the following:
Allagan Tomestones. Do you still wish to proceed?". Questionable has no answer for that prompt, so the run
stalls. **Accept rewards at the tomestone cap** (default on) presses Yes: only while Questionable is on a
society daily, and only when tomestones are the only thing listed (items or other currencies are left for you).
The tomestones over the cap are lost. Each time is printed in chat; the prompt text is logged (`/xllog`).

### How "offered today" works
Questionable has no "list today's dailies" call, but its `IsReadyToAcceptQuest` answers true only for an
allied society daily that is offered today and not done or accepted. Daily Tracker asks that for each of a
society's daily quests (from the game's Quest sheet), every few seconds while the window is open.
It only uses Questionable's IPC (Questionable is AGPL-3.0; none of its code is copied).

Needs: Questionable (github.com/PunishXIV/Questionable) for "Offered" and queuing; vsatisfy and Saucer Run
only for their lines' clicks and counts.

## To check in game (first version, written without a test run)
- [Verify] Rank names come from the game's BeastReputationRank sheet; later societies may use other names.
- [Verify] The Saucer Run counts match Saucer Run's own window.
- [Verify] Questionable picks up the queued dailies one after another (it takes priority quests as it goes).
- [Verify] Class switch: combat society dailies can't be taken on a crafter/gatherer (they're treated as
  combat-only); Questionable's current quest is reported before it walks to the quest giver, so the switch
  happens before accepting; Questionable resumes cleanly after being stopped and restarted on the same quest.
- [Verify] Tomestone cap: the warning's prompt text is readable when the window opens, and Questionable carries on
  after the Yes.
