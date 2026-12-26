"""Compare the mechanics library (MitPlanner/Data/mechanics.json) with what Mit Planner already knows.

Usage: python tools/mechanics_check.py [library json] [--duties=<ContentFinderCondition.csv>] [--clashes]

Coverage: timeline lines with no tag today that the library would fill, by kind of content.
Agreement: lines tagged by both. --clashes lists every line where they differ.
Hit sizes: kinds against how many players each hit struck in top kills (Data/hitweights.json).

Lines are matched by ability id, then by ability name within the fight's own modules, like Mit
Planner's own trigger tags. A fight's modules are those that share an ability id with its timeline,
plus, with --duties (csv/en of xivapi/ffxiv-datamining), those of the same duty. Spread and Mechanic count as the same kind: Mit Planner has no Spread.
"""
import csv
import json
import re
import sys
import zipfile
from collections import Counter, defaultdict
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1] / "MitPlanner"
args = [a for a in sys.argv[1:] if not a.startswith("--")]
library = json.loads(Path(args[0] if args else ROOT / "Data" / "mechanics.json").read_text(encoding="utf-8"))["fights"]
weights = json.loads((ROOT / "Data" / "hitweights.json").read_text(encoding="utf-8"))["fights"]
curated_cs = (ROOT / "CuratedFights.cs").read_text(encoding="utf-8")
LINE = re.compile(r'^\s*[\d.]+\s+"([^"]+)"\s+#?\s*(?:Ability|StartsUsing) \{[^}]*?id: (\[[^\]]*\]|"[^"]+")', re.M)
BUSTER = ("TankBuster", "SharedTankBuster")


def plain(name):
    name = re.sub(r"\([^)]*\)|\s+x\d.*", "", name)
    return re.sub(r"[^a-z]", "", re.sub(r"(AOE|Visual|Ability|Cast|First|Rest|\d+)+$", "", name).lower())


def same(kind):
    return "Mechanic" if kind == "Spread" else kind


by_id = {a["id"]: (a["kind"], f) for f in library for a in f["actions"]}
of_territory = defaultdict(list)
for path in (a.split("=", 1)[1] for a in sys.argv if a.startswith("--duties=")):
    with open(path, encoding="utf-8-sig") as file:
        rows = list(csv.reader(file))
    head = next(i for i, r in enumerate(rows) if r and r[0] == "#")
    col = rows[head].index("TerritoryType")
    territory = {int(r[0]): int(r[col]) for r in rows[head + 1:] if r and r[0].isdigit() and r[col].isdigit()}
    for f in library:
        for duty in f["duties"]:
            of_territory[territory.get(duty)].append(f)
curated = {}
for m in re.finditer(r"\[(\d{3,4})\]\s*=(.*?)(?=\n\s*\[\d{3,4}\]\s*=|\Z)", curated_cs, re.S):
    curated[int(m[1])] = dict(re.findall(r'\["([^"]+)"\]\s*=\s*MechanicType\.(\w+)', m[2]))

stats, clashes, sized, wrong = defaultdict(Counter), [], Counter(), []
bundle = zipfile.ZipFile(ROOT / "Timelines" / "cactbot.zip")
for e in json.loads(bundle.read("index.json")):
    trigger = {int(i, 16): k for k, ids in e["triggerIds"].items() for i in ids}
    lines = {}
    for label, ids in LINE.findall(bundle.read(f"timelines/{e['path']}.txt").decode("utf-8")):
        if not label.startswith("--"):
            lines.setdefault(label, set()).update(int(x, 16) for x in re.findall(r'"([0-9A-Fa-f]{2,5})"', ids))
    modules = {by_id[i][1]["module"]: by_id[i][1] for ids in lines.values() for i in ids if i in by_id}
    modules |= {f["module"]: f for f in of_territory[e["territory"]]}
    names = {}
    for f in modules.values():
        for a in f["actions"]:
            names.setdefault(plain(a["name"]), a["kind"])
    s = stats[e["category"]]
    s["fights"] += 1
    s["in library"] += bool(modules)
    hits = weights.get(str(e["territory"]), {}).get("hits", {})
    mine = curated.get(e["territory"], {})
    for label, ids in lines.items():
        now = mine.get(label) or e["tags"].get(label) or next((trigger[i] for i in ids if i in trigger), None)
        lib = next((by_id[i][0] for i in sorted(ids) if i in by_id), None) or names.get(plain(label))
        s["lines"] += 1
        s["tagged"] += bool(now)
        if lib and not now:
            s["added"] += 1
            s["added damage"] += same(lib) != "Mechanic"
        elif lib:
            s["both"] += 1
            if same(lib) != now:
                s["differ"] += 1
                clashes.append((e["path"], label, "ours " + now, "library " + lib))
        hit = hits.get(label + "#1")
        if hit and lib and same(lib) != "Mechanic":
            ok = (hit["tankOnly"] if lib in BUSTER else hit["targets"] >= 6 if lib == "Raidwide"
                  else not hit["tankOnly"] and hit["targets"] >= 3)
            sized[ok] += 1
            if not ok:
                wrong.append((e["path"], label, lib, f"{hit['raw']:.2f} of max HP, {hit['targets']} players, tanks only: {hit['tankOnly']}"))

total = Counter()
cols = ["fights", "in library", "lines", "tagged", "added", "added damage", "both", "differ"]
print(f"{'':18}" + "".join(f"{c:>13}" for c in cols))
for cat, s in sorted(stats.items()):
    total.update(s)
    print(f"{cat:18}" + "".join(f"{s[c]:13}" for c in cols))
print(f"{'Total':18}" + "".join(f"{total[c]:13}" for c in cols))
print(f"Agreement on lines tagged by both: {100 * (1 - total['differ'] / max(1, total['both'])):.1f}%")
print(f"Hit sizes: {sized[True]} of {sum(sized.values())} kinds fit the top kills")
for w in wrong:
    print("  " + " | ".join(w))
if "--clashes" in sys.argv:
    print("Clashes:")
    for c in clashes:
        print("  " + " | ".join(c))
