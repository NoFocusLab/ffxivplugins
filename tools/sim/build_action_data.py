"""Build the simulator's action data from the public game data (xivapi/ffxiv-datamining csv/en),
for every action named in Combat Pilot's job files. Run once per patch, commit the output.

Usage: python tools/sim/build_action_data.py <ffxiv-datamining checkout> [out=CombatPilot.Sim/actions.json]
"""
import csv, json, sys
from pathlib import Path

# Recasts seen in live logs that differ from the CSV dump (the owner's SAM log, 2026-11-30: Senei every 60-65 s).
LIVE_FIXES = {}  # (Senei's 60 s, seen live on 2026-11-30, now comes from its trait: Enhanced Hissatsu, 94)

ROOT = Path(__file__).resolve().parents[2]
dm = Path(sys.argv[1]) / "csv" / "en"
out = Path(sys.argv[2]) if len(sys.argv) > 2 else ROOT / "CombatPilot.Sim" / "actions.json"

def read(name):
    with open(dm / name, encoding="utf-8-sig") as f:
        rows = list(csv.reader(f))
    # Some exports have a type row and an offset row before data; the header is the row starting with '#'.
    head = next(i for i, r in enumerate(rows) if r and r[0] == "#")
    cols = rows[head]
    return [dict(zip(cols, r)) for r in rows[head + 1:] if r and r[0].isdigit()]

cats = {int(r["#"]): r for r in read("ClassJobCategory.csv")}
# Tooltips: "N% less for all remaining enemies" (the plugin reads the same, JobBinding.Game.cs FalloffRe).
import re
tips = {}
with open(dm / "ActionTransient.csv", encoding="utf-8-sig") as f:
    for r in csv.reader(f):
        if r and r[0].isdigit() and len(r) > 1: tips[int(r[0])] = r[1]
FALLOFF = re.compile(r"(\d+)% less for all remaining enemies")
POTENCY = re.compile(r"potency of ([\d,]+)")
# Heals (the heal-replay's estimate of what a planner call would have restored): the direct cure, and a
# regen's per-tick cure and duration ("**Regen** **Cure Potency:** 250 **Duration:** 15s", "Gradually restores").
CURE = re.compile(r"Cure Potency:\s*\**\s*([\d,]+)")
REGEN = re.compile(r"(?:Regen\**\s*\**\s*|Gradually restores[^*]*?\**\s*|healing over time effect[^*]*?\**\s*)Cure Potency:\s*\**\s*([\d,]+).*?Duration:\s*\**\s*(\d+)s", re.S)


def cure(tip):
    """(direct cure potency, regen potency per tick, regen seconds); 0s when the tooltip states none."""
    tip = re.sub(r"\s+", " ", tip)
    regen = REGEN.search(tip)
    direct = 0
    for m in CURE.finditer(tip):
        if regen and regen.start() <= m.start() < regen.end(): continue
        # Only a cure that restores HP (a barrier's "heal of 300 potency" absorbs; Haimatinon's expiry heal is later).
        if not re.search(r"restor", tip[:m.start()], re.I): break
        direct = int(m.group(1).replace(",", "")); break
    return direct, (int(regen.group(1).replace(",", "")) if regen else 0), (int(regen.group(2)) if regen else 0)
# Positionals from the tooltip (the owner, Dec 2026: the descriptions are the authority, not RSR or hand-written files).
POS_SIDE = re.compile(r"from a target's (rear|flank)|\b(Rear|Flank) (?:Combo |Enhanced )*Potency", re.I)
POS_PLAIN = re.compile(r"potency of ([\d,]+)\.?\s*\**\s*([\d,]+)\**\s+when executed from a target's (?:rear|flank)", re.I)
POS_COMBO = re.compile(r"(?<!Rear )(?<!Flank )Combo Potency:\**\s*([\d,]+).*?(?:Rear|Flank) Combo Potency:\**\s*([\d,]+)", re.I | re.S)


def positional(tip):
    """('rear'|'flank'|None, bonus over the same hit from elsewhere or 0)."""
    m = POS_SIDE.search(tip)
    if not m: return None, 0
    side = (m.group(1) or m.group(2)).lower()
    num = lambda x: int(x.replace(",", ""))
    if (p := POS_PLAIN.search(tip)): return side, num(p.group(2)) - num(p.group(1))
    if (c := POS_COMBO.search(tip)): return side, num(c.group(2)) - num(c.group(1))
    return side, 0
actions = read("Action.csv")
T = lambda v: v == "True"

# Charges by level, from the traits that add them (the action data carries only the level-100 number):
# "Allows the accumulation of charges for consecutive uses of **Soul Slice** ... Maximum Charges: 2" (1 below),
# "Allows a third charge of **Onslaught**" (2 below). The simulator binds the count for its level.
jobs_by_id = {r["#"]: r["Abbreviation"] for r in read("ClassJob.csv")}
trait_tt = {}
with open(dm / "TraitTransient.csv", encoding="utf-8-sig") as f:
    for r in csv.reader(f):
        if r and r[0].isdigit() and len(r) > 1: trait_tt[int(r[0])] = r[1]
