"""Table of the heals and shields top healers press on each big hit, from the FFLogs pull in the private
logs repo (fflogs/healers/<zone>/logs, plus analysis.json). Healer mit plans are built from it.

Usage: python tools/build_healer_presses.py <ffxiv-combat-logs checkout> MitPlanner/Data/healerpresses.json [report.md]

A big hit is a timeline line in MitPlanner/Data/hitweights.json that is a tank buster, or lands on four
or more players for at least a quarter of their HP. Hits within MERGE seconds are one "moment".
Each cast counts once:
  set-up abilities (mitigation, shields, regens, buffs): 'before' the next moment within BEFORE seconds,
    otherwise 'after' the last one within AFTER seconds;
  direct heals: 'after' the last moment within AFTER seconds, otherwise 'before' the next within PRECAST.
'share' is the part of the logs that saw the hit where the healer pressed it, 'at' the median seconds
from the first hit. Built only from public top kills; no player names are read into the output.
Never build it from your own recorder logs.
"""
import collections, glob, gzip, json, statistics, sys
from pathlib import Path

from build_hit_weights import ROOT, default_zones, keys_for, where

BIG, MERGE, BEFORE, AFTER, PRECAST = 0.25, 5.0, 15.0, 8.0, 4.0
LIST_SHARE = 0.25  # presses fewer logs than this are left out
JOBS = {"WhiteMage": "WHM", "Scholar": "SCH", "Astrologian": "AST", "Sage": "SGE"}

DIRECT = {
    "Cure", "Cure II", "Cure III", "Medica", "Medica III", "Afflatus Solace", "Afflatus Rapture",
    "Tetragrammaton", "Benediction", "Assize", "Lustrate", "Indomitability", "Essential Dignity",
    "Helios", "Celestial Opposition", "Lady of Crowns", "Microcosmos", "Stellar Detonation",
    "Physick", "Diagnosis", "Prognosis", "Druochole", "Ixochole", "Pepsis", "Pneuma", "Benefic", "Benefic II",
}
SETUP = {
    "Regen", "Medica II", "Divine Benison", "Aquaveil", "Asylum", "Plenary Indulgence", "Temperance",
    "Divine Caress", "Liturgy of the Bell",
    "Adloquium", "Succor", "Concitation", "Manifestation", "Accession", "Sacred Soil", "Excogitation",
    "Whispering Dawn", "Fey Illumination", "Fey Blessing", "Consolation", "Summon Seraph", "Seraphism",
    "Recitation", "Emergency Tactics", "Deployment Tactics", "Dissipation", "Protraction", "Expedient", "Aetherpact",
    "Aspected Benefic", "Aspected Helios", "Helios Conjunction", "Celestial Intersection", "Collective Unconscious",
    "Earthly Star", "Horoscope", "Neutral Sect", "Sun Sign", "Exaltation", "Macrocosmos", "Synastry",
    "The Bole", "The Spire", "The Ewer", "The Arrow",
    "Eukrasian Diagnosis", "Eukrasian Prognosis", "Eukrasian Prognosis II", "Kerachole", "Taurochole",
    "Physis II", "Holos", "Haima", "Panhaima", "Zoe", "Krasis", "Soteria", "Philosophia",
}
# Heals that cost a GCD and MP (or an Addersgall-free cast time): plans may press these only when healing Live.
GCD = {"Cure", "Cure II", "Cure III", "Medica", "Medica II", "Medica III", "Regen", "Physick", "Adloquium",
       "Succor", "Concitation", "Manifestation", "Accession", "Benefic", "Benefic II", "Helios",
       "Aspected Benefic", "Aspected Helios", "Helios Conjunction", "Diagnosis", "Prognosis",
       "Eukrasian Diagnosis", "Eukrasian Prognosis", "Eukrasian Prognosis II"}
MIN_LOGS = 3       # a job with fewer kills of a hit says too little about it
# Most extreme content first: savage from the last floor down, then extremes newest first (the ones not listed: by territory).
ORDER = ["1327", "1325", "1323", "1321", "1362", "1306", "1308", "1296", "1271"]


