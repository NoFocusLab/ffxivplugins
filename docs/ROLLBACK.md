# Snapshots and rollback

Pull requests merge on their own once **Build** passes (see the workshop notes), and are released to
players right after. That keeps things fast, and testing happens after the merge. This page is the
safety net for when a merged change turns out bad in game.

## Snapshots
Before **Auto-merge** merges a pull request from a `duet/*` branch, it tags `main` as it is at that
moment: `snapshot/pr-<number>`. The tag's message lists the plugins the PR changes, with their
version on main and in the PR. If the tag can't be made, the PR isn't merged.

Find them under **Code > Tags** (or `git tag -l 'snapshot/*'`).

## Roll back a pull request
The **Rollback** workflow undoes one merged PR and ships the old code:

1. It reverts the PR's merge commit on `main`. Name a plugin to undo only that plugin's part of the PR.
2. It refuses, changing nothing, if a later commit on `main` touched any of the same files. The run's
   summary lists those commits. Roll them back first (newest first), or fix by hand.
3. Each affected plugin gets the **next version above the released one** (e.g. released 0.17.26.0 ->
   0.17.26.1). Dalamud never offers a lower version, so a rollback is the old code under a newer
   version number. A plugin counts as affected when its folder changes or a file its `.csproj` links
   from elsewhere changes (e.g. `Shared/`).
4. It builds every plugin and pushes only if the build passes. Then it starts **Export**; the public
   repo builds, releases the new versions and updates `repo.json`. Dalamud offers the update as usual.

**Dry run** shows what would change (files and versions) without committing anything. Use it when unsure.

### From the GitHub mobile app
1. Open the workshop repository, scroll to **Actions**, tap **Rollback**.
2. Tap **Run workflow**.
3. **Pull request number**: the PR to undo (e.g. `271`). Its number is in **Pull requests > Closed**,
   or in the snapshot tag's name.
4. **Only this plugin's part**: leave empty for the whole PR, or type the plugin's folder name
   exactly (e.g. `CombatPilot`).
5. Leave **Dry run** off to really roll back (turn it on to preview). Tap **Run workflow**.
6. Wait for the run to go green (a few minutes), then open it: the summary lists the files undone
   and the new versions. In game, Dalamud offers the update a few minutes later.

If the app shows no **Run workflow** button, open the repository's **Actions** tab in the phone's
browser instead (github.com, signed in): **Rollback > Run workflow** has the same fields.

### If it refuses
- *"later commits on main touched the same files"*: roll back the listed PRs first, newest first,
  or ask for a hand fix.
- *"was never merged"* / *"not a plugin folder"*: check the number or the folder name.
- Build failed: nothing was pushed. The old code no longer compiles against current Dalamud; fix by hand.
- Push rejected: `main` moved while it ran. Run it again.
- A PR that changed `.github/workflows/` can't be rolled back by the workflow (its token can't edit
  workflows); revert that one by hand.