ACCUM = re.compile(r"[Aa]llows the accumulation of charges for consecutive uses of (.+?)\.\s*\**\s*Maximum Charges:\s*\**\s*(\d+)", re.S)
NTH = re.compile(r"[Aa]llows a (second|third|fourth) charge of (.+?)\.", re.S)
charge_traits = {}  # (job abbr, action name) -> {level: charges}
recast_traits = {}  # (job abbr, action name) -> {level: recast seconds}
RECAST = re.compile(r"Reduces (.+?) recast tim(?:e|er) to (\d+) seconds")
def add_trait(abbr, lvl, tip):
    found_c = []
    if (m := ACCUM.search(tip)): found_c.append((m.group(1), int(m.group(2)), 1))
    elif (m := NTH.search(tip)):
        n = {"second": 2, "third": 3, "fourth": 4}[m.group(1)]
        found_c.append((m.group(2), n, n - 1))
    # "Reduces **Manafont** recast time to 100 seconds": the action data has the base recast (120).
    if (m := RECAST.search(tip)):
        for name in re.findall(r"\*\*\s*(.+?)\s*\*\*", m.group(1)):
            recast_traits.setdefault((abbr, name), {})[lvl] = float(m.group(2))
    for names, n, below in found_c:
        for name in re.findall(r"\*\*\s*(.+?)\s*\*\*", names):
            d = charge_traits.setdefault((abbr, name), {})
            d[lvl] = n
            d.setdefault(0, below)

for t in read("Trait.csv"):
    lvl, tid = int(t["Level"] or 0), int(t["#"])
    tip = trait_tt.get(tid, "")
    if not lvl or not tip: continue
    # Role traits (Enhanced Swiftcast) name a job category instead of one job: the trait counts for each job in it.
    if t["ClassJob"] != "0": abbrs_t = [jobs_by_id.get(t["ClassJob"], "")]
    else: abbrs_t = [a for a, v in cats.get(int(t["ClassJobCategory"] or 0), {}).items() if v == "True" and len(a) == 3 and a.isupper()]
    for abbr in abbrs_t:
        if abbr: add_trait(abbr, lvl, tip)

out_data = {}
for job_file in sorted((ROOT / "CombatPilot" / "Jobs").glob("*.json")):
    job = json.loads(job_file.read_text(encoding="utf-8"))
    abbrs = job["classJobs"]
    names = {a["name"] for a in job["actions"]}
    found = {}
    for r in actions:
        n = r["Name"]
        if n not in names or T(r["IsPvP"]) or int(r["ClassJobLevel"] or 0) == 0: continue
        cat = cats.get(int(r["ClassJobCategory"] or 0), {})
        if not any(T(cat.get(a, "False")) for a in abbrs): continue
        # Prefer the hotbar version when a name exists twice (as the plugin does).
        if n in found and not (not found[n]["_player"] and T(r["IsPlayerAction"])): continue
        found[n] = {
            "_player": T(r["IsPlayerAction"]),
            "id": int(r["#"]), "level": int(r["ClassJobLevel"]),
            "cdGroup": int(r["CooldownGroup"]), "cdGroup2": int(r["AdditionalCooldownGroup"]),
            "recast": int(r["Recast100ms"]) / 10, "cast": int(r["Cast100ms"]) / 10,
            "maxCharges": int(r["MaxCharges"]), "range": int(r["Range"]),
            "effectRange": int(r["EffectRange"]), "castType": int(r["CastType"]), "xAxis": int(r["XAxisModifier"]),
            "mpCost": int(r["PrimaryCostValue"]) * 100 if r["PrimaryCostType"] == "3" else 0,
            "canTargetParty": T(r["CanTargetParty"]), "comboFrom": int(r["ActionCombo"] or 0),
            "affectsPosition": T(r["AffectsPosition"]),
            "falloff": (int(m.group(1)) / 100 if (m := FALLOFF.search(tips.get(int(r["#"]), ""))) else 0),
            "positional": positional(tips.get(int(r["#"]), ""))[0],
            "positionalBonus": positional(tips.get(int(r["#"]), ""))[1],
            # The level-100 tooltip's first potency (the simulator's check compares the job file to it).
            "tooltipPotency": (int(m.group(1).replace(",", "")) if (m := POTENCY.search(tips.get(int(r["#"]), ""))) else 0),
        }
        cd, cr, cs = cure(tips.get(int(r["#"]), ""))
        if cd: found[n]["curePotency"] = cd
        if cr: found[n]["regenPotency"], found[n]["regenSeconds"] = cr, cs
        rt = next((v for a in abbrs if (v := recast_traits.get((a, n)))), None)
        if rt:
            # Recast by level ("0": the action's own); "recast" becomes level 100's, as the game has it there.
            found[n]["recastAt"] = {"0": found[n]["recast"], **{str(k): v for k, v in sorted(rt.items())}}
            found[n]["recast"] = rt[max(rt)]
        ct = next((v for a in abbrs if (v := charge_traits.get((a, n)))), None)
        if ct: found[n]["chargesAt"] = {str(k): v for k, v in sorted(ct.items()) if k == 0 or k > 0}
    for v in found.values(): v.pop("_player")
    # Where the game behaves differently from this data dump, as seen in live logs.
    for n, fix in LIVE_FIXES.get(job["job"], {}).items():
        if n in found: found[n].update(fix)
    missing = sorted(names - set(found) - {"Potion"})
    out_data[job["job"]] = {"actions": found, "missing": missing}
    print(f"{job['job']}: {len(found)} actions" + (f"; not in game data: {missing}" if missing else ""))

out.parent.mkdir(parents=True, exist_ok=True)
out.write_text(json.dumps(out_data, indent=1) + "\n", encoding="utf-8")
print("wrote", out)
