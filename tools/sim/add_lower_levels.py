"""Add lower-level versions of actions to Combat Pilot's job files (level sync: below the level an
action is learned, the game gives you its older version, e.g. Stone IV before Glare).

Each lower action is a copy of the action it upgrades into, renamed, with:
  - potency (and combo potency, DoT potency/duration) from its own tooltip in the game data
    (the tooltip is the value at the level it's used: older versions don't get later traits) [Estimate]
  - its own DoT status name (the game's status is named after the action: Aero II, Combust II...)
  - upgradedTo = the next version, so the binding uses whichever the level allows
  - cast time / MP from the game data (job-file values are only for the max version)

Usage: python3 tools/sim/add_lower_levels.py <ffxiv-datamining checkout>   (edits CombatPilot/Jobs/*.json)
Re-running is safe: actions already in a job file are left alone.
"""
import csv, json, re, sys, copy
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
dm = Path(sys.argv[1]) / "csv" / "en"

# job -> [(lower, upgradesTo, overrides)]
CHAINS = {
    "WHM": [("Glare", "Glare III", {}), ("Stone IV", "Glare", {}), ("Stone III", "Stone IV", {}),
            ("Stone II", "Stone III", {}), ("Stone", "Stone II", {}),
            ("Aero II", "Dia", {}), ("Aero", "Aero II", {}), ("Holy", "Holy III", {})],
    "SCH": [("Broil III", "Broil IV", {}), ("Broil II", "Broil III", {}), ("Broil", "Broil II", {}), ("Ruin", "Broil", {}),
            ("Bio II", "Biolysis", {}), ("Bio", "Bio II", {}), ("Art of War", "Art of War II", {})],
    "AST": [("Malefic IV", "Fall Malefic", {}), ("Malefic III", "Malefic IV", {}), ("Malefic II", "Malefic III", {}),
            ("Malefic", "Malefic II", {}), ("Combust II", "Combust III", {}), ("Combust", "Combust II", {}),
            ("Gravity", "Gravity II", {})],
    "SGE": [("Dosis II", "Dosis III", {}), ("Dosis", "Dosis II", {}),
            ("Eukrasian Dosis II", "Eukrasian Dosis III", {"press": "Dosis II"}),
            ("Eukrasian Dosis", "Eukrasian Dosis II", {"press": "Dosis"}),
            ("Phlegma II", "Phlegma III", {}), ("Phlegma", "Phlegma II", {}),
            ("Dyskrasia", "Dyskrasia II", {})],
    "SMN": [("Ruin II", "Ruin III", {}), ("Ruin", "Ruin II", {}), ("Fester", "Necrotize", {}), ("Outburst", "Tri-disaster", {}),
            ("Ruby Ruin III", "Ruby Rite", {}), ("Topaz Ruin III", "Topaz Rite", {}), ("Emerald Ruin III", "Emerald Rite", {}),
            ("Ruby Ruin II", "Ruby Ruin III", {}), ("Topaz Ruin II", "Topaz Ruin III", {}), ("Emerald Ruin II", "Emerald Ruin III", {}),
            ("Ruby Ruin", "Ruby Ruin II", {}), ("Topaz Ruin", "Topaz Ruin II", {}), ("Emerald Ruin", "Emerald Ruin II", {}),
            ("Summon Ifrit", "Summon Ifrit II", {}), ("Summon Titan", "Summon Titan II", {}), ("Summon Garuda", "Summon Garuda II", {})],
    "MCH": [("Slug Shot", "Heated Slug Shot", {"comboFrom": "Heated Split Shot|Split Shot"}),
            ("Clean Shot", "Heated Clean Shot", {"comboFrom": "Heated Slug Shot|Slug Shot"}),
            ("Spread Shot", "Scattergun", {}), ("Heat Blast", "Blazing Shot", {})],
    "MNK": [("Arm of the Destroyer", "Shadow of the Destroyer", {}), ("Howling Fist", "Enlightenment", {}),
            ("Elixir Field", "Elixir Burst", {}), ("Flint Strike", "Rising Phoenix", {}), ("Tornado Kick", "Phantom Rush", {})],
    "SAM": [("Fuga", "Fuko", {})],
    "DRK": [("Flood of Darkness", "Flood of Shadow", {})],
    "RDM": [("Verthunder", "Verthunder III", {}), ("Veraero", "Veraero III", {}), ("Scatter", "Impact", {})],
    "BRD": [("Venomous Bite", "Caustic Bite", {}), ("Windbite", "Stormbite", {}), ("Quick Nock", "Ladonsbite", {}),
            ("Wide Volley", "Shadowbite", {"boosts": [{"status": "Barrage", "potency": 220}]})],
    "BLM": [("Thunder III", "High Thunder", {}), ("Thunder", "Thunder III", {}),
            ("Thunder IV", "High Thunder II", {}), ("Thunder II", "Thunder IV", {}),
            # Fire spell potencies in the job file include Astral Fire III (x1.8): Fire II 80 -> 144.
            ("Fire II", "High Fire II", {"potency": 144, "boosts": [{"status": "Triplecast", "potency": 144}, {"status": "Swiftcast", "potency": 144}]}),
            ("Blizzard II", "High Blizzard II", {"boosts": [{"status": "Triplecast", "potency": 80}, {"status": "Swiftcast", "potency": 80}]})],
}
# After adding, combos that follow an upgraded action must also accept the older one.
COMBO_FIX = {"MCH": {"Heated Clean Shot": "Heated Slug Shot|Slug Shot"}}


