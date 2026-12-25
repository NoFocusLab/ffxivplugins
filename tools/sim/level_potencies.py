"""Per-level potencies for Combat Pilot's job files, from the game's own tooltips.

The tooltips in the game files carry level conditions ("<If(level >= 84)>200<Else/>150</If>"). Most public
extracts flatten them to level 100; InfSein/ffxiv-datamining-mixed keeps them:
  https://raw.githubusercontent.com/InfSein/ffxiv-datamining-mixed/master/en/ActionTransient.csv
Rendering each tooltip at every level it changes gives the exact number at every level, down to the
action's first one. At level 100 they are compared with CombatPilot.Sim/actions.json's own tooltip
numbers (a different extract of the current patch): a difference stops the run, so an old extract is
never written.

Written into CombatPilot/Jobs/*.json, only where the number is not level 100's all the way down:
  "potencyAt" / "comboPotencyAt" / "dotPotencyAt": {"1": 150, "84": 200}   from that level up
  the same "potencyAt" inside a boost (Requiescat's 600 / 650 / 700 on Holy Spirit)
and into CombatPilot.Sim/level_potencies.json, which "check" holds every bound job to.

Usage: python3 tools/sim/level_potencies.py <ActionTransient.csv>   (re-running replaces the tables)
"""
import csv, json, re, sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
JOB_IDS = dict(PLD=19, MNK=20, WAR=21, DRG=22, BRD=23, WHM=24, BLM=25, SMN=27, SCH=28, NIN=30, MCH=31, DRK=32,
               AST=33, SAM=34, RDM=35, GNB=37, DNC=38, RPR=39, SGE=40, VPR=41, PCT=42)
TOP = 100
# Player parameters in the conditions: 68 = job, 72 = level.
COMPARE = {
    "Equal": lambda a, b: a == b, "NotEqual": lambda a, b: a != b,
    "GreaterThanOrEqualTo": lambda a, b: a >= b, "GreaterThan": lambda a, b: a > b,
    "LessThanOrEqualTo": lambda a, b: a <= b, "LessThan": lambda a, b: a < b,
}
# Boosts whose tooltip has no number of its own: a share of the action's potency, else a fixed amount on top.
BOOST_RATIO = {"Kassatsu": 1.3, "Barrage": 3}


def close(s, i):
    """Index of the ')' that closes the '(' at i."""
    depth = 0
    for j in range(i, len(s)):
        depth += (s[j] == "(") - (s[j] == ")")
        if depth == 0:
            return j
    raise ValueError("unbalanced condition: " + s[i:i + 60])


def value(c, job, level):
    m = re.match(r"(\w+)\((.*)\)$", c)
    if m and m[1] in COMPARE:
        depth = 0
        for k, ch in enumerate(m[2]):
            depth += (ch == "(") - (ch == ")")
            if ch == "," and depth == 0:
                return COMPARE[m[1]](value(m[2][:k], job, level), value(m[2][k + 1:], job, level))
    if m and m[1] == "PlayerParameter":
        return {"68": job, "72": level}.get(m[2], 0)
    return int(c) if re.fullmatch(r"-?\d+", c) else c


def render(s, job, level):
    def block(i):
        out = ""
        while i < len(s):
            if s.startswith("<If(", i):
                j = close(s, i + 3)
                yes, k = block(j + 2)
                no = ""
                if s.startswith("<Else/>", k):
                    no, k = block(k + 7)
                out += yes if value(s[i + 4:j], job, level) else no
                i = k + 5  # </If>
            elif s.startswith("<Else/>", i) or s.startswith("</If>", i):
                return out, i
            else:
                out += s[i]
                i += 1
        return out, i

    t = block(0)[0]
    t = re.sub(r"<UI(Foreground|Glow)>[0-9A-F]*</UI\1>|<[^<>]*>", "", t).replace("**", "").replace("\r", "")
    return re.sub(r"(\d),(\d{3})", r"\1\2", t)


def first(pattern, text):
    m = re.search(pattern, text)
    return float(m[1]) if m else None


def numbers(text):
    return {
        "potency": first(r"(?<!Cure )[Pp]otency of (\d+)", text),
        "combo": first(r"Combo Potency: ?(\d+)", text),
        "dot": first(r"over time\.?\s*Potency: ?(\d+)", text),
    }


def steps(at):
    """{level: value} with only the levels where it changes; None when it never does."""
    out, prev = {}, None
    for lv in sorted(at):
        if at[lv] != prev:
            out[lv] = prev = at[lv]
    return out if len(out) > 1 else None


def tidy(v):
    return int(v) if v == int(v) else v


