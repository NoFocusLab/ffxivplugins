"""Build Mit Planner's mechanics library from BossMod Reborn's fight modules.

Usage: python sync_mechanics.py <BossmodReborn checkout> <output json>

BossMod Reborn describes each boss ability in code: the component that handles it (RaidwideCast,
StackWithCastTargets, SingleTargetCast, ...) and a note beside its id ("raidwide", "shared
tankbuster"). This reads both and writes, per fight, ability id -> kind:

  TankBuster        hits the tank who has aggro (or is targeted)
  SharedTankBuster  both tanks share it
  Raidwide          hits everyone
  Stack             soaked together (full party, light party or pairs)
  Spread            hits each player on their own spot
  Mechanic          knockbacks, towers, gazes, tethers, baited attacks

Plain dodgeable areas are left out: they need no mitigation. So are fights Mit Planner never plans
(hunts, FATEs, quests, Masked Carnivale). It says what an ability does, not how hard it hits:
BossMod Reborn doesn't record that (sizes are in MitPlanner/Data/hitweights.json).

"duties" are the game's ContentFinderCondition rows, empty where BossMod Reborn doesn't give one
(critical engagements, retired unreal trials); ability ids are enough to match those.
"name" is its name for the ability (the game's name plus notes such as Visual or AOE).

An unchanged result leaves the file untouched. If the new result has lost more than a fifth of the
abilities, BossMod Reborn's code layout probably changed: the old file is kept and this exits with 1.
"""
import json
import re
import sys
from collections import Counter, defaultdict
from pathlib import Path

# Strongest first: when one ability is described twice, this order decides (as in MechanicTypes.Rank).
KINDS = ["SharedTankBuster", "TankBuster", "Raidwide", "Stack", "Spread", "Mechanic"]
RANK = {k: i for i, k in enumerate(KINDS)}

SKIP_GROUPS = {"Hunt", "Fate", "Quest", "MaskedCarnivale", "GoldSaucer", "CrucibleOfTheUnbroken"}

# Component name -> kind. "Buster" components also need a hint that says so (see component_kind).
MECHANIC_BASES = ("SimpleKnockback", "GenericKnockback", "CastTowers", "GenericTowers", "BaitAway", "GenericBaitAway",
                  "GenericBaitProximity", "CastGaze", "GenericGaze", "StretchTether", "InterceptTether")

NOT_A_HIT = re.compile(r"enrage|\bwipe|appl(y|ies)|\bkill|hp set|hp reduced|cleanse|harmless|rotation|slippery|dodge|"
                       r"diamondback|speed|interact|\blb3|knock the|unless", re.I)
CONDITIONAL = re.compile(r"\bif\b|\bfail|unsoaked|not killed|enrage|debuff|lb3", re.I)

DECL = re.compile(r"\bclass\s+(\w+)(?:<[^>{(]*>)?\s*")
AID = re.compile(r"(?<![\w.])AID\.(\w+)")
MEMBER = re.compile(r"^\s*(\w+)\s*=\s*(0x[0-9A-Fa-f]+|\d+)u?\s*,?[ \t]*(?://(.*))?$", re.M)


def balanced(text, start):
    """Index just past the parenthesis that closes the one at start."""
    depth = 0
    quoted = False
    i = start
    while i < len(text):
        c = text[i]
        if quoted:
            if c == "\\":
                i += 1
            elif c == '"':
                quoted = False
        elif c == '"':
            quoted = True
        elif c == "(":
            depth += 1
        elif c == ")":
            depth -= 1
            if depth == 0:
                return i + 1
        i += 1
    return len(text)


def strip_comments(text):
    """Without // and /* */ comments, leaving strings alone."""
    return re.sub(r'("(?:\\.|[^"\\\n])*")|//[^\n]*|/\*.*?\*/', lambda m: m.group(1) or "", text, flags=re.S)