def hit_times(d):
    """(ability id, occurrence) -> seconds into the fight, clustered as fflogs/analyze.py does."""
    players = {a["id"] for a in d["actors"]}
    hits = sorted((e for e in d["damageTaken"] if e["type"] == "damage" and e["targetID"] in players
                   and e["sourceID"] not in players and e.get("targetResources")), key=lambda e: e["timestamp"])
    last, count, out = {}, collections.Counter(), {}
    for e in hits:
        a, t = e["abilityGameID"], e["timestamp"]
        if a not in last or t - last[a] >= 1500:
            last[a] = t
            count[a] += 1
            out[(a, count[a])] = (t - d["fight"]["startTime"]) / 1000
    return out


def assign(cast_t, ability, moments):
    """moments: [(start, end, index)] in time order. Returns (index, 'before'|'after', offset) or None."""
    upcoming = next((m for m in moments if m[0] >= cast_t), None)
    past = next((m for m in reversed(moments) if m[0] < cast_t), None)

    def before(limit):
        if upcoming and upcoming[0] - cast_t <= limit:
            return upcoming[2], "before", cast_t - upcoming[0]

    def after():
        if past and cast_t - past[1] <= AFTER:
            return past[2], "after", cast_t - past[0]

    return (after() or before(PRECAST)) if ability in DIRECT else (before(BEFORE) or after())


def main():
    logs_repo, out = Path(sys.argv[1]), Path(sys.argv[2])
    healers = logs_repo / "fflogs" / "healers"
    weights = json.loads((ROOT / "MitPlanner" / "Data" / "hitweights.json").read_text(encoding="utf-8"))["fights"]

    fights = {}  # territory -> {"logs": {job: [(seen keys, casts)]}, "times": {key: [t]}}
    for zone in default_zones(healers):
        analysis = json.loads((healers / zone / "analysis.json").read_text(encoding="utf-8"))["encounters"]
        for enc, info in analysis.items():
            w = where(zone, enc, info.get("name"))
            if not w:
                continue
            territory, path = str(w[0]), w[1]
            keys = keys_for(path)
            line_of = {}  # (ability id, occurrence) -> timeline key
            for r in info.get("mechanics", []):
                tl = r.get("timeline")
                key = tl and keys.get((round(tl["t"], 1), tl["label"]))
                if key and key in weights[territory]["hits"]:
                    line_of[(int(r["id"], 16), r["occ"])] = key
            f = fights.setdefault(territory, {"parts": {}})
            # Lindwurm has two encounters on one territory and timeline; keep their logs apart.
            part = f["parts"].setdefault(enc, {"name": info["name"], "logs": collections.defaultdict(list),
                                               "times": collections.defaultdict(list)})
            for file in sorted(glob.glob(str(healers / zone / "logs" / f"{enc}_*.json.gz"))):
                d = json.load(gzip.open(file))
                if "casts" not in d or "damageTaken" not in d:
                    continue
                names = {e["guid"]: e["name"] for tb in ("casts", "heal") for e in d["tables"][tb]["data"]["entries"]}
                seen = {}
                for hit, t in hit_times(d).items():
                    k = line_of.get(hit)
                    if k and (k not in seen or t < seen[k]):
                        seen[k] = t
                casts = [((e["timestamp"] - d["fight"]["startTime"]) / 1000, names.get(e["abilityGameID"]))
                         for e in d["casts"] if e["type"] == "cast" and e["sourceID"] == d["player"]["id"]]
                part["logs"][JOBS[d["player"]["subType"]]].append((seen, casts))
                for k, t in seen.items():
                    part["times"][k].append(t)

    result = {"source": "FFLogs top public kills (savage and extreme): what the healer pressed around each big hit",
              "fights": {}}
    unknown = collections.Counter()
    for territory in ORDER + sorted(set(fights) - set(ORDER), key=int, reverse=True):
        hits = weights[territory]["hits"]
        moments_out = []
        for enc, part in sorted(fights[territory]["parts"].items()):
            big = sorted((statistics.median(ts), k) for k, ts in part["times"].items()
                         if hits[k]["tankOnly"] or (hits[k]["targets"] >= 4 and hits[k]["raw"] >= BIG))
            groups = []
            for t, k in big:
                if groups and t - groups[-1][-1][0] <= MERGE:
                    groups[-1].append((t, k))
                else:
                    groups.append([(t, k)])
            presses = [collections.defaultdict(list) for _ in groups]  # (job, when, ability) -> [(log, offset)]
            saw = [collections.Counter() for _ in groups]
            for job, logs in part["logs"].items():
                for n, (seen, casts) in enumerate(logs):
                    moments = []
                    for i, g in enumerate(groups):
                        ts = [seen[k] for _, k in g if k in seen]
                        if ts:
                            saw[i][job] += 1
                            moments.append((min(ts), max(ts), i))
                    moments.sort()
                    for t, ability in casts:
                        if ability not in DIRECT and ability not in SETUP:
                            unknown[ability] += 1
                            continue
                        a = assign(t, ability, moments)
                        if a:
                            presses[a[0]][(job, a[1], ability)].append((n, a[2]))
            for i, g in enumerate(groups):
                main_hit = max((hits[k] for _, k in g), key=lambda h: h["raw"])
                jobs = {}
                for job in JOBS.values():
                    if saw[i][job] < MIN_LOGS:
                        continue
                    rows = []
                    for (j, when, ability), v in presses[i].items():
                        share = len({n for n, _ in v}) / saw[i][job]
                        if j == job and share >= LIST_SHARE:
                            row = {"ability": ability, "when": when, "share": round(share, 2),
                                   "at": round(statistics.median(o for _, o in v), 1)}
                            if ability in GCD:
                                row["gcd"] = True
                            rows.append(row)
                    rows.sort(key=lambda r: (r["when"] != "before", -r["share"], r["at"]))
                    jobs[job] = {"logs": saw[i][job], "press": rows}
                moments_out.append({"phase": part["name"], "key": g[0][1], "also": [k for _, k in g[1:]],
                                    "time": round(g[0][0]), "tankBuster": all(hits[k]["tankOnly"] for _, k in g),
                                    "raw": main_hit["raw"], "jobs": jobs})
        result["fights"][territory] = {"name": weights[territory]["name"], "moments": moments_out}

    out.write_text(json.dumps(result, indent=1, ensure_ascii=False) + "\n", encoding="utf-8")
    if len(sys.argv) > 3:
        Path(sys.argv[3]).write_text(report(result), encoding="utf-8")
    print(f"{sum(len(f['moments']) for f in result['fights'].values())} big hits in {len(result['fights'])} fights -> {out}")
    print("casts not counted:", ", ".join(f"{a} {n}" for a, n in unknown.most_common()))