def main():
    tips = {int(r[0]): r[1] for r in csv.reader(open(sys.argv[1], encoding="utf-8-sig")) if len(r) > 1 and r[0].isdigit()}
    snap = json.loads((ROOT / "CombatPilot.Sim" / "actions.json").read_text(encoding="utf-8"))
    check, bad = {}, []
    writes = {}
    for path in sorted((ROOT / "CombatPilot" / "Jobs").glob("*.json")):
        raw = path.read_text(encoding="utf-8")
        # One key per line (as json.dumps writes it) or hand-laid out: tables follow the file's own style.
        spread = raw.rstrip("\n") == json.dumps(json.loads(raw), indent=1, ensure_ascii=False)
        own = {a["name"]: a["potencyAt"] for a in json.loads(raw)["actions"] if a.get("keepPotency") and "potencyAt" in a}
        raw = re.sub(r'\s*"(?:potencyAt|comboPotencyAt|dotPotencyAt)": \{[^}]*\},', "", raw)
        d = json.loads(raw)
        job = d["job"]
        if job not in JOB_IDS:
            continue
        for a in d["actions"]:
            row = snap[job]["actions"].get(a["name"])
            if not row or not tips.get(row["id"]):
                continue
            tip = tips[row["id"]]
            levels = sorted({row["level"], TOP} | {int(x) for x in re.findall(r"PlayerParameter\(72\),(\d+)", tip) if int(x) > row["level"]})
            text = {lv: render(tip, JOB_IDS[job], lv) for lv in levels}
            at = {lv: numbers(text[lv]) for lv in levels}
            top = at[TOP]
            want = row.get("tooltipPotency") or 0
            if want and top["potency"] and want != top["potency"]:
                bad.append(f"{job} {a['name']}: {top['potency']} here, {want} in actions.json")
            tables, rec = {}, {}

            def table(key, field, file):
                if not file or top[field] is None or any(at[lv][field] is None for lv in levels):
                    return
                if file != top[field]:
                    bad.append(f"{job} {a['name']} {field}: job file {file}, tooltip {top[field]}")
                rec[field] = {str(lv): tidy(at[lv][field]) for lv in levels if lv == levels[0] or at[lv][field] != at[levels[levels.index(lv) - 1]][field]}
                if s := steps({lv: at[lv][field] for lv in levels}):
                    tables[key] = {str(k): tidy(v) for k, v in s.items()}

            if a["name"] in own:  # hand-written: Fire under Astral Fire I / II / III
                tables["potencyAt"] = own[a["name"]]
            elif not a.get("keepPotency"):
                table("potencyAt", "potency", a.get("potency"))
            table("comboPotencyAt", "combo", a.get("comboPotency"))
            table("dotPotencyAt", "dot", (a.get("dot") or {}).get("potency"))
            boosts = {}
            for n, b in enumerate(a.get("boosts", [])):
                bp = b.get("potency")
                if not bp or bp == a.get("potency"):
                    continue
                label = next((l for l in (rf"{re.escape(b['status'])} Potency: ?(\d+)", rf"{re.escape(b['status'])}: Potency is increased to (\d+)")
                              if first(l, text[TOP]) == bp), None)
                if label:
                    vals = {lv: first(label, text[lv]) for lv in levels}
                    vals = {lv: v for lv, v in vals.items() if v is not None}
                else:
                    # A combo-only boost sits on the combo potency.
                    f = "combo" if b.get("comboOnly") and a.get("comboPotency") else "potency"
                    base = top[f]
                    ratio = BOOST_RATIO.get(b["status"])
                    vals = {} if base is None or any(at[lv][f] is None for lv in levels) else \
                        {lv: round(at[lv][f] * ratio) if ratio else at[lv][f] + bp - base for lv in levels}
                    if vals and abs(vals[TOP] - bp) > 1:
                        bad.append(f"{job} {a['name']} under {b['status']}: {vals[TOP]} here, {bp} in the job file")
                    if vals:
                        vals[TOP] = bp
                if s := steps(vals):
                    boosts[n] = {str(k): tidy(v) for k, v in s.items()}
            if rec:
                check.setdefault(job, {})[a["name"]] = rec
            if not tables and not boosts:
                continue
            m = re.search(r'(\s*)"name": ' + re.escape(json.dumps(a["name"], ensure_ascii=False)) + ",", raw)
            sep = m[1] if spread else " "
            dump = lambda t: json.dumps(t, indent=1).replace("\n", sep) if spread else json.dumps(t)
            raw = raw[:m.end()] + "".join(f'{sep}"{k}": {dump(t)},' for k, t in tables.items()) + raw[m.end():]
            for n, t in boosts.items():
                start = raw.index('"boosts"', m.end())
                for _ in range(n + 1):
                    start = raw.index("{", start + 1) if _ == 0 else raw.index("{", raw.index("}", raw.index('"potency"', start)))
                gap = re.match(r"\s*", raw[start + 1:])[0]
                body = json.dumps(t, indent=1).replace("\n", gap) if "\n" in gap else json.dumps(t)
                raw = raw[:start + 1] + (gap or "") + f'"potencyAt": {body},' + (gap or " ") + raw[start + 1:].lstrip()
        json.loads(raw)
        writes[path] = raw
    if bad:
        sys.exit("Not written, the extract and the job files disagree at level 100:\n  " + "\n  ".join(bad))
    for path, raw in writes.items():
        path.write_text(raw, encoding="utf-8")
    out = {"_about": "Tooltip potencies by level (from that level up), written by tools/sim/level_potencies.py; check holds the job files to them."}
    (ROOT / "CombatPilot.Sim" / "level_potencies.json").write_text(
        json.dumps(out, ensure_ascii=False)[:-1] + ",\n" + ",\n".join(
            f' "{j}": {{\n' + ",\n".join(f"  {json.dumps(n, ensure_ascii=False)}: {json.dumps(v)}" for n, v in acts.items()) + "\n }"
            for j, acts in check.items()) + "\n}\n", encoding="utf-8")
    print(f"{sum(len(v) for v in check.values())} actions checked, {len(writes)} job files written")


main()
