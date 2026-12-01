"""Per-level potencies for Combat Pilot's job files, from the game's trait descriptions.

The public game data only carries each tooltip at level 100 (the level conditions are flattened), but
every trait that raises a potency says so: "Melee Mastery II (94): Increases the potency of Heavy Swing
to 240, Maim to 190 ...". This writes, per action:
  "potencyAt":    {"84": 200, "94": 240}   direct potency from that level up
  "dotPotencyAt": {"72": 60}               damage over time per tick ("Dia and its damage over time to 85")
Below the first trait level the action's base potency isn't in the data: the binding uses the first
trait's value there [Estimate: an upper bound]. At and above the last trait level the job file's own
(level-100) number stands.

Usage: python3 tools/sim/add_trait_potencies.py <ffxiv-datamining checkout>   (edits CombatPilot/Jobs/*.json)
Re-running replaces the tables.
"""
import csv, json, re, sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
dm = Path(sys.argv[1]) / "csv" / "en"


def read(name):
    with open(dm / name, encoding="utf-8-sig") as f:
        rows = list(csv.reader(f))
    head = next(i for i, r in enumerate(rows) if r and r[0] == "#")
    return [dict(zip(rows[head], r)) for r in rows[head + 1:] if r and r[0].isdigit()]


tt = {}
with open(dm / "TraitTransient.csv", encoding="utf-8-sig") as f:
    for r in csv.reader(f):
        if r and r[0].isdigit() and len(r) > 1:
            tt[int(r[0])] = r[1].replace("**", "")
jobs = {r["#"]: r["Abbreviation"] for r in read("ClassJob.csv")}

SKIP = re.compile(r"up to \d|while under|increase for|simulacrum", re.I)  # per item: conditional values
VAL = r"([\d,]+)"


def items(segment):
    """'Heavy Swing to 240, Maim to 190, and Fell Cleave to 580' -> [(names, value, dot, both)]."""
    out, pending = [], []
    segment = re.sub(r"(\d),(\d{3})", r"\1\2", segment)  # 1,400 -> 1400 before splitting the list on commas
    for part in re.split(r",\s*(?:and\s+)?|\s+and\s+(?=[^,]*? to [\d,]+)", segment):
        part = part.strip().rstrip(".")
        if not part or SKIP.search(part):
            continue
        m = re.match(r"(?:both )?(.+?)\s+(?:potency\s+)?to " + VAL + r"$", part)
        if not m:
            pending.append(part)  # 'Gekko, Kasha, and Yukikaze to 110': names share the value
            continue
        name, val = m.group(1), int(m.group(2).replace(",", ""))
        both = " and its damage over time" in name
        dot = both or "damage over time" in name
        name = re.sub(r"(?:'s)?\s*(?:and its )?damage over time(?: effect)?$", "", name).strip()
        names = [n.strip() for n in re.split(r"\s+and\s+", name)] + pending
        pending = []
        out.append((names, val, dot, both))
    return out


def tables():
    """job -> action -> {'potencyAt': {lvl: v}, 'dotPotencyAt': {lvl: v}}"""
    res = {}
    for r in read("Trait.csv"):
        lvl = int(r["Level"] or 0)
        job = jobs.get(r["ClassJob"])
        if lvl == 0 or lvl >= 100 or not job:
            continue
        text = tt.get(int(r["#"]), "").replace("\n", " ")
        for sent in re.split(r"(?<=\.)\s+", text):
            if "potency" not in sent or re.search(r"Cure|healing|barrier|Restores", sent, re.I):
                continue
            m = re.search(r"potency of (.+?)\.?$", sent) or re.search(r"[Ii]ncreases (.+? potency to [\d,]+)", sent)
            if not m:
                continue
            for names, val, dot, both in items(m.group(1)):
                for n in names:
                    t = res.setdefault(job, {}).setdefault(n, {})
                    if dot:
                        t.setdefault("dotPotencyAt", {})[lvl] = val
                    if not dot or both:
                        t.setdefault("potencyAt", {})[lvl] = val
    return res


def main():
    tabs = tables()
    for path in sorted((ROOT / "CombatPilot" / "Jobs").glob("*.json")):
        raw = path.read_text(encoding="utf-8")
        # Old tables out (re-running replaces them); inserted as text so each file keeps its own layout.
        raw = re.sub(r' "(?:dot)?[pP]otencyAt": \{[^}]*\},', "", raw)
        d = json.loads(raw)
        t = {}
        for abbr in d["classJobs"]:
            for n, v in tabs.get(abbr, {}).items():
                t.setdefault(n, {}).update(v)
        done = []
        for a in d["actions"]:
            v = t.get(a["name"])
            if not v:
                continue
            p = v.get("potencyAt")
            # An action with no direct potency (Eukrasian Dosis) takes the number as its damage over time.
            if p and not a.get("potency") and "dot" in a and "dotPotencyAt" not in v:
                v = {"dotPotencyAt": p}; p = None
            add = ""
            if p and a.get("potency"):
                add += ' "potencyAt": ' + json.dumps({str(k): p[k] for k in sorted(p)}) + ","
            dp = v.get("dotPotencyAt")
            if dp and "dot" in a:
                add += ' "dotPotencyAt": ' + json.dumps({str(k): dp[k] for k in sorted(dp)}) + ","
            if not add:
                continue
            key = '"name": ' + json.dumps(a["name"], ensure_ascii=False) + ","
            if raw.count(key) != 1:
                print(f"{d['job']}: {a['name']}: name not found once, skipped"); continue
            raw = raw.replace(key, key + add)
            done.append(a["name"])
        json.loads(raw)  # still valid
        path.write_text(raw, encoding="utf-8")
        print(f"{d['job']}: {len(done)} actions: " + ", ".join(done))


main()