def classes(code):
    """class name -> (base class, arguments passed to the base)."""
    out = {}
    for m in DECL.finditer(code):
        i = m.end()
        if i < len(code) and code[i] == "(":
            i = balanced(code, i)
        b = re.compile(r"\s*:\s*(?:Components\.)?(\w+)(?:<[^>{(]*>)?\s*").match(code, i)
        if not b:
            continue
        args = ""
        if b.end() < len(code) and code[b.end()] == "(":
            args = code[b.end():balanced(code, b.end())]
        else:   # an ordinary constructor: public X(BossModule module) : base(module, ...)
            c = re.compile(r"\b" + m.group(1) + r"\s*\(").search(code, b.end())
            stop = DECL.search(code, b.end())
            if c and (not stop or c.start() < stop.start()):
                j = balanced(code, c.end() - 1)
                base = re.compile(r"\s*:\s*base\s*(?=\()").match(code, j)
                if base:
                    args = code[base.end():balanced(code, base.end())]
        out[m.group(1)] = (b.group(1), args)
    return out


def component_kinds(base, args):
    """AID name -> kind for one component use (base must be one of BossMod Reborn's own components)."""
    names = AID.findall(args)
    if not names:
        return {}
    hint = " ".join(re.findall(r'"((?:\\.|[^"\\])*)"', args))
    damage = re.search(r"PredictedDamageType\.(\w+)", args)
    damage = damage.group(1) if damage else ""

    if base in ("CastStackSpread", "IconStackSpread"):   # (stack, spread) in that order, either may be default
        parts = [p for p in re.split(r",(?![^\[(]*[\])])", args[1:-1])]
        first = 1 if base == "CastStackSpread" else 3
        out = {}
        for part, kind in zip(parts[first:first + 2], ("Stack", "Spread")):
            for n in AID.findall(part):
                out[n] = kind
        return out

    kind = None
    if "SharedTankbuster" in base:
        kind = "SharedTankBuster"
    elif base.startswith("Raidwide"):
        if not hint or re.search(r"raid-?wide", hint, re.I) and not re.search(r"harmless|enrage|unless", hint, re.I) \
                or not NOT_A_HIT.search(hint):
            kind = "Raidwide"
    elif base.startswith("SingleTarget"):
        if not hint or re.search(r"tank ?buster", hint, re.I):
            kind = "TankBuster"
    elif base.startswith(("TankbusterTether", "TankSwap")) or damage == "Tankbuster" or re.search(r"tankbuster:\s*true", args):
        kind = "TankBuster"
    elif base.startswith(("StackWith", "LineStack", "DonutStack", "GenericBaitStack", "GenericWildCharge")) or damage == "Shared":
        kind = "Stack"
    elif base.startswith("SpreadFrom"):
        kind = "Spread"
    elif base.startswith(MECHANIC_BASES):
        kind = "Mechanic"
    return dict.fromkeys(names, kind) if kind else {}


def note_kind(note):
    """Kind from the note beside an ability id, e.g. "Boss->self, 5.0s cast, range 60 circle, raidwide"."""
    note = note.lower()
    if CONDITIONAL.search(note):
        return None
    if re.search(r"shared (tank ?buster|tb\b)", note):
        return "SharedTankBuster"
    if re.search(r"tank ?buster", note) and re.search(r"(both|two) tanks", note):
        return "SharedTankBuster"
    if re.search(r"tank ?buster", note) and not re.search(r"(follows|after|near|before) tank ?buster", note):
        return "TankBuster"
    if re.search(r"raid-?wide", note):
        return "Raidwide"
    if re.search(r"\bstacks? (x\d|on|marker)|(circle|line|man|party|pair|partner|enumeration)s? (- )?stacks?\b|, stacks?\s*(,|$)|\(stacks?\)", note):
        return "Stack"
    if re.search(r"(circle|range \d+) spreads?\b|, spreads?\s*(,|$)|\(spreads?\)|spread (on|marker|x\d)", note):
        return "Spread"
    return None


def read_modules(root):
    """namespace -> source text of its files."""
    src = defaultdict(str)
    for path in sorted((root / "BossMod" / "Modules").rglob("*.cs")):
        text = path.read_text(encoding="utf-8-sig").replace("\r\n", "\n")
        ns = re.search(r"^namespace\s+([\w.]+)", text, re.M)
        if ns:
            src[ns.group(1)] += text + "\n"
    return src


