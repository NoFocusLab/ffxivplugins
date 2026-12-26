"""Build MitPlanner.Check's action data (tank, DPS and healer plan abilities) from the public game data
(xivapi/ffxiv-datamining csv/en). Run once per patch, commit the output.

Usage: python tools/build_mit_data.py <ffxiv-datamining checkout> [out=MitPlanner.Check/mit_actions.json]

The IDs are every action MitPlanner/TankKit.cs, DpsKit.cs and HealerKit.cs plan with (keep them in step), base IDs only:
upgrades (Sentinel -> Guardian, ...) share the base action's recast in game.
"""
import csv, json, sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
dm = Path(sys.argv[1]) / "csv" / "en"
out = Path(sys.argv[2]) if len(sys.argv) > 2 else ROOT / "MitPlanner.Check" / "mit_actions.json"

# job -> base action ids (Big, Rampart, Secondary, Short, Sent, Invuln, PartyMit, Reprisal, fillers)
JOBS = {
    "PLD": [17, 7531, 22, 3542, 7382, 30, 3540, 7535],
    "WAR": [44, 7531, 40, 3551, 16464, 43, 7388, 7535],
    "DRK": [3636, 7531, 25754, 7393, 3638, 16471, 7535, 3634],
    "GNB": [16148, 7531, 16140, 16161, 16152, 16160, 7535],
    # DPS: role party mit first, then the job's extra (DpsKit.cs)
    "MNK": [7549, 65], "DRG": [7549], "NIN": [7549], "SAM": [7549], "RPR": [7549, 24404], "VPR": [7549],
    "BRD": [7405], "MCH": [16889, 2887], "DNC": [16012],
    # Healers: every tool in HealerKit.cs, and what has to go first (Summon Seraph, Neutral Sect, Eukrasia)
    "WHM": [16536, 7433, 37011, 25862, 3569, 7432, 25861, 16534, 133, 3570],
    "SCH": [25868, 188, 16545, 16546, 16538, 16537, 186, 25867, 7434, 185, 16543, 3583, 189],
    "AST": [3613, 16559, 37031, 25874, 3601, 25873, 16556, 3595, 16553, 7439, 3614],
    "SGE": [24298, 24310, 24311, 24288, 24290, 24292, 24305, 24303, 24291, 24299, 24318, 24296],
    "BLM": [7560], "SMN": [7560, 25799], "RDM": [7560, 25857], "PCT": [7560, 34685],
}
# Trait changes to recasts and charges are applied by MitPlanner/DpsKit.cs (Traits), not here.


def read(name):
    with open(dm / name, encoding="utf-8-sig") as f:
        rows = list(csv.reader(f))
    head = next(i for i, r in enumerate(rows) if r and r[0] == "#")
    cols = rows[head]
    return {int(r[0]): dict(zip(cols, r)) for r in rows[head + 1:] if r and r[0].isdigit()}


actions = read("Action.csv")
data = {}
for job, ids in JOBS.items():
    rows = []
    for i in ids:
        r = actions[i]
        rows.append({
            "id": i,
            "name": r["Name"],
            "level": int(r["ClassJobLevel"] or 0),
            "recast": int(r["Recast100ms"] or 0) / 10,
            "charges": max(1, int(r["MaxCharges"] or 0)),
            "canTargetParty": r["CanTargetParty"] == "True",
        })
        if job in ("WHM", "SCH", "AST", "SGE"):
            rows[-1] |= {"cast": int(r["Cast100ms"] or 0) / 10, "gcd": r["CooldownGroup"] == "58", "ground": r["TargetArea"] == "True"}
    data[job] = rows
out.write_text(json.dumps(data, indent=1) + "\n", encoding="utf-8")
print(f"{sum(len(v) for v in data.values())} actions -> {out}")
