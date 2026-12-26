"""Build Mit Planner's hit-size table ("how hard each mechanic hits") from the FFLogs pull in the
private logs repo (fflogs/healers/<zone>/analysis.json from fflogs/analyze.py, plus the logs for
damage types). Output: one entry per timeline line, as Mit Planner keys them ("Killer Voice#1").

Usage: python tools/build_hit_weights.py <ffxiv-combat-logs checkout> MitPlanner/Data/hitweights.json [zones]
  zones: comma-separated FFLogs zone ids (default: 73 plus every pulled zone with extremes)

'raw' is the median share of max HP a hit takes before mitigation and shields, over the top kills
(FFLogs: (amount + absorbed) / multiplier / max HP). 'type' is physical / magical / other.
Built only from public top kills, so it ships with the plugin (owner's OK, Dec 20) as
MitPlanner/Data/hitweights.json. Never build it from your own recorder logs: those stay private.
A hitweights.json in Mit Planner's settings folder overrides the bundled one.
"""
import collections, glob, gzip, json, re, statistics, sys, zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]

# FFLogs encounter -> (territory, cactbot timeline). AAC Heavyweight (Savage, zone 73), patch 7.4-7.55, by id;
# the extremes (several FFLogs zones) by encounter name.
ENCOUNTERS = {"101": (1321, "07-dt/raid/r9s"), "102": (1323, "07-dt/raid/r10s"), "103": (1325, "07-dt/raid/r11s"),
              "104": (1327, "07-dt/raid/r12s"), "105": (1327, "07-dt/raid/r12s")}
# FFLogs name (part of it) -> cactbot file, for every extreme with a timeline. Territories come from the bundle's index.
EXTREMES = {k: k.replace(" ", "-") for k in (
    "enuo", "doomtrain", "arkveld", "necron", "zelenia", "valigarmanda", "zoraal ja", "queen eternal",
    "zodiark", "hydaelyn", "endsinger", "barbariccia", "rubicante", "golbez", "zeromus",
    "titania", "innocence", "hades", "varis", "susano", "lakshmi", "shinryu", "byakko", "tsukuyomi", "suzaku", "seiryu",
    "ravana", "thordan", "sephirot", "sophia", "zurvan")} | {
    "ruby weapon": "ruby_weapon", "emerald weapon": "emerald_weapon", "diamond weapon": "diamond_weapon",
    "warrior of light": "wol"}


def extremes():
    index = json.loads(zipfile.ZipFile(ROOT / "MitPlanner" / "Timelines" / "cactbot.zip").read("index.json"))
    files = {f["path"].rsplit("/", 1)[1]: (f["territory"], f["path"]) for f in index if f["path"].endswith("-ex")}
    return {name: files[file + "-ex"] for name, file in EXTREMES.items()}


BY_NAME = extremes()
TYPES = {128: "physical", 1024: "magical"}


def default_zones(healers):
    zs = ["73"]
    for zj in sorted(healers.glob("*/zone.json")):
        z = json.loads(zj.read_text(encoding="utf-8"))
        if z.get("difficulty") == 100 and (zj.parent / "analysis.json").exists() and \
                any(k in e["name"].lower() for e in z["encounters"] for k in BY_NAME):
            zs.append(zj.parent.name)
    return zs


def where(zone, enc, name):
    if zone == "73":
        return ENCOUNTERS.get(enc)
    return next((v for k, v in BY_NAME.items() if k in (name or "").lower()), None)

LINE = re.compile(r'^\s*(\d+(?:\.\d+)?)\s+"([^"]*)"')


def keys_for(path):
    """(time, label) -> "label#occurrence", counting occurrences in file order as Timeline.Parse does."""
    counts, out = collections.Counter(), {}
    bundle = zipfile.ZipFile(ROOT / "MitPlanner" / "Timelines" / "cactbot.zip")
    for raw in bundle.read(f"timelines/{path}.txt").decode("utf-8").splitlines():
        line = re.split(r'#(?=(?:[^"]*"[^"]*")*[^"]*$)', raw)[0].strip()
        if re.match(r'^\d+(?:\.\d+)?\s+label\s+"', line):
            continue
        m = LINE.match(line)
        if not m:
            continue
        label = m.group(2)
        counts[label] += 1
        out[(round(float(m.group(1)), 1), label)] = f"{label}#{counts[label]}"
    return out


def main():
    logs_repo, out = Path(sys.argv[1]), Path(sys.argv[2])
    healers = logs_repo / "fflogs" / "healers"
    zones = sys.argv[3].split(",") if len(sys.argv) > 3 else default_zones(healers)

    # Damage type per ability id, from the logs' damage-taken tables.
    ability_type = {}
    for zone in zones:
        for f in glob.glob(str(healers / zone / "logs" / "*.json.gz")):
            d = json.load(gzip.open(f))
            for e in d.get("tables", {}).get("taken", {}).get("data", {}).get("entries", []):
                ability_type.setdefault(e["guid"], TYPES.get(e.get("type"), "other"))

    fights = {}
    for zone, enc, info in [(z, e, i) for z in zones
                            for e, i in json.loads((healers / z / "analysis.json").read_text(encoding="utf-8"))["encounters"].items()]:
        w = where(zone, enc, info.get("name"))
        if not w:
            continue
        territory, path = w
        keys = keys_for(path)
        f = fights.setdefault(str(territory), {"name": info["name"], "hits": {}})
        if info["name"] not in f["name"]:
            f["name"] += " / " + info["name"]
        for r in info.get("mechanics", []):
            tl = r.get("timeline")
            if not tl or r.get("raw") is None:
                continue
            key = keys.get((round(tl["t"], 1), tl["label"]))
            if not key:
                continue
            hit = {"raw": round(r["raw"], 3), "targets": r["n"], "tankOnly": bool(r["tank_only"]),
                   "type": ability_type.get(int(r["id"], 16), "other"), "logs": r["logs"]}
            have = f["hits"].get(key)
            if have is None or hit["raw"] > have["raw"]:  # several abilities on one line: the biggest
                f["hits"][key] = hit

    result = {
        "source": "FFLogs top public kills (savage and extreme), median share of max HP before mitigation",
        "fights": fights,
    }
    out.write_text(json.dumps(result, indent=1, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"{sum(len(f['hits']) for f in fights.values())} hits in {len(fights)} fights -> {out}")


if __name__ == "__main__":
    main()
