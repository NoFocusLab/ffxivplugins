# Fight timelines for the simulator

One JSON file per fight (`FightTimeline` in Model.cs): duration, downtime windows, out-of-melee
windows, adds, party buff windows; all in seconds from the pull. The dummy needs no file.

Sources, in the order they're planned: Mit Planner's Cactbot timelines (downtime and mechanics),
learned burst windows (Combat Pilot's bursts.json), then parses (FFLogs) for party buffs and movement.
The optimiser tunes a per-fight profile against these and saves it keyed by territory.

`dots2`..`dots6`: a pack of 2-6 enemies pulled together that die at different times (15-85 s), each
its own enemy (`Enemies`: from, dies). The first one alive is your target and the next takes over when it
dies. Used to check single-target DoTs: spread to the other enemies, never put on one about to die.