def read(name):
    with open(dm / name, encoding="utf-8-sig") as f:
        rows = list(csv.reader(f))
    head = next(i for i, r in enumerate(rows) if r and r[0] == "#")
    return [dict(zip(rows[head], r)) for r in rows[head + 1:] if r and r[0].isdigit()]


tips = {}
with open(dm / "ActionTransient.csv", encoding="utf-8-sig") as f:
    for r in csv.reader(f):
        if r and r[0].isdigit() and len(r) > 1:
            tips[int(r[0])] = r[1].replace("**", "")
cats = {int(r["#"]): r for r in read("ClassJobCategory.csv")}
actions = read("Action.csv")


def row_for(name, abbrs):
    best = None
    for r in actions:
        if r["Name"] != name or r["IsPvP"] == "True" or int(r["ClassJobLevel"] or 0) == 0:
            continue
        cat = cats.get(int(r["ClassJobCategory"] or 0), {})
        if not any(cat.get(a) == "True" for a in abbrs):
            continue
        if best is None or (r["IsPlayerAction"] == "True" and best["IsPlayerAction"] != "True"):
            best = r
    return best


NUM = r"([\d,]+)"
def num(s): return int(s.replace(",", ""))


def apply_tooltip(a, tip, lower, upper):
    """Set potencies from the lower action's tooltip."""
    m = re.search(r"potency of " + NUM, tip)
    if m and "potency" in a:
        old = a["potency"]
        a["potency"] = num(m.group(1))
        for b in a.get("boosts", []):
            if b.get("potency") == old:
                b["potency"] = a["potency"]
    m = re.search(r"Combo Potency: " + NUM, tip)
    if m and "comboPotency" in a:
        a["comboPotency"] = num(m.group(1))
    if "dot" in a:
        m = re.search(r"(?:damage over time|Additional Effect: Unaspected damage over time)[^P]*Potency: " + NUM, tip)
        m = m or re.search(r"over time\.?\s*Potency: " + NUM, tip)
        if m:
            a["dot"]["potency"] = num(m.group(1))
        d = re.search(r"Duration: (\d+)s", tip)
        if d:
            a["dot"]["duration"] = int(d.group(1))
        a["dot"]["status"] = lower
        for req in a.get("requires", []):
            if req.get("status") == upper:
                req["status"] = lower
    m = re.search(r"(\d+)% less for all remaining enemies", tip)
    if m:
        a["falloff"] = int(m.group(1)) / 100


def main():
    for job, chain in CHAINS.items():
        path = ROOT / "CombatPilot" / "Jobs" / f"{job}.json"
        d = json.loads(path.read_text(encoding="utf-8"))
        byname = {a["name"]: a for a in d["actions"]}
        added = []
        for lower, upper, over in chain:
            if lower in byname or upper not in byname:
                continue
            r = row_for(lower, d["classJobs"])
            if r is None:
                print(f"{job}: {lower} not in the game data"); continue
            a = copy.deepcopy(byname[upper])
            a["name"] = lower
            a["upgradedTo"] = upper
            a.pop("keepPotency", None)
            cast = int(r["Cast100ms"]) / 10
            if "castTime" in a or cast > 0:
                a["castTime"] = cast
                if cast == 0: a.pop("castTime")
            if r["PrimaryCostType"] == "3":
                a["mpCost"] = int(r["PrimaryCostValue"]) * 100
            if a.get("keepPotency"):
                a.pop("potency", None)  # set by the overrides (the tooltip lacks the job file's multipliers)
            apply_tooltip(a, tips.get(int(r["#"]), ""), lower, upper)
            a.update(over)
            # Insert just before the upgraded action, keeping the file's order readable.
            i = d["actions"].index(byname[upper])
            d["actions"].insert(i, a)
            byname[lower] = a
            if "dot" in a and a["dot"]["status"] not in d.get("statuses", {}):
                d.setdefault("statuses", {})[a["dot"]["status"]] = {}
            added.append(f"{lower} (lv {r['ClassJobLevel']}, {a.get('potency', '-')}" +
                         (f", DoT {a['dot']['potency']}/{a['dot']['duration']}s" if "dot" in a else "") + ")")
        for n, cf in COMBO_FIX.get(job, {}).items():
            if n in byname:
                byname[n]["comboFrom"] = cf
        if added:
            text = json.dumps(d, indent=1, ensure_ascii=False) + "\n"
            path.write_text(text, encoding="utf-8")
            print(f"{job}: " + "; ".join(added))


main()
