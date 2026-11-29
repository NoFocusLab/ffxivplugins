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
