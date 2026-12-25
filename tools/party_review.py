"""Party review: what every player in a dungeon run did, and what the run says about healing and AoE.

Usage: python3 tools/party_review.py LOG.jsonl.gz [...] [--include-excluded] [--json OUT.json]

Per pull (combat on -> off):
  - length, most enemies at once, time to kill
  - damage taken per second by each party member (tank vs the rest), healing received,
    overheal [Estimate: heal - missing HP just before it; needs recorder 0.4.6+], HoT ticks
Per player (you, party slots, Trust NPCs):
  - damage, GCDs, the actions they pressed most
  - AoE choices: for each GCD, how many enemies were in reach of an AoE (from positions,
    recorder 0.4.6+), whether they pressed AoE or single target, against the breakpoint below
  - for healers: each heal, the target's HP % when it landed, overheal

AoE actions and radii come from CombatPilot/Jobs/*.json ("aoe", "radius"). Breakpoints are the
simulator's 0.25.x results [Estimate], Icy Veins where they differ.
"""
import gzip, json, math, sys, glob, os
from collections import defaultdict, Counter

sys.path.insert(0, os.path.dirname(__file__))
from excluded_runs import raw_reason  # noqa: E402

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
TANKS = {"PLD", "WAR", "DRK", "GNB", "GLA", "MRD"}
HEALERS = {"WHM", "SCH", "AST", "SGE", "CNJ"}
# Enemies at which a full AoE rotation beats single target [Estimate: simulator 0.25.x / Icy Veins].
BREAKPOINT = defaultdict(lambda: 3, {"SCH": 2, "AST": 2, "BRD": 2, "DNC": 2, "BLM": 2,
                                     "MNK": 4, "WAR": 4, "NIN": 3})


def aoe_table():
    """action name -> (kind, radius) from the job files. kind: self / target / line / cone."""
    out = {}
    for f in glob.glob(os.path.join(ROOT, "CombatPilot", "Jobs", "*.json")):
        d = json.load(open(f, encoding="utf-8"))
        acts = d.get("actions", [])
        acts = acts.values() if isinstance(acts, dict) else acts
        for a in acts:
            if a.get("aoe"):
                out[a["name"]] = (a["aoe"] if isinstance(a["aoe"], str) else "self", float(a.get("radius", 5)))
    return out


def load(path):
    with gzip.open(path, "rt", encoding="utf-8") as f:
        return [json.loads(l) for l in f if l.strip()]


def dist(a, b):
    return math.hypot(a[0] - b[0], a[1] - b[1])


def review(path, aoe):
    ev = load(path)
    why = raw_reason(path, ev)
    if why and "--include-excluded" not in sys.argv:
        return {"file": os.path.basename(path), "skipped": why}
    head = ev[0]
    jobs = {p["slot"]: p["job"] for p in head.get("party", [])}
    jobs["me"] = head.get("job", "?")
    names, gcd, mhp_e = {}, set(), {}
    for e in ev:
        if e["e"] == "def" and "act" in e:
            names[e["act"]] = e.get("name", str(e["act"]))
            if e.get("cdg") == 58 or e.get("cdg2") == 58:
                gcd.add(e["act"])
        elif e["e"] == "def" and "st" in e:
            names[("st", e["st"])] = e.get("name", "")
        elif e["e"] == "party":
            for p in e["party"]:
                jobs[p["slot"]] = p["job"]
        elif e["e"] == "ent":
            mhp_e[e["who"]] = e.get("mhp", 0)

    # Pulls
    pulls, cur = [], None
    for e in ev:
        if e["e"] == "combat":
            if e["on"]:
                cur = {"start": e["t"], "end": None, "maxEnemies": 0, "taken": Counter(), "healed": Counter(),
                       "overheal": Counter(), "hot": Counter(), "enemies": set(), "mhp": {}}
            elif cur:
                cur["end"] = e["t"]; pulls.append(cur); cur = None
        elif cur is None:
            continue
        elif e["e"] == "snap":
            cur["maxEnemies"] = max(cur["maxEnemies"], e.get("enemies", 0))
            cur["mhp"]["me"] = e.get("mhp", 0)
            for p in e.get("party", []):
                cur["mhp"][p["who"]] = p.get("mhp", 0)
        elif e["e"] == "act":
            for h in e["hits"]:
                for fx in h["fx"]:
                    tgt = e["who"] if fx.get("self") else h["to"]
                    if fx["k"] == "dmg" and e["who"].startswith("e") and not tgt.startswith("e"):
                        cur["taken"][tgt] += fx["v"]
                    elif fx["k"] == "dmg" and tgt.startswith("e"):
                        cur["enemies"].add(tgt)
                    elif fx["k"] == "heal" and not tgt.startswith("e"):
                        cur["healed"][tgt] += fx["v"]
                        if "hp" in h and not fx.get("self"):
                            cur["overheal"][tgt] += max(0, fx["v"] - (h["mhp"] - h["hp"]))
        elif e["e"] == "tick" and e["k"] == "hot":
            cur["hot"][e["to"]] += e["v"]
            cur["healed"][e["to"]] += e["v"]
            if "hp" in e:
                cur["overheal"][e["to"]] += max(0, e["v"] - (e["mhp"] - e["hp"]))
    if cur:
        cur["end"] = ev[-1]["t"]; pulls.append(cur)

    # Positions for AoE checks: latest snapshot at or before each action.
    snaps = [e for e in ev if e["e"] == "snap"]
    si = 0
    players = defaultdict(lambda: {"dmg": 0, "gcds": 0, "acts": Counter(), "aoe": Counter(), "heals": []})
    for e in ev:
        if e["e"] == "snap":
            continue
        while si + 1 < len(snaps) and snaps[si + 1]["t"] <= e["t"]:
            si += 1
        who = e.get("who", "")
        if e["e"] != "act" or who.startswith("e") or not who:
            continue
        p = players[who]
        name = names.get(e["act"], str(e["act"]))
        p["acts"][name] += 1
        if e["act"] in gcd:
            p["gcds"] += 1
        hit_enemies = set()
        for h in e["hits"]:
            for fx in h["fx"]:
                if fx["k"] == "dmg" and h["to"].startswith("e"):
                    p["dmg"] += fx["v"]; hit_enemies.add(h["to"])
                if fx["k"] == "heal" and not fx.get("self") and not h["to"].startswith("e") and "hp" in h:
                    p["heals"].append((name, h["to"], 100.0 * h["hp"] / max(1, h["mhp"]), max(0, fx["v"] - (h["mhp"] - h["hp"])), fx["v"]))
        # AoE choice on damage GCDs.
        if e["act"] in gcd and len(hit_enemies) and snaps:
            s = snaps[si]
            pos = None
            if who == "me":
                pos = (s.get("x"), s.get("z"))
            else:
                for q in s.get("party", []):
                    if q["who"] == who and "x" in q:
                        pos = (q["x"], q["z"])
            enemies = [(q["x"], q["z"]) for q in s.get("enemyHp", []) if "x" in q and q.get("hp", 0) > 0]
            if pos and pos[0] is not None and enemies:
                in5 = sum(1 for q in enemies if dist(pos, q) <= 5 + 1.5)  # [Assumption] ~1.5 y typical trash hitbox
                bp = BREAKPOINT[jobs.get(who, "?")]
                is_aoe = name in aoe
                if in5 >= bp and not is_aoe:
                    p["aoe"]["single target with %d+ in reach" % bp] += 1
                elif in5 < bp and is_aoe and len(hit_enemies) < bp:
                    p["aoe"]["AoE below breakpoint"] += 1
                else:
                    p["aoe"]["matched breakpoint"] += 1
            elif name in aoe:
                p["aoe"]["AoE (no positions)"] += 1
            else:
                p["aoe"]["single (no positions)"] += 1

    return {"file": os.path.basename(path), "zone": head.get("zone"), "recorder": head.get("recorder"),
            "stats": head.get("stats"), "jobs": jobs, "pulls": pulls, "players": players, "mhp_e": mhp_e}


