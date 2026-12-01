"""Live vs simulator, in the simulator's own unit (potency per second).

Usage: python3 tools/live_vs_sim.py LOG.jsonl.gz [...]   (striking-dummy runs, your own actions)

For each file: damage per potency is calibrated from your plain hits (no crit, no direct hit) of
actions with a fixed potency in CombatPilot/Jobs/<JOB>.json (median, so buffs and positionals
mostly wash out [Estimate]). Total damage / that = live potency per second, which can be compared
with the simulator's "potency/s" for the same job without going through EchoSim.

Caveats: DoT ticks count from recorder 0.4.6 files, pets/summons from 0.4.8 ("me.<id>");
auto-attacks are left out on both sides; crits/direct hits raise live damage, so live potency/s
here includes your crit/DH luck (the simulator's doesn't) - compare like with like using the
"plain" column, which scales only non-crit non-DH damage.
"""
import gzip, json, sys, os, glob, statistics
from collections import Counter

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


def job_file(job):
    p = os.path.join(ROOT, "CombatPilot", "Jobs", f"{job}.json")
    return json.load(open(p, encoding="utf-8")) if os.path.exists(p) else {}


def damage_mults(job):
    """status name -> damage multiplier, from the job file (self buffs and own debuffs on the target)."""
    return {n: s["damageMult"] for n, s in job_file(job).get("statuses", {}).items() if s.get("damageMult")}


def potencies(job):
    d = job_file(job)
    if not d:
        return {}
    acts = d.get("actions", [])
    acts = acts.values() if isinstance(acts, dict) else acts
    out = {}
    for a in acts:
        # Only simple, fixed-potency single hits: no combo/positional/stack-scaled variants.
        if a.get("potency") and not any(k in a for k in ("comboPotency", "positionalBonus", "potencyPerStack", "boosts", "dot", "falloff", "critDh", "crit")):
            out[a["name"]] = a["potency"]
    return out


def analyse(path):
    ev = [json.loads(l) for l in gzip.open(path, "rt", encoding="utf-8") if l.strip()]
    job = ev[0].get("job", "?")
    pots = potencies(job)
    names = {e["act"]: e.get("name") for e in ev if e["e"] == "def" and "act" in e}
    stnames = {e["st"]: e.get("name") for e in ev if e["e"] == "def" and "st" in e}
    mults = damage_mults(job)
    active = {}  # who -> set of status names with a damage multiplier

    ratios, allr, total, plain_total, ticks = [], [], 0, 0, 0
    first = last = None
    for e in ev:
        if e["e"] == "st":
            n = stnames.get(e["id"])
            if n in mults and (e["who"] == "me" or e.get("src") == "me" or e["who"].startswith("e")):
                (active.setdefault(e["who"], set()).add if e["op"] == "+" else active.setdefault(e["who"], set()).discard)(n)
            continue
        if e["e"] == "tick" and e.get("k") == "dot" and e.get("src") == "me":
            total += e["v"]; ticks += e["v"]
        if e["e"] != "act" or not (e["who"] == "me" or e["who"].startswith("me.")):
            continue
        pet = e["who"] != "me"
        n = names.get(e["act"])
        if n == "attack":
            continue
        for h in e["hits"]:
            if not h["to"].startswith("e"):
                continue
            for fx in h["fx"]:
                if fx["k"] != "dmg" or fx.get("self"):
                    continue
                total += fx["v"]
                first = e["t"] if first is None else first
                last = e["t"]
                if "f" not in fx:
                    plain_total += fx["v"]
                if not pet and n in pots and len(e["hits"]) == 1:
                    m = 1.0
                    for st in active.get("me", set()) | active.get(h["to"], set()):
                        m *= mults[st]
                    r = fx["v"] / (pots[n] * m)
                    (ratios if "f" not in fx else []).append(r)
                    allr.append(r)
    if len(ratios) < 10 or first is None:
        return job, None
    k = statistics.median(ratios)
    # Crit/DH luck: mean of all calibrated hits vs mean of the plain ones.
    luck = statistics.mean(allr) / statistics.mean(ratios)
    span = max(1, last - first)
    return job, {"span": span, "dmgPerPotency": k, "potencyPerSec": total / k / span, "luck": luck,
                 "evPotencyPerSec": total / k / luck / span, "samples": len(ratios), "dotTicks": ticks > 0}


if __name__ == "__main__":
    for f in sys.argv[1:]:
        job, r = analyse(f)
        if not r:
            print(f"{os.path.basename(f)} {job}: not enough plain hits to calibrate"); continue
        print(f"{os.path.basename(f)[:17]} {job}: {r['span']:.0f}s, {r['dmgPerPotency']:.1f} dmg/potency "
              f"({r['samples']} hits), crit/DH x{r['luck']:.2f}, live {r['evPotencyPerSec']:.0f} potency/s without crit/DH (autos excluded"
              f"{', DoT ticks' if r['dotTicks'] else ', no DoT ticks in this file'})")
