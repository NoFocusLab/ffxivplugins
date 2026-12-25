"""Roll back one merged pull request on main (used by .github/workflows/rollback.yml).

Usage: python rollback.py <pr-number> [<plugin>] [--dry-run]

What it does, in the checked-out main branch (needs full history and `gh` with a token):
  1. Finds the PR's merge commit on main (auto-merge squashes, so it is one commit).
  2. Picks the files to undo: everything the PR changed, or only the files under <plugin>/ when a
     plugin is named.
  3. Refuses, changing nothing, if any later commit on main touched one of those files. It lists the
     commits instead of guessing how to combine them.
  4. Undoes the PR's change to those files (new files removed, deleted files restored).
  5. For every plugin whose code that changes (its own folder, or a file its .csproj links from
     elsewhere, like Shared/), sets <Version> to the next number above the released one. Dalamud
     never offers a lower version, so a rollback is the old code under a newer version number.
  6. Commits (unless --dry-run). The workflow builds, pushes and starts Export.

Writes a summary to $GITHUB_STEP_SUMMARY when set. Exits non-zero, with the reason, on any refusal.
"""
import json
import os
import re
import subprocess
import sys
import urllib.request
from pathlib import Path

PUBLIC_REPO_JSON = "https://raw.githubusercontent.com/NoFocusLab/ffxivplugins/main/repo.json"
VERSION_RE = re.compile(r"<Version>(\d+)\.(\d+)\.(\d+)\.(\d+)</Version>")
INCLUDE_RE = re.compile(r'Include="\.\.[\\/]([^"]+)"')

summary_lines: list[str] = []


def say(line: str = "") -> None:
    print(line)
    summary_lines.append(line)


def write_summary() -> None:
    path = os.environ.get("GITHUB_STEP_SUMMARY")
    if path:
        with open(path, "a", encoding="utf-8") as f:
            f.write("\n".join(summary_lines) + "\n")


def refuse(reason: str) -> None:
    say(f"**Refused:** {reason}")
    say("Nothing was changed on main.")
    write_summary()
    sys.exit(1)


def run(*args: str, check: bool = True, input: str | None = None) -> str:
    r = subprocess.run(args, capture_output=True, text=True, input=input)
    if check and r.returncode != 0:
        raise SystemExit(f"{' '.join(args)} failed ({r.returncode}):\n{r.stderr.strip()}")
    return r.stdout


def git(*args: str, check: bool = True) -> str:
    return run("git", *args, check=check)


def version_of(text: str) -> tuple[int, ...] | None:
    m = VERSION_RE.search(text)
    return tuple(int(x) for x in m.groups()) if m else None


def fmt(v: tuple[int, ...]) -> str:
    return ".".join(str(x) for x in v)


def plugins_at(rev: str) -> dict[str, str]:
    """Plugin folder -> .csproj text, for every <Dir>/<Dir>.csproj with a <Version> at rev."""
    out = {}
    for path in git("ls-tree", "-r", "--name-only", rev).splitlines():
        parts = path.split("/")
        if len(parts) == 2 and parts[1] == f"{parts[0]}.csproj":
            text = git("show", f"{rev}:{path}")
            if version_of(text):
                out[parts[0]] = text
    return out


def affected_plugins(paths: list[str], projects: dict[str, str]) -> set[str]:
    """Plugins whose build output changes when any of paths change."""
    hit = set()
    for plugin, text in projects.items():
        includes = [m.replace("\\", "/") for m in INCLUDE_RE.findall(text)]
        for p in paths:
            if p.startswith(f"{plugin}/"):
                hit.add(plugin)
                break
            for inc in includes:
                if inc.startswith(f"{plugin}/"):
                    continue
                prefix = inc.split("*", 1)[0] if "*" in inc else None
                if (prefix is not None and p.startswith(prefix)) or p == inc:
                    hit.add(plugin)
                    break
            if plugin in hit:
                break
    return hit


def released_versions() -> dict[str, tuple[int, ...]]:
    try:
        with urllib.request.urlopen(PUBLIC_REPO_JSON, timeout=30) as r:
            entries = json.loads(r.read().decode("utf-8-sig"))
    except Exception as e:  # noqa: BLE001 - fall back to the versions on main
        say(f"(Couldn't read the public repo.json: {e}. Using the versions on main.)")
        return {}
    out = {}
    for e in entries:
        v = tuple(int(x) for x in str(e.get("AssemblyVersion", "")).split(".") if x.isdigit())
        if len(v) == 4:
            out[e.get("InternalName", "")] = v
    return out