def report(r):
    if "skipped" in r:
        return f"## {r['file']}\nSkipped: {r['skipped']} run (--include-excluded to review anyway).\n"
    jobs = r["jobs"]
    out = [f"## {r['file']}  ({r['zone']}, recorder {r['recorder']})"]
    if r.get("stats"):
        out.append("My stats: " + ", ".join(f"{k} {v}" for k, v in r["stats"].items()))
    out.append("Party: " + ", ".join(f"{s}={j}" for s, j in sorted(jobs.items())))
    out.append("\n### Pulls")
    out.append("| # | start | length | max enemies | enemies hit | DTPS tank | DTPS others (avg) | healed | overheal % | HoT % |")
    out.append("|---|---|---|---|---|---|---|---|---|---|")
    for i, p in enumerate(r["pulls"], 1):
        L = max(0.1, p["end"] - p["start"])
        tank = sum(v for k, v in p["taken"].items() if jobs.get(k) in TANKS)
        others = [v for k, v in p["taken"].items() if jobs.get(k) not in TANKS]
        healed = sum(p["healed"].values())
        oh = sum(p["overheal"].values())
        hot = sum(p["hot"].values())
        out.append(f"| {i} | {p['start']:.0f}s | {L:.0f}s | {p['maxEnemies']} | {len(p['enemies'])} | {tank / L:,.0f} | "
                   f"{(sum(others) / max(1, len(others))) / L:,.0f} | {healed:,} | {100 * oh / max(1, healed):.0f}% | {100 * hot / max(1, healed):.0f}% |")
    out.append("\n### Players")
    for who, p in sorted(r["players"].items(), key=lambda kv: -kv[1]["dmg"]):
        job = jobs.get(who, "?")
        top = ", ".join(f"{n} {c}" for n, c in p["acts"].most_common(8))
        out.append(f"- **{who} {job}**: damage {p['dmg']:,}, GCDs {p['gcds']}. Most used: {top}")
        if p["aoe"]:
            out.append("  - AoE choices (breakpoint %d): " % BREAKPOINT[job] + ", ".join(f"{k} {v}" for k, v in p["aoe"].most_common()))
        if p["heals"] and job in HEALERS:
            by = defaultdict(list)
            for name, to, hp, oh, v in p["heals"]:
                by[name].append((hp, oh, v))
            for name, xs in sorted(by.items(), key=lambda kv: -len(kv[1])):
                avg_hp = sum(x[0] for x in xs) / len(xs)
                ohp = 100 * sum(x[1] for x in xs) / max(1, sum(x[2] for x in xs))
                out.append(f"  - {name}: {len(xs)} hits, target HP {avg_hp:.0f}% on average when it landed, overheal {ohp:.0f}%")
    return "\n".join(out) + "\n"


def main():
    files = [a for a in sys.argv[1:] if not a.startswith("--") and not a.endswith(".json")]
    aoe = aoe_table()
    for f in files:
        print(report(review(f, aoe)))


if __name__ == "__main__":
    main()