def report(result):
    lines = ["# What top healers press on each big hit", "",
             "Share of top kills where the healer pressed it. Before = set up ahead of the hit; after = healed it up.",
             "`*` = costs a GCD. Only presses seen in at least half of the kills are listed here;",
             "MitPlanner/Data/healerpresses.json has everything down to a quarter, with timing.", ""]
    for f in result["fights"].values():
        for phase in dict.fromkeys(m["phase"] for m in f["moments"]):
            lines += [f"## {phase}", ""]
            for job in JOBS.values():
                lines += [f"### {phase}: {job}", "", "| Time | Hit | Size | Before | After |", "|---|---|---|---|---|"]
                for m in f["moments"]:
                    if m["phase"] != phase or job not in m["jobs"]:
                        continue
                    cell = {w: ", ".join(f"{r['ability']}{'*' if r.get('gcd') else ''} {r['share']:.0%}"
                                         for r in m["jobs"][job]["press"] if r["when"] == w and r["share"] >= 0.5)
                            for w in ("before", "after")}
                    name = m["key"].split("#")[0] + (f" (+{len(m['also'])})" if m["also"] else "")
                    kind = "buster" if m["tankBuster"] else "party"
                    lines.append(f"| {m['time'] // 60}:{m['time'] % 60:02d} | {name} | {kind} {m['raw']:.0%} | "
                                 f"{cell['before']} | {cell['after']} |")
                lines.append("")
    return "\n".join(lines)


if __name__ == "__main__":
    main()