def build(root):
    src = read_modules(root)
    fights, dropped = [], []
    for ns in sorted(src):
        text = src[ns]
        enum = re.search(r"\benum AID\b[^{]*\{(.*?)^\}", text, re.S | re.M)
        if not enum:
            continue
        code = strip_comments(text)
        groups = set(re.findall(r"GroupType\.(\w+)", code))
        if groups and groups <= SKIP_GROUPS or re.search(r"\.(Quest|Hunt|FATE|MaskedCarnivale)\b", ns):
            continue

        ids, kinds = {}, {}

        def add(name, kind):
            if name in ids and kind and (name not in kinds or RANK[kind] < RANK[kinds[name]]):
                kinds[name] = kind

        one_target = set()   # aimed at a single player, whatever its component says
        for name, value, note in MEMBER.findall(enum.group(1)):
            ids[name] = int(value, 0)
            add(name, note_kind(note))
            if re.search(r"->players?,.*single-target", note):
                one_target.add(name)
        decls = classes(code)
        for base, args in decls.values():
            seen = set()
            while base in decls and base not in seen:   # our class -> their local base class -> component
                seen.add(base)
                base, more = decls[base]
                args += more
            for name, kind in component_kinds(base, args).items():
                if kind != "Raidwide" or name not in one_target:
                    add(name, kind)
                else:
                    dropped.append(f"{ns.removeprefix('BossMod.')}.{name}")
        if not kinds:
            continue

        duties = set()
        if groups == {"CFC"}:
            const = dict(re.findall(r"^\s*(\w+)\s*=\s*(\d+)", "".join(re.findall(r"\benum GroupID\b[^{]*\{(.*?)\}", code, re.S)), re.M))
            for raw, named in re.findall(r"\bGroupID\s*=\s*(?:(\d+)u?|\(uint\)GroupID\.(\w+))", code):
                if raw or named in const:
                    duties.add(int(raw or const[named]))
        by_id = {}
        for name, kind in kinds.items():
            if ids[name] not in by_id or RANK[kind] < RANK[by_id[ids[name]][1]]:
                by_id[ids[name]] = (name, kind)
        fights.append({
            "module": ns.removeprefix("BossMod."),
            "duties": sorted(duties),
            "actions": [{"id": i, "name": n, "kind": k} for i, (n, k) in sorted(by_id.items())],
        })
    if dropped:
        print(f"{len(dropped)} raid-wides left out, their notes say single-target: " + ", ".join(dropped))
    return fights


def dump(fights, license_text):
    """One ability per line, so a weekly refresh shows exactly what changed."""
    out = ['{', ' "source": "BossMod Reborn fight modules, https://github.com/FFXIV-CombatReborn/BossmodReborn",',
           f' "license": {json.dumps(license_text)},', ' "fights": [']
    for n, f in enumerate(fights):
        out.append(f'  {{"module": {json.dumps(f["module"])}, "duties": {json.dumps(f["duties"])}, "actions": [')
        out.append(",\n".join("   " + json.dumps(a) for a in f["actions"]))
        out.append("  ]}" + ("," if n < len(fights) - 1 else ""))
    return "\n".join(out + [" ]", "}"]) + "\n"


def main():
    root, out = Path(sys.argv[1]), Path(sys.argv[2])
    fights = build(root)
    count = sum(len(f["actions"]) for f in fights)
    text = dump(fights, (root / "LICENSE").read_text(encoding="utf-8"))
    kinds = Counter(a["kind"] for f in fights for a in f["actions"])
    summary = f"{count} abilities in {len(fights)} fights (" + ", ".join(f"{kinds[k]} {k}" for k in KINDS) + ")"
    if not count:
        sys.exit("No abilities found; BossMod Reborn's code layout probably changed.")
    if out.exists():
        old = out.read_text(encoding="utf-8")
        if old == text:
            print(f"{summary}: unchanged")
            return
        before = sum(len(f["actions"]) for f in json.loads(old)["fights"])
        if count < before * 0.8:
            sys.exit(f"Only {count} abilities, {before} before: BossMod Reborn's code layout probably changed. Kept the old file.")
    out.parent.mkdir(parents=True, exist_ok=True)
    out.write_text(text, encoding="utf-8", newline="\n")
    print(f"{summary} -> {out} ({out.stat().st_size / 1024:.0f} KB)")


if __name__ == "__main__":
    main()
