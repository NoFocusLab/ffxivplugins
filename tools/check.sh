#!/usr/bin/env bash
# Builds and tests everything a change can affect, on this machine, so GitHub only has to run once.
#   bash tools/check.sh             what differs from origin/main (committed or not)
#   bash tools/check.sh --all       everything
#   bash tools/check.sh --no-sweep  skip the Combat Pilot level sweep (change cannot move damage)
# Linux, or Windows with Git Bash. Needs the .NET 10 SDK. Full output: the log named at the end.
set -uo pipefail
cd "$(dirname "$0")/.."
all=false; sweep=1
for a in "$@"; do
  case "$a" in
    --all) all=true ;;
    --no-sweep) sweep=0 ;;
    *) echo "unknown option $a"; exit 2 ;;
  esac
done
log="${TMPDIR:-/tmp}/plugin-check.log"; : > "$log"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
command -v dotnet >/dev/null || { echo "dotnet (.NET 10 SDK) is not installed"; exit 2; }

git fetch -q origin main || echo "Could not fetch origin/main; comparing with the last copy."
files=$( { git diff --name-only "$(git merge-base origin/main HEAD)"; git ls-files --others --exclude-standard; } | sort -u )
touched() { $all || grep -qE "$1" <<<"$files"; }

failed=()
step() {  # step <name> <command...>
  local name=$1 start=$SECONDS from; shift
  from=$(($(wc -l < "$log") + 1))
  echo "== $name" >> "$log"
  if "$@" >> "$log" 2>&1; then echo "PASS  $name ($((SECONDS - start)) s)"
  else
    failed+=("$name"); echo "FAIL  $name ($((SECONDS - start)) s)"
    tail -n +"$from" "$log" | grep -iE '(error|fail)' | sort -u | head -20
  fi
}

# The same name search GitHub runs, read from the workflow so the words are kept in one place.
if [ -f .github/workflows/check.yml ]; then
  names=$(awk '/- name: No personal names/{f=1} f && /run: \|/{r=1; next} r && /- name:/{exit} r' .github/workflows/check.yml | sed 's/^          //')
  step "No personal names" env OWNER="$(git remote get-url origin | sed -E 's#\.git$##; s#.*[:/]([^/]+)/[^/]+$#\1#')" TITLE= bash -c "$names"
fi

if $all || grep -qvE '(\.md$|^docs/)' <<<"$files"; then
  args=(build ffxiv-plugins.slnx -c Release)
  # Windows finds Dalamud in XIVLauncher by itself. Elsewhere, fetch the official dev files once a day.
  if [[ "${OSTYPE:-}" != msys* && "${OSTYPE:-}" != cygwin* ]]; then
    export DALAMUD_HOME="${DALAMUD_HOME:-$HOME/.dalamud-dev}"
    if [ -z "$(find "$DALAMUD_HOME/Dalamud.dll" -mtime -1 2>/dev/null)" ]; then
      mkdir -p "$DALAMUD_HOME"; zip=$(mktemp)
      curl -sSfL -o "$zip" https://raw.githubusercontent.com/goatcorp/dalamud-distrib/main/latest.zip &&
        unzip -q -o "$zip" -d "$DALAMUD_HOME" && touch "$DALAMUD_HOME/Dalamud.dll"
      rm -f "$zip"
    fi
    args+=("-p:DalamudLibPath=$DALAMUD_HOME/")
  fi
  step "Compile all plugins" dotnet "${args[@]}"
  git ls-files --others --exclude-standard -- '*packages.lock.json' | xargs -r rm -f
fi

touched '^MaterialStash(\.Check)?/' &&
  step "Material Stash relic check" dotnet run --project MaterialStash.Check -c Release

touched '^(MitPlanner/|MitPlanner\.Check/|tools/build_mit)' &&
  step "Mit Planner plan check" dotnet run --project MitPlanner.Check -c Release -- check --all

linked=$(sed -nE 's#.*Include="\.\./([^"]+)".*#\1#p' CombatPilot.Sim/CombatPilot.Sim.csproj)
if touched '^(CombatPilot|CombatPilot\.Sim)/|^MitPlanner/(Data|Timelines)/' || grep -qxF -f <(echo "${linked:-none}") <<<"$files"; then
  step "Combat Pilot check (level sweep: $sweep)" env SIM_LEVELS=$sweep dotnet run --project CombatPilot.Sim -c Release -- check
fi

echo "Full log: $log"
if [ ${#failed[@]} -gt 0 ]; then echo "FAILED: ${failed[*]}"; exit 1; fi
echo "All checks passed at $(git rev-parse --short HEAD)$([ -n "$(git status --porcelain)" ] && echo ' with uncommitted changes')."