def main() -> None:
    args = [a for a in sys.argv[1:] if a != "--dry-run"]
    dry_run = "--dry-run" in sys.argv[1:]
    if not args or not args[0].strip().lstrip("#").isdigit():
        refuse("give the pull request number, e.g. 271.")
    pr = int(args[0].strip().lstrip("#"))
    plugin = args[1].strip() if len(args) > 1 and args[1].strip() else None
    repo = os.environ.get("GITHUB_REPOSITORY") or run(
        "gh", "repo", "view", "--json", "nameWithOwner", "--jq", ".nameWithOwner").strip()

    say(f"## Rollback of PR #{pr}" + (f" ({plugin} only)" if plugin else "") + (" - dry run" if dry_run else ""))

    info = json.loads(run("gh", "api", f"repos/{repo}/pulls/{pr}"))
    if not info.get("merged"):
        refuse(f"PR #{pr} was never merged.")
    if info.get("base", {}).get("ref") != "main":
        refuse(f"PR #{pr} was merged into {info['base']['ref']}, not main.")
    sha = info["merge_commit_sha"]
    if subprocess.run(["git", "merge-base", "--is-ancestor", sha, "HEAD"]).returncode != 0:
        refuse(f"PR #{pr}'s merge commit {sha[:7]} is not on main.")
    parents = git("rev-list", "--parents", "-n", "1", sha).split()[1:]
    if len(parents) != 1:
        refuse(f"PR #{pr}'s merge commit {sha[:7]} has {len(parents)} parents; only squash merges are handled.")
    parent = parents[0]

    changed = git("diff", "--no-renames", "--name-only", parent, sha).splitlines()
    if not changed:
        refuse(f"PR #{pr} changed no files.")
    head_projects = plugins_at("HEAD")
    if plugin:
        if plugin not in head_projects and plugin not in plugins_at(parent):
            refuse(f"'{plugin}' is not a plugin folder in this repo.")
        paths = [p for p in changed if p.startswith(f"{plugin}/")]
        if not paths:
            refuse(f"PR #{pr} didn't change anything under {plugin}/.")
        left = [p for p in changed if p not in paths]
        if left:
            say(f"Left as they are (outside {plugin}/): " + ", ".join(left))
    else:
        paths = changed

    later = git("log", "--format=%h %s", f"{sha}..HEAD", "--", *paths).strip()
    if later:
        lines = "\n".join(f"- {line}" for line in later.splitlines())
        refuse(f"later commits on main touched the same files, so undoing PR #{pr} on its own could break them:\n{lines}\n"
               "Roll those back first (newest first), or fix it by hand.")

    patch = run("git", "diff", "--binary", "--no-renames", sha, parent, "--", *paths)
    if not patch.strip():
        refuse("there is nothing to undo (the files already match the snapshot before the PR).")
    run("git", "apply", "--index", "--whitespace=nowarn", input=patch)

    before_projects = head_projects            # main before this rollback (what players have)
    after_projects = plugins_at_index()
    hit = affected_plugins(paths, {**before_projects, **after_projects})
    released = released_versions()
    bumped = []
    for name in sorted(hit):
        if name not in after_projects:
            say(f"- {name}: the PR added this plugin; the rollback removes its code. "
                "Its last release stays listed in repo.json until removed by hand.")
            continue
        current = version_of(before_projects.get(name, "")) or version_of(after_projects[name])
        base = max(v for v in (current, released.get(name)) if v)
        new = base[:3] + (base[3] + 1,)
        csproj = Path(name) / f"{name}.csproj"
        text = csproj.read_text(encoding="utf-8")
        old = version_of(text)
        csproj.write_text(VERSION_RE.sub(f"<Version>{fmt(new)}</Version>", text, count=1), encoding="utf-8")
        git("add", str(csproj))
        bumped.append(f"{name} {fmt(new)}")
        say(f"- {name}: code back to before PR #{pr} (was version {fmt(old)} in that code); "
            f"released {fmt(released[name]) if name in released else 'unknown'}, on main {fmt(current)} -> new version {fmt(new)}")
    if not hit:
        say("- No plugin's code changes (docs/tools only), so no version bump.")

    say("")
    say("Files undone:")
    for line in git("diff", "--cached", "--stat").splitlines():
        say(f"    {line}")

    snapshot = f"snapshot/pr-{pr}"
    has_snapshot = git("rev-parse", "-q", "--verify", f"refs/tags/{snapshot}", check=False).strip() != ""
    subject = f"Rollback of PR #{pr}" + (f" ({plugin})" if plugin else "") + (": " + ", ".join(bumped) if bumped else "")
    body = f"Undoes {sha[:7]}" + (f" (snapshot tag {snapshot})" if has_snapshot else "") + "."
    if dry_run:
        say("")
        say(f"Dry run: would commit \"{subject}\". Nothing committed.")
        git("reset", "-q", "--hard", "HEAD")
    else:
        git("commit", "-q", "-m", subject, "-m", body)
        say("")
        say(f"Committed: {subject}")
    write_summary()


def plugins_at_index() -> dict[str, str]:
    out = {}
    for path in git("ls-files").splitlines():
        parts = path.split("/")
        if len(parts) == 2 and parts[1] == f"{parts[0]}.csproj":
            text = Path(path).read_text(encoding="utf-8")
            if version_of(text):
                out[parts[0]] = text
    return out


if __name__ == "__main__":
    main()
