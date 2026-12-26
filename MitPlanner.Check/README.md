# MitPlanner.Check

Offline check of Mit Planner's generated **tank, healer and DPS** plans. It links the plugin's own planning code
(`Timeline.cs`, `PlanGenerator.cs`, `PlanCheck.cs`, `TankKit.cs`, `Coverage.cs`, `CuratedFights.cs`, ...)
and runs it on the bundled cactbot timelines, with no game and no Dalamud.

```
dotnet run --project MitPlanner.Check -c Release -- check            # current tier, table
dotnet run --project MitPlanner.Check -c Release -- check --md       # same, as a Markdown table
dotnet run --project MitPlanner.Check -c Release -- check --all      # + every Dawntrail savage/extreme
dotnet run --project MitPlanner.Check -c Release -- check --verbose --fight 1327   # every hit and note
dotnet run --project MitPlanner.Check -c Release -- check --no-weights   # estimates by type only
dotnet run --project MitPlanner.Check -c Release -- check --every        # every bundled fight
dotnet run --project MitPlanner.Check -c Release -- check --no-library   # without the mechanics library's tags
```

Hit sizes come from the plugin's bundled table (`MitPlanner/Data/hitweights.json`, see "Hit sizes" in Mit
Planner's README) unless `--weights <file>` names another or `--no-weights` turns them off. The plans then weigh
hits by size, untagged heavy hits get tags, and the coverage columns add the
share of damage the covered hits make up.

For every fight and every tank job (PLD, WAR, DRK, GNB) it generates both tanks' Default plans, once with an
unknown party and once with regen healers only, and every DPS job's Default plan, and fails (exit code 1) when:
- the cooldown check finds a conflict (a cooldown double-booked, recasts or charges not respected), or
- a buster is left without Big/Rampart, or a raid-wide without Reprisal/party mit, although one could have
  been planned without breaking anything else ("Missed"). For the OT on a shared buster, its "if targeted"
  heavy mits on plain busters count as a spare reserve, not a reason. For a DPS job: a raid-wide left without
  one of its party mits although that could have been planned.

Healer plans (`HealerCoverage.cs`) are built for WHM, SCH, AST and SGE at level 100 and at sync levels 90 to 50, and fail when:
- a cooldown is double-booked, or Aetherflow, Addersgall or Lilies are spent that aren't there;
- something is pressed without what has to go first (Divine Caress without Temperance, Consolation without Seraph), a
  Fey Blessing falls while Seraph is out, two GCDs collide, a heal comes before its hit or a mit after it;
- a hit is left short of a mit, a buster without a tank shield, or a big hit without a heal, although one still fitted.
`--no-presses` builds them without the top healers' table.

Warnings (not failures): a current-tier fight with no buster tagged, or a curated label that no longer
matches the timeline (cactbot renamed a line in the weekly sync).

Columns: share of busters where the tank that takes the hit has Big or Rampart up (plain busters on the MT,
shared ones on both; [Assumption] the MT takes plain busters, swaps are decided live by "If I'm targeted"),
and share of raid-wides (and stacks in raids) with both a Reprisal and a party mit up. Below 100% with
Missed 0 means the recasts can't cover every hit; the generator's notes (`--verbose`) say which.

Data: `mit_actions.json` (levels, recasts, charges) is built from the public game data by
`tools/build_mit_data.py`; durations are in `MitPlanner/TankKit.cs` (`TankMits`). Re-run the builder
after a patch that changes tank or healer cooldowns.
