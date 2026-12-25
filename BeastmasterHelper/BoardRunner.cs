using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Memory;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace BeastmasterHelper;

/// <summary>
/// Runs a Crucible of the Unbroken board from Lauda to the result screen. Built from a recorded clear of
/// the First Board (2026-12-10, Exemplary): the window clicks (callback values) and where each space is.
///
/// - Lauda: XBMStageList [2, 1] then [1, 1] (pick the board, open it), XBMStageDetailList [8] (Challenge This
///   Board, with the saved team of 10), Duty Ready: ContentsFinderConfirm [8] (Commence).
/// - The board is walked on; each space starts its event when you step on it (the game puts a marker,
///   EventObj 2015483, on the space you're on). The route is the recorded one, one point per space.
/// - Enemy / elite / boss space: XBMStageDetailList (enemy panel) + XBMPetParty (team): XBMPetParty [1, row]
///   toggles a beast (a fresh selection each battle), three of them, then XBMStageDetailList [8] (Commence
///   Battle). Beasts are read off the window's text (HP, STR, INT per row) and picked by the stat the enemies
///   resist less (their Phys./Mag. Resistance stars), times HP left; KO'd and nearly-KO'd beasts are skipped.
/// - Loot after a win: XBMContentsBooty [1] (Take All) + Yes. Treasure: XBMContentsTreasure [2, card] + Yes,
///   the card that does most for staying alive. Campsite: XBMPetParty [1, row] for the two beasts missing the
///   most HP, [3] (Rest) + Yes. Shop: left for now, XBMContentsItemShop [0] + Yes.
/// - "Skip cutscene?" (SelectString): [0]. Results: XBMResult [0] (Continue), then [-1] (Leave).
/// The fights themselves are Combat Pilot's and the Crucible helper's (Crucible.cs).
/// </summary>
public sealed unsafe class BoardRunner : IDisposable
{
    /// <summary>A board's spaces in the order walked (world X, Z), from the recorded clear.</summary>
    private static readonly Dictionary<uint, Vector2[]> Routes = new()
    {
        // First Board of the Unbroken (territory 1339): enemy, enemy (left), campsite (left), enemy, treasure,
        // elite, campsite (right), shop, boss. Start at (-700, 0).
        [1339] = new Vector2[]
        {
            new(-700f, -9f), new(-705f, -16.5f), new(-705f, -25.5f), new(-700f, -33f), new(-700f, -42f),
            new(-700f, -51f), new(-695f, -58.5f), new(-700f, -66f), new(-700f, -75f),
        },
        // Second Board of the Unbroken (territory 1340), from the owner's run by hand (2026-12-11, the space marker
        // EventObj 2015483 under him): enemy, shop, fork (right: enemy, campsite / left: enemy, treasure),
        // enemy, treasure, enemy, fork (treasure either side), elite, boss. Start at (-700, 0).
        [1340] = new Vector2[]
        {
            new(-700f, -9f), new(-700f, -18f), new(-695f, -25.5f), new(-695f, -34.5f), new(-700f, -42f),
            new(-700f, -51f), new(-700f, -60f), new(-695f, -67.5f), new(-700f, -75f), new(-700f, -84f),
        },
    };

    private readonly Configuration config;
    private readonly Travel travel;

    public bool Running { get; private set; }

    /// <summary>The runner is on its way to the board's last space (the boss): the next fight is the boss.</summary>
    public static bool NextIsBoss { get; private set; }
    public static bool AnyRunning { get; private set; }
    private string status = "";
    /// <summary>What the runner is doing; each change goes to the log too (to see where a run stalls).</summary>
    public string Status
    {
        get => status;
        private set { if (value != status && Running) Plugin.Log.Information($"Beastmaster Helper board status: {value}"); status = value; }
    }
    public int Space { get; private set; } = -1; // index of the last space whose event is done

    private DateTime lastFire = DateTime.MinValue, lastAction = DateTime.MinValue, arrivedAt = DateTime.MinValue;
    private DateTime resultSeen = DateTime.MinValue;
    private DateTime partySince = DateTime.MinValue;
    private int arrivedAtSpace = -1;
    private readonly Queue<(string Addon, int[] Args)> pending = new();
    private DateTime nextPending = DateTime.MinValue;

    public BoardRunner(Configuration config, Travel travel)
    {
        this.config = config;
        this.travel = travel;
        try { RepairSaved(); } catch (Exception ex) { Plugin.Log.Warning(ex, "Beastmaster Helper: repairing saved board data"); }
        Plugin.Framework.Update += OnUpdate;
    }

    public void Dispose() => Plugin.Framework.Update -= OnUpdate;

    private int runsWanted = 1, runsDone;
    public string Progress => Running ? $"board {runsDone + 1} of {runsWanted}" : "";

    public void Start()
    {
        runsWanted = Math.Max(1, config.BoardRuns);
        runsDone = 0;
        // The true-rank scan runs once per session (the owner: "once per run session") - one game session, not each
        // Start: 2026-12-17 it re-read all 47 beasts (40 s) before every run. The team window's bestiary reads
        // the ranks again on each roster pass anyway.
        if (session == 0) session = 1;
        Running = true; AnyRunning = true;
        Space = -2; // worked out from where you stand on the board
        arrivedAtSpace = -1;
        resultSeen = DateTime.MinValue;
        pending.Clear();
        onceAt.Clear();
        rosterRun = -1; rosterStep = 0;
        given.Clear(); shopBoughtNames.Clear(); uneatable.Clear(); uneatable.Clear();
        NewRunRecord();
        Note("Board run started.");
    }

    // ---- Run summary (the owner, 2026-12-19) -------------------------------------------------------------------
    // Each run: the furthest move (from the fight table's move number, or the spaces done), the fight there, the
    // KOs, and how it ended. Written at the results screen (cleared if you're alive there, else KO), or when the
    // runner is stopped mid-run.

    private int runMove, runKos;
    private string runFight = "";
    private bool runOpen;

    private void NewRunRecord() { runMove = 0; runKos = 0; runFight = ""; runOpen = true; pendingOutcome = null; }

    /// <summary>The run's outcome read at the results screen, written when the run record closes.</summary>
    private string? pendingOutcome;

    /// <summary>
    /// The results' "Boss x N" row (the screen after Continue, 2026-12-22: "Boss@1768,547 | x 0@2016,547"): how many
    /// bosses were beaten; null when the row isn't there (the first screen) or can't be read.
    /// </summary>
    private static int? BossesBeaten(AtkUnitBase* res)
    {
        var texts = Texts(res);
        var boss = texts.FirstOrDefault(t => t.Text.Trim().Equals("Boss", StringComparison.OrdinalIgnoreCase));
        if (boss.Text == null) return null;
        var count = texts.Where(t => MathF.Abs(t.Y - boss.Y) < 4 && t.X > boss.X)
                         .Select(t => Regex.Match(t.Text, @"^\s*x\s*(\d+)\s*$")).FirstOrDefault(m => m.Success);
        return count == null ? null : int.Parse(count.Groups[1].Value);
    }

    private void NoteMove(int move, string fight)
    {
        if (move <= runMove && fight.Length == 0) return;
        if (move >= runMove) { runMove = move; if (fight.Length > 0) runFight = fight; }
    }

    private void CloseRunRecord(string outcome)
    {
        if (!runOpen) return;
        runOpen = false;
        if (runMove == 0 && outcome == "stopped") return; // stopped before the board
        var rec = new BoardRunRecord { At = DateTime.Now, Board = Plugin.ClientState.TerritoryType is var t && t is >= 1339 and <= 1343 ? t : (uint)(1338 + config.BoardNumber),
                                       Move = runMove, Fight = runFight, Outcome = outcome, Kos = runKos };
        config.RunHistory.Add(rec);
        if (config.RunHistory.Count > 1000) config.RunHistory.RemoveRange(0, config.RunHistory.Count - 1000);
        config.Save();
        Note($"Run summary: {outcome} at move {runMove}{(runFight.Length > 0 ? $" ({runFight})" : "")}, {runKos} KO{(runKos == 1 ? "" : "s")}. {SummaryLine(rec.Board)}");
    }

    /// <summary>"N runs: M cleared; reached move 1 x, move 2 y, ..." for a board (from the run history).</summary>
    public string SummaryLine(uint board, DateTime? since = null)
    {
        var runs = config.RunHistory.Where(r => r.Board == board && (since == null || r.At >= since)).ToList();
        if (runs.Count == 0) return "No runs recorded.";
        var max = runs.Max(r => r.Move);
        var reached = string.Join(", ", Enumerable.Range(1, max).Select(m => $"{m}: {runs.Count(r => r.Move >= m || r.Outcome == "cleared")}"));
        return $"{runs.Count} run{(runs.Count == 1 ? "" : "s")}, {runs.Count(r => r.Outcome == "cleared")} cleared; reached move {reached}.";
    }

    // ---- Route learning -------------------------------------------------------------------------------
    // A board without a built-in route is learned as it's walked (by the runner's explorer, or by hand with the
    // runner off): each space you stand on (the marker EventObj 2015483 under you) is saved, in the order walked,
    // and the runner then walks those spaces in that order.
    // 0.17.29 (Second Master's Board, 2026-12-22): a row can hold two spaces of one route. Its move-2 shop sits at
    // (-691, -9), beside space 1 at (-700, -9); 0.17.28 kept one space per row, so learning the shop deleted space 1
    // and the explorer, which went by the count, never saw a new space. Now a space is added after the one you were
    // on, and only another lane of a move still ahead of you (a fork taken the other way: same row, 6 y or less to
    // the side) replaces one. Routes saved before are in walking order already (one per row, by row), so they read
    // the same.

    private bool koNoted;
    private DateTime lastLearn;
    private uint learnTerritory;
    /// <summary>Index (in the learned list) of the space you're on or last stood on, this visit; -1 none yet.</summary>
    private int learnCur = -1;
    /// <summary>Goes up each time a space is added or replaced (what the explorer and the watchdog watch).</summary>
    private int learnSerial;

    private static List<Vector2> AsPoints(List<float[]> list) => list.Select(q => new Vector2(q[0], q[1])).ToList();

    private void Learn()
    {
        if ((DateTime.UtcNow - lastLearn).TotalSeconds < 0.5) return;
        lastLearn = DateTime.UtcNow;
        if (!Crucible.Active) return;
        var territory = Plugin.ClientState.TerritoryType;
        if (territory != learnTerritory) { learnTerritory = territory; learnCur = -1; }
        if (Routes.ContainsKey(territory)) return;
        // The board's end (the result screen) completes a learned route: only a whole one is walked.
        // A KO also ends on the result screen: only a cleared board (you alive, 8+ spaces) completes it.
        CompleteRoute();
        var me = Plugin.ObjectTable.LocalPlayer;
        if (me == null || me.Position.X > -300) return; // the arena, not the board
        var mark = Plugin.ObjectTable.Where(o => o.BaseId == 2015483)
                                     .OrderBy(o => Vector3.Distance(o.Position, me.Position)).FirstOrDefault();
        if (mark == null || Vector3.Distance(mark.Position, me.Position) > 3) return;
        var p = new Vector2(MathF.Round(mark.Position.X * 2) / 2, MathF.Round(mark.Position.Z * 2) / 2);
        if (MathF.Abs(p.Y) < 2) return; // the start platform isn't a space
        var key = territory.ToString();
        if (!config.LearnedRoutes.TryGetValue(key, out var list)) config.LearnedRoutes[key] = list = new();
        // A space already learned: you're on it now.
        var known = list.FindIndex(q => Vector2.Distance(new Vector2(q[0], q[1]), p) < 1.5f);
        if (known >= 0) { learnCur = known; return; }
        string how;
        // Another lane of a move still ahead (the fork the other way this time): it takes that lane's place.
        var lane = Enumerable.Range(0, list.Count).Where(i => i > learnCur && MathF.Abs(list[i][1] - p.Y) < 3f && MathF.Abs(list[i][0] - p.X) <= 6f)
                             .DefaultIfEmpty(-1).First();
        int at;
        if (lane >= 0)
        {
            how = $"replaces ({list[lane][0]}, {list[lane][1]}), the other lane of that move";
            list[lane] = new[] { p.X, p.Y };
            at = lane;
        }
        else
        {
            // After the space you were on; with none yet this visit (started mid-board), by row as before.
            if (learnCur >= 0) at = learnCur + 1;
            else
            {
                var further = list.FindIndex(q => q[1] < p.Y - 3f);
                at = further >= 0 ? further : list.Count;
            }
            list.Insert(at, new[] { p.X, p.Y });
            how = learnCur >= 0 ? $"after space {learnCur + 1}" : "by row";
        }
        learnCur = at;
        learnSerial++;
        config.Save();
        Plugin.Log.Information($"Beastmaster Helper board: learned space {at + 1} of {list.Count} on territory {territory} at ({p.X}, {p.Y}), {how}.");
    }

    /// <summary>The board's last move (its boss): from the fight table, else the learned spaces.</summary>
    private static int LastMove(uint territory) => Elements.Boards.TryGetValue(territory, out var b) ? b.Keys.Max() : 0;

    private void CompleteRoute()
    {
        var res = Get("XBMResult");
        if (!Crucible.Active || res == null) return;
        var territory = Plugin.ClientState.TerritoryType;
        if (Routes.ContainsKey(territory)) return;
        var me0 = Plugin.ObjectTable.LocalPlayer;
        // A KO also ends on the result screen: only a cleared board (you standing, and as many spaces as the
        // board has moves, 8 at least) completes it. The Second Master's Board's middle lane at the last fork is
        // one space for two moves: 13 spaces clear it (Elements.MinSpaces). 0.17.29: and not a timeout - the
        // results' boss count when it's shown, else the runner reached the boss's move (or you walked it by hand).
        var need = Elements.MinSpaces(territory);
        var boss = BossesBeaten(res);
        var beaten = boss is { } n ? n > 0 : !Running || runMove >= LastMove(territory);
        if (me0 != null && !me0.IsDead && beaten && config.LearnedRoutes.TryGetValue(territory.ToString(), out var sofar)
            && sofar.Count >= need && config.LearnedComplete.Add(territory.ToString()))
        {
            config.Save();
            Note($"Route for this board learned ({sofar.Count} spaces): the runner walks all of it from now on.");
        }
    }

    private bool TryLearned(uint territory, out Vector2[] route)
    {
        route = Array.Empty<Vector2>();
        if (!config.LearnedRoutes.TryGetValue(territory.ToString(), out var list) || list.Count < 3 || !config.LearnedComplete.Contains(territory.ToString())) return false;
        route = Elements.WithForks(territory, AsPoints(list).ToArray());
        return true;
    }

    /// <summary>
    /// One-time repairs of what 0.17.28 saved on the Second Master's Board's first run (2026-12-22): its partial
    /// route [(-691, -9)] (the shop, with space 1 deleted by the one-per-row rule) and its run record "cleared at
    /// move 1" (the 120-minute timer ran out). Every learned route that isn't complete was saved under that rule,
    /// so each is dropped and learned again; a "cleared" run that never reached its board's boss becomes a timeout.
    /// The complete routes (Third Board, First Master's Board) stay as they are.
    /// </summary>
    private void RepairSaved()
    {
        // 0.17.30: the Second Master's route learned 2026-12-23 goes from the Sphinx at (-682, -54) diagonally to
        // (-700, -63), without the Gigantis space at (-700, -54) between them (you walked it there by hand, laptop
        // report). Put that space back after the Sphinx's. A route that doesn't look like that is left alone (and
        // if a walk still can't get through, the runner cuts the route back and explores from there).
        if (!config.BoardRepair1730)
        {
            if (config.LearnedRoutes.TryGetValue("1343", out var r) && !r.Any(q => Vector2.Distance(new Vector2(q[0], q[1]), new Vector2(-700f, -54f)) < 1.5f))
            {
                var sphinx = r.FindIndex(q => Vector2.Distance(new Vector2(q[0], q[1]), new Vector2(-682f, -54f)) < 2f);
                if (sphinx >= 0)
                {
                    r.Insert(sphinx + 1, new[] { -700f, -54f });
                    Plugin.Log.Information($"Beastmaster Helper board: repaired the Second Master's route: (-700, -54) put back after ({r[sphinx][0]}, {r[sphinx][1]}); now {r.Count} spaces.");
                }
            }
            config.BoardRepair1730 = true;
            config.Save();
        }
        if (config.BoardRepair1729) return;
        foreach (var key in config.LearnedRoutes.Keys.Where(k => !config.LearnedComplete.Contains(k)).ToList())
        {
            Plugin.Log.Information($"Beastmaster Helper board: dropped the partial route for territory {key} ({string.Join(" ", config.LearnedRoutes[key].Select(q => $"({q[0]}, {q[1]})"))}): saved under the old one-space-per-row rule; it's learned again on the next run.");
            config.LearnedRoutes.Remove(key);
        }
        foreach (var r in config.RunHistory.Where(r => r.Outcome == "cleared" && LastMove(r.Board) > 0 && r.Move < LastMove(r.Board)))
        {
            Plugin.Log.Information($"Beastmaster Helper board: run of {r.At:yyyy-MM-dd HH:mm} on territory {r.Board} recorded as cleared at move {r.Move} of {LastMove(r.Board)}: now a timeout.");
            r.Outcome = "timeout";
        }
        config.BoardRepair1729 = true;
        config.Save();
    }

    public void Stop(string why)
    {
        if (!Running) return;
        Running = false; AnyRunning = false;
        CloseRunRecord(pendingOutcome ?? "stopped");
        pending.Clear();
        travel.Stop();
        Status = why;
        Note($"Board run stopped: {why}");
    }

    private void OnUpdate(IFramework _)
    {
        if (!Running) { try { Learn(); } catch (Exception ex) { Plugin.Log.Warning(ex, "Beastmaster Helper: route learning"); } return; }
        try { Tick(); }
        catch (Exception ex) { Plugin.Log.Error(ex, "Beastmaster Helper: board runner"); Stop("error (see /xllog)"); }
    }

    private void Tick()
    {
        var me = Plugin.ObjectTable.LocalPlayer;
        if (me == null) return;
        if (me.IsDead && !koNoted) { koNoted = true; runKos++; Note("KO'd: a Ring of Sacrifice brings you back if a beast wears one; else the run ends at the result screen."); }
        if (!me.IsDead) koNoted = false;
        if (Watchdog(me)) return;

        // Queued clicks go out one at a time, a moment apart (the window reacts between them).
        if (pending.Count > 0)
        {
            if (DateTime.UtcNow < nextPending) return;
            var (name, args) = pending.Dequeue();
            var a = Get(name);
            if (a != null) Fire(a, name, args);
            nextPending = DateTime.UtcNow.AddSeconds(0.5);
            return;
        }
        if ((DateTime.UtcNow - lastAction).TotalSeconds < 0.5) return;

        // A cleared board completes its learned route - checked here too: with the runner going, the results
        // screen is handled in Windows() and Learn() never saw it (2026-12-14 09:13: a full clear, not recorded).
        CompleteRoute();
        if (Windows(me)) return;
        if (Plugin.Condition[ConditionFlag.InCombat] || Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.OccupiedInCutSceneEvent]) return;

        var territory = Plugin.ClientState.TerritoryType;
        if (Routes.TryGetValue(territory, out var route)) { Walk(me, route, builtIn: true); return; }
        if (TryLearned(territory, out route)) { Walk(me, route); return; }
        // A route learned part of the way (the owner, 2026-12-14: "do the moves up to where I died"): walk the spaces
        // it knows, then hand over at the first one it doesn't - and keep learning from there.
        if (Crucible.Active && config.LearnedRoutes.TryGetValue(territory.ToString(), out var part) && part.Count > 0)
        {
            Learn();
            var known = Elements.WithForks(territory, AsPoints(part).ToArray());
            var at = new Vector2(me.Position.X, me.Position.Z);
            if (at.X > -300) return;
            // Walked on past every learned row (by hand): explore from there. Otherwise the known spaces first.
            var past = at.Y < known.Min(p => p.Y) - 3f;
            if (!past && Space + 1 < known.Length) { Walk(me, known, partial: true); return; }
            Explore(me, territory, known);
            return;
        }
        if (Crucible.Active)
        {
            // No route yet: the runner finds it (Explore), learning each space as it steps on it. 0.17.26 and
            // before asked you to walk a new board by hand once (the owner, 2026-12-20: "We want this fully automated").
            Learn();
            if (me.Position.X <= -300) Explore(me, territory, Array.Empty<Vector2>());
            return;
        }
        Lauda(me);
    }

    // ---- Stall watchdog (0.17.29) -------------------------------------------------------------------------
    // 2026-12-22: the runner stood at one spot on the Second Master's Board for 90 minutes (a walk that never
    // arrived, re-asked every second) until the board's timer ran out. Now: on the board, out of combat and with no
    // window open, the runner has to show progress - you move 1 y, a space is learned, a space is done, or a window
    // click goes out. 45 s without any: the current probe or walk is given up and the next one tried; a third time
    // in a row (2 min 15 s standing) the run stops and says so in chat, so it never waits out the timer.
    private DateTime progressAt = DateTime.UtcNow;
    private Vector2 progressPos;
    private int progressSerial, progressSpace = -9, watchdogFires;
    private DateTime progressFire = DateTime.MinValue;
    private const double WatchdogSeconds = 45;

    private bool Watchdog(IBattleChara me)
    {
        var here = new Vector2(me.Position.X, me.Position.Z);
        var busy = Plugin.Condition[ConditionFlag.InCombat] || Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.OccupiedInCutSceneEvent]
                   || Plugin.Condition[ConditionFlag.OccupiedInQuestEvent] || pending.Count > 0 || !Crucible.Active || here.X > -300 || me.IsDead
                   || Get("XBMResult") != null || Get("NeedGreed") != null;
        if (busy || Vector2.Distance(here, progressPos) > 1f || learnSerial != progressSerial || Space != progressSpace || lastFire != progressFire)
        {
            if (!busy && (learnSerial != progressSerial || Space != progressSpace)) watchdogFires = 0; // real progress
            progressAt = DateTime.UtcNow; progressPos = here; progressSerial = learnSerial; progressSpace = Space; progressFire = lastFire;
            return false;
        }
        if ((DateTime.UtcNow - progressAt).TotalSeconds < WatchdogSeconds) return false;
        progressAt = DateTime.UtcNow;
        watchdogFires++;
        travel.Stop();
        if (watchdogFires >= 3)
        {
            Plugin.ChatGui.Print($"[Beastmaster Helper] The board runner has stood still for {WatchdogSeconds * 3 / 60:0.#} minutes at ({here.X:0.0}, {here.Y:0.0}) and stopped. Walk to the next space by hand and start it again: it learns from where you are.");
            Stop($"stall watchdog: no progress for {WatchdogSeconds * 3:0} s at ({here.X:0.0}, {here.Y:0.0}) (last status: {Status})");
            return true;
        }
        Note($"Stall watchdog ({watchdogFires} of 3): no progress for {WatchdogSeconds:0} s at ({here.X:0.0}, {here.Y:0.0}), status \"{Status}\": giving up on it and trying the next.");
        if ((DateTime.UtcNow - exploreTick).TotalSeconds < 3 && exploreFrom > -2) AbandonProbe("stall watchdog: no progress for 45 s", here);
        else { arrivedAtSpace = -1; lastAction = DateTime.MinValue; } // a walk: asked again from scratch
        return true;
    }

    // ---- Exploring a board that isn't learned yet ---------------------------------------------------------
    // The board's spaces aren't objects the runner can see before you step on one: the only sign is the marker
    // (EventObj 2015483) that appears under you on a space, which Learn() saves. So the runner probes points
    // around the last space for the next move (Elements.Probes): beside it in the same row first when the plan's
    // lane points that way (the Second Master's move-2 shop sits 9 y to the right of space 1, not ahead of it),
    // then ahead along the planned lane and the others, 6-12 y on. At each point it waits a moment for the
    // marker. Found: the space's event runs (the windows and fights are handled as usual), then on to the next move.
    // A probe is given up when you stop getting closer to it (3 s without 0.3 y of progress - a wall between the
    // lanes, 2026-12-22) or after 15 s, and after one that was blocked the runner goes back to the last space
    // before the next. Every probe goes to the log: its point, where you are, the distance left, and why it ended.
    // Nothing found in any: a second, wider round; then the run stops and says so (walking on by hand still
    // teaches it the rest).
    private int exploreFrom = -2, exploreRound, probeIndex;
    private List<Elements.Probe> probes = new();
    private DateTime exploreSettle = DateTime.MinValue, exploreTick = DateTime.MinValue, probeStart, probeBestAt, probeWaitAt = DateTime.MinValue;
    private float probeBest;
    private bool exploreBack;
    private Vector2 exploreLast;

    private void Explore(IBattleChara me, uint territory, Vector2[] known)
    {
        var from = known.Length - 1;
        var last = known.Length > 0 ? known[^1] : new Vector2(-700f, 0f);
        var here = new Vector2(me.Position.X, me.Position.Z);
        var move = Elements.NextMove(territory, known);
        // Not here for 10 s (a fight, a new run walking the learned part first): start this move's search afresh.
        if ((DateTime.UtcNow - exploreTick).TotalSeconds > 10) exploreFrom = -2;
        exploreTick = DateTime.UtcNow;
        if (from != exploreFrom || last != exploreLast)
        {
            if (exploreFrom == -2 && known.Length == 0) Note($"Explore: a new board - finding its spaces as it goes ({Elements.RouteHint(territory)}).");
            // A new space under you (or a fresh start): let its event come and go before moving on.
            if (exploreFrom > -2 && from > exploreFrom) Note($"Explore: found space {from + 1} (move {move - 1}) at ({last.X:0.0}, {last.Y:0.0}).");
            exploreFrom = from; exploreLast = last; exploreRound = 0; probeIndex = 0; probeWaitAt = DateTime.MinValue;
            probes = Elements.Probes(territory, move, last, known, false);
            // Not on the last space (a run started further back, or walked off): back to it first.
            exploreBack = known.Length > 0 && Vector2.Distance(here, last) > 1.5f;
            exploreSettle = DateTime.UtcNow.AddSeconds(known.Length == 0 ? 0 : 3);
            StartProbe(here);
            travel.Stop();
            Plugin.Log.Information($"Beastmaster Helper board: explore move {move} from space {from + 1} at ({last.X:0.0}, {last.Y:0.0}): {probes.Count} probes - {string.Join(", ", probes.Select(p => $"{p.Kind} ({p.At.X:0.#}, {p.At.Y:0.#})"))}.");
        }
        if (DateTime.UtcNow < exploreSettle) { Status = $"Explore: on space {from + 1}, waiting for its event"; return; }
        if (probeIndex >= probes.Count)
        {
            if (exploreRound == 0)
            {
                exploreRound = 1; probeIndex = 0;
                probes = Elements.Probes(territory, move, last, known, true);
                exploreBack = known.Length > 0;
                StartProbe(here);
                Note($"Explore: move {move}: no space in the first round ({string.Join(", ", Elements.Probes(territory, move, last, known, false).Select(p => $"({p.At.X:0.#}, {p.At.Y:0.#})"))}); a wider one ({probes.Count} probes).");
                return;
            }
            Plugin.ChatGui.Print($"[Beastmaster Helper] Couldn't find move {move}'s space past space {from + 1}. Walk onto it by hand and start the board runner again: it learns from there.");
            Stop($"exploring: no space found for move {move} around ({last.X:0.0}, {last.Y:0.0}) in two rounds - walk on by hand and the runner learns the rest");
            return;
        }
        if (exploreBack)
        {
            // Back to the last space before the next probe (after a blocked one: the lanes may not be joined).
            var d = Vector2.Distance(here, last);
            if (d < 1.2f) { exploreBack = false; StartProbe(here); }
            else if (!Progressing(d))
            {
                Plugin.Log.Information($"Beastmaster Helper board: explore: couldn't get back to space {from + 1} ({d:0.0} y left from ({here.X:0.0}, {here.Y:0.0})): probing from here.");
                exploreBack = false; StartProbe(here);
            }
            else
            {
                Status = $"Explore: back to space {from + 1} for the next probe";
                if ((DateTime.UtcNow - lastAction).TotalSeconds > 1.5) { lastAction = DateTime.UtcNow; travel.Walk(new Vector3(last.X, me.Position.Y, last.Y)); }
                return;
            }
        }
        var probe = probes[probeIndex];
        var left = Vector2.Distance(here, probe.At);
        Status = $"Explore: move {move}, probe {probeIndex + 1}/{probes.Count}{(exploreRound > 0 ? " (wide)" : "")}: {probe.Kind} ({probe.At.X:0.#}, {probe.At.Y:0.#})";
        if (left < 1f)
        {
            travel.Stop();
            if (probeWaitAt == DateTime.MinValue) probeWaitAt = DateTime.UtcNow;
            if ((DateTime.UtcNow - probeWaitAt).TotalSeconds > 1.5) AbandonProbe("reached, no space marker", here);
            return;
        }
        probeWaitAt = DateTime.MinValue;
        if (!Progressing(left)) { AbandonProbe($"no progress for 3 s (blocked?)", here); return; }
        if ((DateTime.UtcNow - probeStart).TotalSeconds > 15) { AbandonProbe("not reached in 15 s", here); return; }
        if ((DateTime.UtcNow - lastAction).TotalSeconds > 1.5)
        {
            lastAction = DateTime.UtcNow;
            travel.Walk(new Vector3(probe.At.X, me.Position.Y, probe.At.Y));
        }
    }

    private void StartProbe(Vector2 here)
    {
        probeStart = DateTime.UtcNow; probeBestAt = DateTime.UtcNow; probeBest = float.MaxValue; probeWaitAt = DateTime.MinValue;
        lastAction = DateTime.MinValue;
    }

    /// <summary>Closer to the target by 0.3 y within the last 3 s (the first 3 s always count).</summary>
    private bool Progressing(float left)
    {
        if (left < probeBest - 0.3f) { probeBest = left; probeBestAt = DateTime.UtcNow; return true; }
        return (DateTime.UtcNow - probeBestAt).TotalSeconds < 3;
    }

    private void AbandonProbe(string why, Vector2 here)
    {
        if (probeIndex < probes.Count)
        {
            var p = probes[probeIndex];
            Plugin.Log.Information($"Beastmaster Helper board: explore probe {probeIndex + 1}/{probes.Count} {p.Kind} ({p.At.X:0.#}, {p.At.Y:0.#}) given up: {why}; you at ({here.X:0.0}, {here.Y:0.0}), {Vector2.Distance(here, p.At):0.0} y left, {(DateTime.UtcNow - probeStart).TotalSeconds:0.0} s.");
        }
        var blocked = !why.StartsWith("reached", StringComparison.Ordinal);
        probeIndex++;
        travel.Stop();
        // After a blocked probe, or before one of another group, back to the last space first.
        var nextGroup = probeIndex < probes.Count && probeIndex > 0 && probes[probeIndex].Group != probes[probeIndex - 1].Group;
        exploreBack = exploreFrom >= 0 && (blocked || nextGroup);
        StartProbe(here);
    }

    // ---- Windows ------------------------------------------------------------------------------------

    private bool Windows(IBattleChara me)
    {
        // Duty Ready.
        var cf = Get("ContentsFinderConfirm");
        if (cf != null) { Act(cf, "ContentsFinderConfirm", "Duty ready: Commence", 8); return true; }

        // Yes/No: "battlehorn not assigned" is No (pick again); anything else right after our own click is Yes.
        var yn = Get("SelectYesno");
        if (yn != null)
        {
            var text = AllText(yn);
            if (text.Contains("battlehorn", StringComparison.OrdinalIgnoreCase)) { Act(yn, "SelectYesno", "Not all battlehorns assigned: No", 1); return true; }
            // Our own repair ("Repair all equipped items?" / Dark Matter).
            if (repairAsked && (text.Contains("repair", StringComparison.OrdinalIgnoreCase) || text.Contains("Dark Matter", StringComparison.OrdinalIgnoreCase)))
            { Act(yn, "SelectYesno", $"Yes ({Short(text)})", 0); return true; }
            // A treasure pick: is it the card we meant? The question names it ("Choose the pair of mystic boots?").
            if (treasurePending is { } tp && text.Contains("Choose the", StringComparison.OrdinalIgnoreCase) && CrucibleItems.Named(text) is { } got)
            {
                treasurePending = null;
                treasureMap[got.Name] = tp.Index;
                if (got.Name != tp.Want)
                {
                    treasureMisses.Add(tp.Index);
                    Act(yn, "SelectYesno", $"Treasure: number {tp.Index + 1} is {got.Name}, not {tp.Want}: No", 1);
                    return true;
                }
                treasureTried.Add(tp.Card);
            }
            if ((DateTime.UtcNow - lastFire).TotalSeconds < 6) { Act(yn, "SelectYesno", $"Yes ({Short(text)})", 0); return true; }
            Status = $"Waiting: a Yes/No I didn't ask for ({Short(text)})";
            return true;
        }

        // The true-rank scan (Lauda's "View the Master's Bestiary"): the notebook up without the team window.
        if (scanRun != session && scanStarted != DateTime.MinValue && Get("XBMPetParty") == null)
        {
            if (TrueScan()) return true;
        }

        // "Skip cutscene?"
        var ss = Get("SelectString");
        if (ss != null)
        {
            var text = AllText(ss);
            if (text.Contains("Skip cutscene", StringComparison.OrdinalIgnoreCase)) { Act(ss, "SelectString", "Skip the cutscene", 0); return true; }
            // Lauda's menu: "Challenge the Crucible of the Unbroken." is the first entry (Resume progress second).
            if (text.Contains("Challenge the Crucible", StringComparison.OrdinalIgnoreCase))
            {
                var entries = MenuEntries(ss);
                // Before choosing a roster: "View the Master's Bestiary." from Lauda's menu shows the true ranks
                // (the one from the team window shows them synced to the board). Once per session.
                var view = entries.FindIndex(e => e.StartsWith("View the Master", StringComparison.OrdinalIgnoreCase));
                if (view >= 0 && (config.BoardLevelBeasts || config.BoardGuideRoster) && scanRun != session)
                {
                    scanStep = 0; scanAt = DateTime.UtcNow.AddSeconds(1); scanStarted = DateTime.UtcNow;
                    Act(ss, "SelectString", "Lauda: View the Master's Bestiary (true ranks)", view);
                    return true;
                }
                var i = entries.FindIndex(e => e.StartsWith("Challenge the Crucible", StringComparison.OrdinalIgnoreCase));
                Act(ss, "SelectString", "Lauda: Challenge the Crucible of the Unbroken", Math.Max(0, i));
                return true;
            }
            return false;
        }

        // Results: Continue, then Leave.
        var res = Get("XBMResult");
        if (res != null)
        {
            var ng = Get("NeedGreed");
            if (ng != null) { RollNeed(ng); return true; }
            if (resultSeen == DateTime.MinValue)
            {
                // The owner: track the experience each beast gets from the results. The screen's layout isn't known yet:
                // its text goes to the log in full, once per run, to build the reading from.
                Plugin.Log.Information($"Beastmaster Helper board: results screen: {string.Join(" | ", Texts(res).OrderBy(t => t.Y).ThenBy(t => t.X).Select(t => $"{t.Text}@{t.X:0},{t.Y:0}"))}");
                resultSeen = DateTime.UtcNow;
                var meNow = Plugin.ObjectTable.LocalPlayer;
                // 0.17.29: alive at the results isn't a clear - the 120-minute timer ends a board the same way
                // (2026-12-22: "cleared at move 1"). The outcome waits for the screen after Continue, which counts
                // the bosses beaten; until then (and if that row can't be read) the boss's move reached decides.
                var territoryNow = Plugin.ClientState.TerritoryType;
                pendingOutcome = meNow == null || meNow.IsDead ? "KO"
                               : BossesBeaten(res) is { } b0 ? (b0 > 0 ? "cleared" : "timeout")
                               : LastMove(territoryNow) == 0 || runMove >= LastMove(territoryNow) ? "cleared" : "timeout";
                Act(res, "XBMResult", "Results: Continue", 0); return true;
            }
            if ((DateTime.UtcNow - resultSeen).TotalSeconds > 4)
            {
                Plugin.Log.Information($"Beastmaster Helper board: results screen (after Continue): {string.Join(" | ", Texts(res).OrderBy(t => t.Y).ThenBy(t => t.X).Select(t => $"{t.Text}@{t.X:0},{t.Y:0}"))}");
                if (pendingOutcome is "cleared" or "timeout" && BossesBeaten(res) is { } bosses)
                {
                    var outcome = bosses > 0 ? "cleared" : "timeout";
                    if (outcome != pendingOutcome) Plugin.Log.Information($"Beastmaster Helper board: results: bosses beaten {bosses}, so {outcome} (was {pendingOutcome} by the move reached).");
                    pendingOutcome = outcome;
                }
                CloseRunRecord(pendingOutcome ?? "cleared");
                Act(res, "XBMResult", "Results: Leave", -1);
                runsDone++;
                given.Clear(); shopBoughtNames.Clear();
                if (runsDone >= runsWanted) { Stop($"board finished ({runsDone} run{(runsDone == 1 ? "" : "s")})"); return true; }
                Note($"Board {runsDone} of {runsWanted} done: next one.");
                NewRunRecord();
                Space = -2;
                resultSeen = DateTime.MinValue;
                partySince = DateTime.MinValue;
                onceAt.Clear();
                lastAction = DateTime.UtcNow.AddSeconds(10); // out of the duty first
            }
            return true;
        }

        var booty = Get("XBMContentsBooty");
        if (booty != null) { Act(booty, "XBMContentsBooty", "Loot: Take All", 1); return true; }
        var tr = Get("XBMContentsTreasure");
        if (tr != null) { Treasure(tr); return true; }
        var shop = Get("XBMContentsItemShop");
        if (shop != null) { Shop(shop); return true; }

        var party = Get("XBMPetParty");
        var detail = Get("XBMStageDetailList");
        if (party == null) partySince = DateTime.MinValue;
        else if (partySince == DateTime.MinValue) partySince = DateTime.UtcNow;
        // Its rows fill in a moment after it opens: read them after a second.
        if (party != null && (DateTime.UtcNow - partySince).TotalSeconds < 1.2) { Status = "Team window: reading"; return true; }
        if (party != null && detail != null)
        {
            // Before the board (at Lauda): Challenge This Board with the saved team. On the board: pick three.
            if (!Crucible.Active)
            {
                // At Lauda: the roster for the whole board (every beast in it gets the EXP). Not edited yet:
                // log what the window shows (rows, levels, and each row's icons, to find which are in the
                // roster) so roster building for levelling can be built from it. [Next: the owner's recorded edit.]
                if (Once("rosterlog", 300)) LogRoster(party);
                if ((config.BoardLevelBeasts || config.BoardGuideRoster) && rosterRun != runsDone) { Roster(party); return true; }
                Act(detail, "XBMStageDetailList", "Challenge This Board", 8);
                return true;
            }
            if (Once("team", 10)) PickTeam(party);
            else if ((DateTime.UtcNow - onceAt["team"]).TotalSeconds > 9) Stop("the team window is still open after picking: check it (battlehorns?)");
            return true;
        }
        if (party != null && Crucible.Active && PromptOf(party) is { } prompt && prompt.Contains("whom", StringComparison.OrdinalIgnoreCase))
        {
            // Feeding or equipping (the owner: "Feed the cornbread simular to whom?" - only some beasts can take it).
            if (Once("give", 6)) GiveTo(party, prompt);
            return true;
        }
        if (party != null && Crucible.Active)
        {
            if (Once("camp", 10)) Campsite(party);
            else if ((DateTime.UtcNow - onceAt["camp"]).TotalSeconds > 9) Stop("the campsite window is still open after resting: check it");
            return true;
        }

        var list = Get("XBMStageList");
        if (list != null)
        {
            if (!Once("stagelist", 15)) return true;
            // Recorded: [2, n] picks board n in the list, [1, n] opens it (the owner: [2, 2] then [1, 2] for the second).
            var board = Math.Clamp(config.BoardNumber, 1, 5); // [Assumption] the Master's Boards are 4 and 5 in the list
            Status = $"Board selection: board {board}";
            Queue("XBMStageList", 2, board);
            Queue("XBMStageList", 1, board);
            lastAction = DateTime.UtcNow.AddSeconds(0.7);
            return true;
        }
        return false;
    }

    // ---- Loot roll ------------------------------------------------------------------------------------

    private DateTime lastRoll = DateTime.MinValue;

    /// <summary>The end-of-board loot (NeedGreed): Need on each item (a solo duty), by pressing its Need button.</summary>
    private void RollNeed(AtkUnitBase* ng)
    {
        Status = "Loot roll";
        if (!config.BoardRollNeed || (DateTime.UtcNow - lastRoll).TotalSeconds < 1.5) return;
        lastRoll = DateTime.UtcNow;
        for (var i = 0; i < ng->UldManager.NodeListCount; i++)
        {
            var n = ng->UldManager.NodeList[i];
            if (n == null || (int)n->Type < 1000 || !n->IsVisible()) continue;
            var comp = ((AtkComponentNode*)n)->Component;
            if (comp == null || comp->GetComponentType() != ComponentType.Button) continue;
            var button = (AtkComponentButton*)comp;
            var label = button->ButtonTextNode == null ? "" : MemoryHelper.ReadSeStringNullTerminated(*(nint*)&button->ButtonTextNode->NodeText).TextValue;
            if (label != "Need" || !button->IsEnabled) continue;
            var res = button->AtkComponentBase.OwnerNode;
            var evt = res == null ? null : res->AtkResNode.AtkEventManager.Event;
            if (evt == null) continue;
            Note("Loot: Need");
            ng->ReceiveEvent(evt->State.EventType, (int)evt->Param, evt);
            return;
        }
    }

    // ---- Team -----------------------------------------------------------------------------------------

    private sealed record Beast(int Row, string Name, int Hp, int MaxHp, int Str, int Int, int Level)
    {
        public double HpPct => MaxHp == 0 ? 0 : Hp * 100.0 / MaxHp;
    }

    private void PickTeam(AtkUnitBase* party)
    {
        var beasts = Beasts(party);
        if (beasts.Count > 0) { knownRoster = beasts; NoteRosterHp(beasts); }
        foreach (var (i, t) in ListRows(party))
            Plugin.Log.Information($"Beastmaster Helper board: list row {i}: {string.Join(" | ", t.Select(x => $"{x.Text}@{x.X:0},{x.Y:0}"))}");
        if (beasts.Count == 0) { Stop("couldn't read the team window (dumped to the log)"); return; }
        foreach (var b in beasts) Plugin.Log.Information($"Beastmaster Helper board: row {b.Row} {b.Name} lv {b.Level} {b.Hp}/{b.MaxHp} STR {b.Str} INT {b.Int}");
        var (phys, mag) = Resistances(Get("XBMStageDetailList"));
        var useInt = mag < phys;
        // The coming fight (from where you stand on the board) and its weaknesses: a beast whose attack hits one
        // counts 1.6x [Estimate] (the owner, 2026-12-13: the Ymir/Sahagin fight - Ice, Blunt - went to Diremite,
        // Spriggan and Goobbue on Strength alone).
        var territory = Plugin.ClientState.TerritoryType;
        var me = Plugin.ObjectTable.LocalPlayer;
        var route = Routes.TryGetValue(territory, out var r0) ? r0
            : config.LearnedRoutes.TryGetValue(territory.ToString(), out var l0) ? Elements.WithForks(territory, AsPoints(l0).ToArray())
            : Array.Empty<Vector2>();
        var fight = me == null ? (0, "", new List<Elements.Foe>()) : Elements.Fight(territory, route, me.Position);
        var weak = fight.Item3.Select(f => f.Weak).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Hits(Beast b) => Elements.Beasts.TryGetValue(b.Name, out var bi) && weak.Contains(bi.Attack);
        double Power(Beast b) => (useInt ? b.Int : b.Str) * Math.Max(0.25, b.HpPct / 100) * (Hits(b) ? 1.6 : 1.0);
        // The guide's beasts for this fight first (in the guide's order), then the rest. 0.10.0's 1.6x weakness
        // weight lost to raw Strength every time (Cu Sith, Diremite, Spriggan against Ice/Blunt).
        var guide = Elements.GuideFor(territory, fight.Item1, fight.Item2).ToList();
        int GuideRank(Beast b) { var i = guide.FindIndex(g => g.Equals(b.Name, StringComparison.OrdinalIgnoreCase)); return i < 0 ? 99 : i; }
        // Health first, in bands: 2026-12-15 20:22 the Siren got Squirrel at 54% and Wespe at 40% (the top ranks)
        // while Bat, Ziz, Slime and Flying Trap sat at full HP - both died in seconds and you tanked to a KO.
        static int Band(Beast b) => b.HpPct >= 70 ? 0 : b.HpPct >= 45 ? 1 : b.HpPct >= 25 ? 2 : 3;
        // Levellers come along for the EXP - every roster beast earns it, fighting or not (the owner) - and fight only
        // when the carriers can't: a leveller counts two health bands lower, so a carrier at 45%+ goes first.
        // 2026-12-18 the teams took rank 8-18 levellers (Rafflesia, Behemoth 11-14 at a rank-20 sync) and the
        // Treant's Sapling outlived 17 runs.
        var levellers = config.BoardLevelBeasts ? config.BoardLevellers.ToHashSet(StringComparer.OrdinalIgnoreCase) : new HashSet<string>();
        int Tier(Beast b) => Band(b) + (levellers.Contains(b.Name) ? 2 : 0);
        var ready = beasts.Where(b => b.Hp > 0).OrderBy(Tier).ThenBy(GuideRank).ThenByDescending(b => Hits(b)).ThenByDescending(Power).ToList();
        var pick = ready.Take(3).ToList();
        // The fight's kinships (Soul to interrupt, Vile against knockbacks...): a beast of each of the first two
        // in the three, so the helper can Borrow them in the fight. Each replaces the weakest pick that brings
        // none of them.
        var kins = Elements.KinshipsFor(territory, fight.Item1, fight.Item2).Take(2).ToList();
        static string Kin(Beast b) => Elements.Beasts.TryGetValue(b.Name, out var bi) ? bi.Class : "";
        foreach (var k in kins)
        {
            if (pick.Any(b => Kin(b) == k)) continue;
            if (ready.Where(b => b.HpPct >= 45 && !pick.Contains(b)).FirstOrDefault(b => Kin(b) == k) is not { } add) continue;
            var drop = pick.LastOrDefault(b => !kins.Contains(Kin(b)));
            if (drop == null) continue;
            pick[pick.IndexOf(drop)] = add;
        }
        if (fight.Item1 > 0) NoteMove(fight.Item1, fight.Item3.FirstOrDefault()?.Name ?? "");
        if (fight.Item1 > 0)
            Note($"Move {fight.Item1}{(fight.Item2.Length > 0 ? $" ({fight.Item2})" : "")}: {(fight.Item3.Count == 0 ? "enemies not in the table" : string.Join(", ", fight.Item3.Select(f => $"{f.Name} weak to {f.Weak}")))}; " +
                 $"hitting a weakness: {string.Join(", ", ready.Where(Hits).Select(b => b.Name).DefaultIfEmpty("none"))}.");
        var levelling = pick.Any(b => levellers.Contains(b.Name)) ? $" (levellers fighting: {string.Join(", ", pick.Where(b => levellers.Contains(b.Name)).Select(b => b.Name))})" : "";
        Note($"Team for this fight ({(useInt ? "INT" : "STR")}: enemies' phys. res. {phys}★, mag. res. {mag}★; a tie goes to STR):{levelling} " +
             string.Join(", ", pick.Select(b => $"{b.Name} {b.Hp}/{b.MaxHp}")));
        foreach (var b in pick) Queue("XBMPetParty", 1, b.Row);
        Queue("XBMStageDetailList", 8);
        lastAction = DateTime.UtcNow.AddSeconds(4);
    }

    // ---- Roster for levelling ---------------------------------------------------------------------------
    // Every beast in the roster you enter the board with gets the EXP (the owner). Levelling roster: the strongest
    // (slots - BoardWeakCount, by rank) carry, the lowest-rank beasts fill the rest. Recorded (the owner, Lauda):
    // the team window's "Master's Bestiary" is XBMPetParty [5]; in the bestiary (XBMMonsterNotebook, 25 beasts
    // a page) [3, page] turns the page, [5, i] is the mouse over beast i (its details - name, No., RANK - show
    // in XBMMonsterBookDetail), [7, i] adds or removes beast i, [0] closes it. The runner hovers every beast
    // to read its rank, works out the roster, toggles the difference and closes. [Assumption] i counts within
    // the page for both [5] and [7]: the team is read back after, and the run stops if it isn't what was meant.

    private sealed record BookBeast(int Page, int Index, int No, string Name, int Rank);

    private int rosterRun = -1, rosterStep, rosterPage, rosterIndex, rosterPass, rosterRetry;
    private readonly List<BookBeast> book = new();
    private readonly List<(int Page, int Index, string Name, bool Add)> rosterToggles = new();
    private HashSet<string> rosterWanted = new();
    private DateTime rosterAt;
    private int rosterLastNo = -1;

    private static readonly Regex NoText = new(@"^NO\.\s*(\d+)$", RegexOptions.IgnoreCase);
    private static readonly Regex RankText = new(@"RANK\s*(\d+)", RegexOptions.IgnoreCase);

    // ---- True ranks ---------------------------------------------------------------------------------
    // The owner, 2026-12-15: before running, Lauda's option 3 ("View the Master's Bestiary.") shows the real ranks;
    // keep the last scan as the source. Same window as the team's bestiary ([3, page] page, [5, i] hover, [6]
    // mouse off, [0] close), but its RANK isn't synced to a board. Every beast read goes into BeastRanks as is.
    private int session, scanRun = -1, scanStep, scanPage, scanIndex, scanLastNo = -1, scanRead;
    private DateTime scanAt, scanStarted = DateTime.MinValue;

    private bool TrueScan()
    {
        var nb = Get("XBMMonsterNotebook");
        if (nb == null)
        {
            // Not open (yet): give it 8 s, then go on without it.
            if (scanStep == 0 && (DateTime.UtcNow - scanStarted).TotalSeconds < 8) return true;
            if (scanStep > 0 || (DateTime.UtcNow - scanStarted).TotalSeconds >= 8)
            {
                if (scanStep < 4) Note(scanRead > 0 ? $"True ranks: {scanRead} read (bestiary closed early)." : "True ranks: the Master's Bestiary didn't open - going on with the ranks kept.");
                scanRun = session; scanStarted = DateTime.MinValue; config.Save();
            }
            return false;
        }
        if (DateTime.UtcNow < scanAt) return true;
        scanAt = DateTime.UtcNow.AddSeconds(0.35);
        switch (scanStep)
        {
            case 0: scanPage = 0; scanRead = 0; scanStep = 1; return true;
            case 1: Fire(nb, "XBMMonsterNotebook", new[] { 3, scanPage }); scanIndex = 0; scanLastNo = -1; scanStep = 2; scanAt = DateTime.UtcNow.AddSeconds(0.5); return true;
            case 2: Status = $"True ranks: reading page {scanPage + 1}"; Fire(nb, "XBMMonsterNotebook", new[] { 5, scanIndex }); scanStep = 3; return true;
            case 3:
            {
                var (no, name, rank) = ReadBookDetail();
                Fire(nb, "XBMMonsterNotebook", new[] { 6 });
                if (no > 0 && no != scanLastNo && name.Length > 0 && !name.Contains("???") && rank > 0)
                {
                    config.BeastRanks[name] = rank;
                    scanRead++;
                }
                scanLastNo = no;
                if (++scanIndex < 25) { scanStep = 2; return true; }
                if (scanPage == 0) { scanPage = 1; scanStep = 1; return true; }
                scanStep = 4;
                return true;
            }
            default:
                Note($"True ranks from the Master's Bestiary: {scanRead} beasts ({string.Join(", ", config.BeastRanks.OrderByDescending(kv => kv.Value).Take(8).Select(kv => $"{kv.Key} {kv.Value}"))}...).");
                config.Save();
                scanRun = session; scanStarted = DateTime.MinValue;
                Fire(nb, "XBMMonsterNotebook", new[] { 0 });
                return true;
        }
    }

    /// <summary>The bestiary's details panel: No., name and RANK of the beast under the mouse.</summary>
    private (int No, string Name, int Rank) ReadBookDetail()
    {
        var det = Get("XBMMonsterBookDetail");
        var texts = det == null ? new List<UiText>() : Texts(det);
        var noT = texts.FirstOrDefault(t => NoText.IsMatch(t.Text));
        var rank = texts.Select(t => RankText.Match(t.Text)).FirstOrDefault(m => m.Success);
        var rankNum = rank != null ? int.Parse(rank.Groups[1].Value)
            : texts.Where(t => t.Text.Equals("RANK", StringComparison.OrdinalIgnoreCase)).Select(r => texts.Where(n => Number.IsMatch(n.Text) && Math.Abs(n.Y - r.Y) < 6 && n.X > r.X).OrderBy(n => n.X).Select(n => int.Parse(n.Text)).FirstOrDefault()).FirstOrDefault();
        var no = noT.Text == null ? -1 : int.Parse(NoText.Match(noT.Text).Groups[1].Value);
        var name = noT.Text == null ? "" : texts.Where(t => Math.Abs(t.Y - noT.Y) < 8 && t.X > noT.X && !Number.IsMatch(t.Text)).OrderBy(t => t.X).Select(t => t.Text).FirstOrDefault() ?? "";
        return (no, name, rankNum);
    }

    private void Roster(AtkUnitBase* party)
    {
        var nb = Get("XBMMonsterNotebook");
        if ((DateTime.UtcNow - rosterAt).TotalSeconds < 0.35) return;
        rosterAt = DateTime.UtcNow;
        switch (rosterStep)
        {
            case 0: // open the bestiary
                Status = "Roster: opening the Master's Bestiary";
                book.Clear(); rosterToggles.Clear(); rosterPage = 0; rosterIndex = 0; rosterLastNo = -1; rosterPass = 0; rosterRetry = 0;
                if (nb == null) { Act(party, "XBMPetParty", "Roster: Master's Bestiary", 5); rosterAt = DateTime.UtcNow.AddSeconds(1); }
                rosterStep = 1;
                return;
            case 1: // page
                if (nb == null) { if (++rosterPass > 10) { Stop("the Master's Bestiary didn't open"); } return; }
                Fire(nb, "XBMMonsterNotebook", new[] { 3, rosterPage });
                rosterIndex = 0; rosterStep = 2; rosterAt = DateTime.UtcNow.AddSeconds(0.5);
                return;
            case 2: // hover the next beast
                if (nb == null) { Stop("the Master's Bestiary closed while reading it"); return; }
                Fire(nb, "XBMMonsterNotebook", new[] { 5, rosterIndex });
                rosterStep = 3;
                return;
            case 3: // read its details
            {
                var det = Get("XBMMonsterBookDetail");
                var texts = det == null ? new List<UiText>() : Texts(det);
                var noT = texts.FirstOrDefault(t => NoText.IsMatch(t.Text));
                var rank = texts.Select(t => RankText.Match(t.Text)).FirstOrDefault(m => m.Success);
                var rankNum = rank != null ? int.Parse(rank.Groups[1].Value)
                    : texts.Where(t => t.Text.Equals("RANK", StringComparison.OrdinalIgnoreCase)).Select(r => texts.Where(n => Number.IsMatch(n.Text) && Math.Abs(n.Y - r.Y) < 6 && n.X > r.X).OrderBy(n => n.X).Select(n => int.Parse(n.Text)).FirstOrDefault()).FirstOrDefault();
                var no = noT.Text == null ? -1 : int.Parse(NoText.Match(noT.Text).Groups[1].Value);
                var name = noT.Text == null ? "" : texts.Where(t => Math.Abs(t.Y - noT.Y) < 8 && t.X > noT.X && !Number.IsMatch(t.Text)).OrderBy(t => t.X).Select(t => t.Text).FirstOrDefault() ?? "";
                Fire(nb, "XBMMonsterNotebook", new[] { 6 }); // mouse off
                // An empty slot leaves the last beast's details up: the same No. again means nothing here.
                // "???" is a beast not captured yet (its details show the last beast's rank): not a roster pick.
                // 0.8.0 counted 6 of them among the strongest on the Third Board and filled only 10 of 14.
                if (no > 0 && no != rosterLastNo && book.All(b => b.No != no) && name.Length > 0 && !name.Contains("???"))
                {
                    // The bestiary shows ranks synced to the chosen board (Second Board: 10 for anything 10 or more).
                    // Below the cap a reading is the true rank; at the cap the beast is that or more, so the highest
                    // rank ever read stands (the Third Board read Cu Sith 15 where the Second shows 10).
                    var capNow = Math.Clamp(config.BoardNumber, 1, 5) * 5;
                    var known = config.BeastRanks.GetValueOrDefault(name);
                    config.BeastRanks[name] = rankNum < capNow ? rankNum : Math.Max(known, rankNum);
                    rankNum = config.BeastRanks[name];
                    book.Add(new BookBeast(rosterPage, rosterIndex, no, name, rankNum));
                    Plugin.Log.Information($"Beastmaster Helper board: bestiary page {rosterPage + 1} #{rosterIndex}: No. {no} {name} rank {rankNum}");
                }
                else if (rosterIndex == 0 && rosterPage == 0 && no <= 0) Plugin.Log.Information($"Beastmaster Helper board: bestiary details unread: {string.Join(" | ", texts.Select(t => $"{t.Text}@{t.X:0},{t.Y:0}"))}");
                rosterLastNo = no;
                rosterIndex++;
                if (rosterIndex < 25) { rosterStep = 2; return; }
                if (rosterPage == 0) { rosterPage = 1; rosterStep = 1; return; }
                rosterStep = 4;
                return;
            }
            case 4: // work out the roster
            {
                var members = Beasts(party).Select(b => b.Name).ToHashSet();
                var slots = RosterSlots(party);
                // The details panel sometimes sticks on one beast (11:45: "No. 6 Dodo" for every hover): read again once.
                if (book.Count < 3 && rosterRetry++ == 0) { Note($"Roster: only {book.Count} beasts read, reading again."); book.Clear(); rosterPage = 0; rosterLastNo = -1; rosterStep = 1; rosterAt = DateTime.UtcNow.AddSeconds(1); return; }
                if (book.Count < 3) { Stop($"couldn't read the bestiary ({book.Count} beasts read)"); return; }
                // Each board caps beast ranks: First 5, Second 10, Third 15, First Master's 20, Second Master's 25
                // (guides: "Second Board ... Rank 6-10, Third ... Rank 11-15"). The bestiary at Lauda shows ranks
                // synced to the chosen board, so a beast at the cap may be higher - either way it gains nothing here.
                // 0.17 didn't know: ~25 Second Board runs (2026-12-14 14:00 on) "levelled" beasts already at 10.
                // Ranks here are the true ones as far as known (see the read above). Above the board's sync a beast
                // still earns EXP, but less the further above it is (Icy Veins; the owner was right - 0.17.1 wrongly
                // treated the sync as a hard cap). So levelling takes the lowest true ranks, as many as fit beside
                // 5 carriers (the owner: 3-5 carry).
                config.Save();
                var cap = Math.Clamp(config.BoardNumber, 1, 5) * 5;
                var below = book.Where(b => b.Rank < cap).ToList();
                // The setting, not more: Max(setting, slots - 5) made it 7 levellers with the setting at 5 (the owner,
                // 2026-12-18: "I'm not sure why we had 7 to level when the setting was 5").
                var weak = config.BoardLevelBeasts ? Math.Clamp(config.BoardWeakCount, 0, slots - 3) : 0;
                // A board not yet cleared: no levelling - the strongest go in, to clear it first (2026-12-17, the
                // First Master's Board: 7 of 12 slots went to rank-16 levellers against a rank-20 sync; the Treant team
                // was three of them). Once its route is complete (a clear), levelling resumes there.
                if (!config.LearnedComplete.Contains(((uint)(1338 + config.BoardNumber)).ToString()) && config.BoardNumber >= 3) weak = 0;
                // Max rank is 25 (the owner, 2026-12-15). Levelling: a beast at 25 earns nothing, so it isn't carried - unless
                // the board needs its kinship and no beast below 25 has it (a Soulkin for an interrupt...). The
                // carriers are the strongest still below 25, so they earn too.
                const int MaxRank = 25;
                bool Maxed(BookBeast b) => config.BoardLevelBeasts && b.Rank >= MaxRank;
                // The guide's beasts for this board come first (you own them): they're the ones the fights want.
                var guideNames = config.BoardGuideRoster ? Elements.GuideBeasts((uint)(1338 + config.BoardNumber)).ToHashSet(StringComparer.OrdinalIgnoreCase) : new HashSet<string>();
                // And a beast of each kinship the board's fights want: the best-ranked, but below 25 when levelling.
                var mechanic = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var k in Elements.BoardKinships((uint)(1338 + config.BoardNumber)))
                    if (book.Where(b => Elements.Beasts.TryGetValue(b.Name, out var bi) && bi.Class == k)
                            .OrderBy(b => Maxed(b)).ThenByDescending(b => b.Rank).FirstOrDefault() is { } kb)
                        mechanic.Add(kb.Name);
                // And beasts a fight's mechanic needs by name: Buffalo's War Cry stuns the Ymir's Blanket Thunder
                // (2026-12-15: 11 casts, Buffalo never in the roster - the five carrier slots went to higher guide ranks).
                foreach (var n in Elements.MechanicBeasts((uint)(1338 + config.BoardNumber)))
                    if (book.Any(b => b.Name.Equals(n, StringComparison.OrdinalIgnoreCase))) mechanic.Add(n);
                guideNames.UnionWith(mechanic);
                // The guide's beasts you don't have (not captured, or a Kornago Gourd duty beast): said once per
                // roster pass, with where each comes from, so the gaps are in the log before the first run.
                var owned = book.Select(b => b.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var lacking = guideNames.Where(n => !owned.Contains(n)).OrderBy(n => n).ToList();
                if (lacking.Count > 0)
                    Note($"Roster: the guide's beasts for this board you don't have yet: {string.Join("; ", lacking.Select(n => $"{n} ({Elements.WhereToGet(n)})"))}. Their fights get the best of the rest.");
                // A rank-25 guide beast stays too: it's the fight's counter (Cu Sith for the Siren's piercing weakness
                // was left out 2026-12-15, and four runs ended at the Siren). A clear also scores - and earns - far more.
                var strong = book.Where(b => !Maxed(b) || guideNames.Contains(b.Name))
                    .OrderByDescending(b => guideNames.Contains(b.Name)).ThenByDescending(b => b.Rank).ThenBy(b => b.No).Take(slots - weak).ToList();
                // Every mechanic beast is carried: each one missing takes the place of the weakest carrier that isn't one.
                foreach (var m in book.Where(b => mechanic.Contains(b.Name) && !strong.Contains(b)).ToList())
                {
                    var drop = strong.LastOrDefault(b => !mechanic.Contains(b.Name));
                    if (drop == null) break;
                    strong[strong.IndexOf(drop)] = m;
                }
                var low = book.Except(strong).Where(b => !Maxed(b)).OrderBy(b => b.Rank).ThenBy(b => b.No).Take(weak).ToList();
                // Too few below 25 to fill the roster: max-rank beasts fill what's left (they still fight).
                if (strong.Count + low.Count < slots) strong.AddRange(book.Except(strong).Except(low).OrderByDescending(b => b.Rank).Take(slots - strong.Count - low.Count));
                var maxedOut = book.Count(b => Maxed(b) && !strong.Contains(b));
                rosterWanted = strong.Concat(low).Select(b => b.Name).ToHashSet();
                config.BoardLevellers = low.Select(b => b.Name).ToList();
                Note($"Roster ({slots}, rank cap {cap}): carrying {string.Join(", ", strong.Select(b => $"{b.Name} {b.Rank}"))}; levelling {string.Join(", ", low.Select(b => $"{b.Name} {b.Rank}"))}" +
                     $" ({below.Count} below this board's sync{(low.Any(b => b.Rank > cap) ? $"; some are above it and earn less EXP here - the next board levels them faster" : "")}" +
                     $"{(maxedOut > 0 ? $"; {maxedOut} at rank 25 left out" : "")}).");
                // Out first (frees slots), then in.
                foreach (var b in book.Where(b => members.Contains(b.Name) && !rosterWanted.Contains(b.Name))) rosterToggles.Add((b.Page, b.Index, b.Name, false));
                foreach (var b in book.Where(b => !members.Contains(b.Name) && rosterWanted.Contains(b.Name))) rosterToggles.Add((b.Page, b.Index, b.Name, true));
                rosterPage = -1;
                rosterStep = 5;
                return;
            }
            case 5: // toggle
            {
                if (nb == null) { Stop("the Master's Bestiary closed while changing the roster"); return; }
                if (rosterToggles.Count == 0) { rosterStep = 6; return; }
                var t = rosterToggles[0];
                if (t.Page != rosterPage) { Fire(nb, "XBMMonsterNotebook", new[] { 3, t.Page }); rosterPage = t.Page; rosterAt = DateTime.UtcNow.AddSeconds(0.4); return; }
                rosterToggles.RemoveAt(0);
                Note($"Roster: {(t.Add ? "adding" : "removing")} {t.Name}");
                Fire(nb, "XBMMonsterNotebook", new[] { 7, t.Index });
                return;
            }
            case 6: // close and check
                if (nb != null) { Fire(nb, "XBMMonsterNotebook", new[] { 0 }); rosterAt = DateTime.UtcNow.AddSeconds(1.2); return; }
                var now = Beasts(party).Select(b => b.Name).ToHashSet();
                var missing = rosterWanted.Where(n => !now.Contains(n)).ToList();
                var extra = now.Where(n => !rosterWanted.Contains(n)).ToList();
                if (missing.Count > 0 || extra.Count > 0)
                { Stop($"the roster didn't come out as planned (missing {string.Join(", ", missing)}; extra {string.Join(", ", extra)}): check it"); return; }
                Note("Roster set.");
                rosterRun = runsDone; rosterStep = 0;
                return;
        }
    }

    /// <summary>The roster's size from the team window's "12/12".</summary>
    private int RosterSlots(AtkUnitBase* party)
    {
        foreach (var t in Texts(party))
        {
            var m = HpText.Match(t.Text);
            if (m.Success && int.Parse(m.Groups[2].Value) is >= 3 and <= 20) return int.Parse(m.Groups[2].Value);
        }
        return config.BoardNumber switch { 5 => 15, 4 => 12, 3 => 14, 2 => 12, _ => 10 };
    }

    private static void LogRoster(AtkUnitBase* party)
    {
        foreach (var b in Beasts(party))
            Plugin.Log.Information($"Beastmaster Helper board: roster row {b.Row} {b.Name} lv {b.Level} {b.Hp}/{b.MaxHp} STR {b.Str} INT {b.Int}");
        foreach (var (i, t) in ListRows(party))
            Plugin.Log.Information($"Beastmaster Helper board: roster list row {i}: {string.Join(" | ", t.Select(x => $"{x.Text}@{x.X:0},{x.Y:0}"))}");
        var icons = new List<(uint Icon, float X, float Y, float W)>();
        Crucible.Images(&party->UldManager, icons, 0);
        Plugin.Log.Information($"Beastmaster Helper board: roster window icons {string.Join(" ", icons.Select(i => $"{i.Icon}@{i.X:0},{i.Y:0}/{i.W:0}"))}");
        Dump(party, "XBMPetParty (Lauda)");
    }

    /// <summary>The team window's question at its foot ("Feed the cornbread simular to whom?"), if any.</summary>
    private static string? PromptOf(AtkUnitBase* party)
        => Texts(party).Select(t => t.Text).FirstOrDefault(t => t.EndsWith("?") && t.Length > 12);

    /// <summary>
    /// Food or gear goes to one beast; the window greys out the ones that can't take it (the owner's cornbread:
    /// only Diremite and Worm were lit). A row can take it when its button is enabled; when every row reads
    /// enabled, the brightest name colour decides. Of those, the highest level (then most HP) gets it.
    /// </summary>
    private void GiveTo(AtkUnitBase* party, string prompt)
    {
        var beasts = Beasts(party);
        var states = RowStates(party);
        foreach (var st in states)
            Plugin.Log.Information($"Beastmaster Helper board: give row {st.Index} {st.Name}: enabled {st.Enabled}, name colour {st.Color:X8}, alpha {st.Alpha}");
        var ok = new HashSet<int>();
        if (states.Any(st => st.Enabled) && states.Any(st => !st.Enabled)) ok = states.Where(st => st.Enabled).Select(st => st.Index).ToHashSet();
        else if (states.Count > 0)
        {
            static int Bright(uint c) => (int)((c >> 24) & 0xFF) + (int)((c >> 16) & 0xFF) + (int)((c >> 8) & 0xFF);
            var top = states.Max(st => Bright(st.Color) * st.Alpha);
            var lit = states.Where(st => Bright(st.Color) * st.Alpha >= top - 30).ToList();
            if (lit.Count < states.Count) ok = lit.Select(st => st.Index).ToHashSet();
        }
        var pool = ok.Count > 0 ? beasts.Where(b => ok.Contains(b.Row)).ToList() : beasts;
        if (beasts.Count > 0) { knownRoster = beasts; NoteRosterHp(beasts); }
        // A feed says which classes eat it ("[Suitable for seedkin.]"): only those. The window greys out every
        // row the same, so 0.14 offered a Yellow Egg Simular (seedkin only) to all 14 beasts in turn.
        var food = CrucibleItems.Named(prompt);
        var classes = food == null ? null : CrucibleItems.FoodClasses(food);
        if (classes != null) pool = pool.Where(b => Elements.Beasts.TryGetValue(b.Name, out var bi) && classes.Contains(bi.Class)).ToList();
        // A beast won't eat the same food twice and has only a few food slots (the owner: "Your diremite desires variety
        // in its diet" - the runner fed it a second cornbread): not one that's had this item this board, and the
        // same question coming back means the last one turned it down.
        if (lastGive.Prompt == prompt && (DateTime.UtcNow - lastGive.At).TotalSeconds < 20) given.Add((lastGive.Beast, prompt));
        pool = pool.Where(b => !given.Contains((b.Name, prompt))).ToList();
        var who = pool.OrderByDescending(b => b.Level).ThenByDescending(b => b.MaxHp).FirstOrDefault();
        if (who == null)
        {
            if (food != null) uneatable.Add(food.Name); // not again this board: the shop moves on to the next offer
            Act(party, "XBMPetParty", $"{Short(prompt)}: no beast can take it{(classes != null ? $" (it's for {string.Join(", ", classes)})" : "")}, closing", -1);
            // [-1] doesn't close this picker: 2026-12-18 14:43 and 16:48 it stayed up and the runner asked again
            // every 6 s for minutes (the game reopens it after a feed, for another beast). Close the window itself,
            // as Escape does - back to the shop, which moves on.
            party->Close(true);
            lastAction = DateTime.UtcNow.AddSeconds(1.5);
            return;
        }
        given.Add((who.Name, prompt));
        lastGive = (prompt, who.Name, DateTime.UtcNow);
        Act(party, "XBMPetParty", $"{Short(prompt)} -> {who.Name} lv {who.Level} ({(ok.Count > 0 ? $"{ok.Count} could take it" : "couldn't tell who can take it")})", 1, who.Row);
    }

    /// <summary>
    /// An item's worth on this board: the general score, plus what the board's own fights reward. First
    /// Master's Board (Icy Veins): poison resistance makes the boss (Borgny the Venomous) much easier - an
    /// Angel Robe "trivializes" it.
    /// </summary>
    private static int BoardScore(CrucibleItems.Item it) => BoardScore(it.Name + " " + it.Description);

    private static int BoardScore(string text)
    {
        var s = CrucibleItems.Score(text);
        if (Plugin.ClientState.TerritoryType == 1342 && text.Contains("Poison Resistance", StringComparison.OrdinalIgnoreCase)) s += 40;
        // Second Master's Board: paralysis comes from four of its fights (Flauros, Mindflayer, Chimera, and Lauda's
        // Thunderbolt) - Icy Veins: "paralysis resistance helps against the last boss". [Estimate] same weight as
        // the First Master's poison resistance; the antiparalysis serum is the cure the fight helper drinks.
        if (Plugin.ClientState.TerritoryType == 1343 && (text.Contains("Paralysis Resistance", StringComparison.OrdinalIgnoreCase)
                                                         || text.Contains("Antiparalysis", StringComparison.OrdinalIgnoreCase))) s += 40;
        // Burst for the Treant's Sapling Piece (it must die within ~10 s of spawning): the damage items come first
        // in the shop and the treasure (the owner, 2026-12-18: "We should prioritize this"). Fangs score 12 on their own
        // and lost to every food.
        if (Plugin.ClientState.TerritoryType == 1342 && System.Text.RegularExpressions.Regex.IsMatch(text, @"^(Fang of|Vampiric Fang|Celestial Sand)")) s += 50;
        return s;
    }

    private readonly HashSet<(string Beast, string Prompt)> given = new();   // this board
    private readonly HashSet<string> uneatable = new();                     // feeds no beast here could take, this board
    private List<Beast> knownRoster = new();                                // the board's beasts, last read

    /// <summary>Each roster beast's HP % as the team window last showed it (the fight helper reads it to pick swaps).</summary>
    public static readonly Dictionary<string, double> RosterHp = new(StringComparer.OrdinalIgnoreCase);

    private static void NoteRosterHp(List<Beast> beasts)
    {
        foreach (var b in beasts) RosterHp[b.Name] = b.MaxHp == 0 ? 0 : b.Hp * 100.0 / b.MaxHp;
    }

    /// <summary>Whether someone in the roster can still eat this feed (its classes, and hasn't had it this board).</summary>
    private bool Edible(CrucibleItems.Item it)
    {
        if (it.Type != "Feed") return true;
        if (uneatable.Contains(it.Name)) return false;
        var classes = CrucibleItems.FoodClasses(it);
        if (classes == null || knownRoster.Count == 0) return true;
        return knownRoster.Any(b => b.Hp > 0 && Elements.Beasts.TryGetValue(b.Name, out var bi) && classes.Contains(bi.Class)
                                     && !given.Any(g => g.Beast == b.Name && CrucibleItems.Named(g.Prompt)?.Name == it.Name));
    }
    private (string Prompt, string Beast, DateTime At) lastGive;

    private readonly record struct RowState(int Index, string Name, bool Enabled, uint Color, int Alpha);

    private static List<RowState> RowStates(AtkUnitBase* a)
    {
        var result = new List<RowState>();
        for (var i = 0; i < a->UldManager.NodeListCount; i++)
        {
            var n = a->UldManager.NodeList[i];
            if (n == null || (int)n->Type < 1000) continue;
            var comp = ((AtkComponentNode*)n)->Component;
            if (comp == null || comp->GetComponentType() != ComponentType.List) continue;
            var list = (AtkComponentList*)comp;
            for (var r = 0; r < list->AllocatedItemRendererListLength; r++)
            {
                var renderer = list->ItemRendererList[r].AtkComponentListItemRenderer;
                if (renderer == null || renderer->ListItemIndex < 0) continue;
                var owner = ((AtkComponentBase*)renderer)->OwnerNode;
                var enabled = ((AtkComponentButton*)renderer)->IsEnabled;
                // The name: the longest non-number text; its colour and the row's alpha.
                var uld = &((AtkComponentBase*)renderer)->UldManager;
                string name = ""; uint color = 0;
                for (var k = 0; k < uld->NodeListCount; k++)
                {
                    var tn = uld->NodeList[k];
                    if (tn == null || tn->Type != NodeType.Text || !tn->IsVisible()) continue;
                    var ptr = *(nint*)&((AtkTextNode*)tn)->NodeText;
                    if (ptr == 0) continue;
                    var s = MemoryHelper.ReadSeStringNullTerminated(ptr).TextValue.Trim();
                    if (s.Length <= name.Length || Number.IsMatch(s) || HpText.IsMatch(s) || Labels.Contains(s)) continue;
                    name = s;
                    var c = ((AtkTextNode*)tn)->TextColor;
                    color = ((uint)c.R << 24) | ((uint)c.G << 16) | ((uint)c.B << 8) | c.A;
                }
                var alpha = owner == null ? 255 : owner->AtkResNode.Color.A;
                result.Add(new RowState(renderer->ListItemIndex, name, enabled, color, alpha));
            }
        }
        return result;
    }

    private void Campsite(AtkUnitBase* party)
    {
        var beasts = Beasts(party);
        // The camp's healing is split between you and the beasts you pick; pick none and you get a 90% self-heal
        // (Icy Veins). You carry the run - a KO ends it, a beast's doesn't - so beasts only once you're near full.
        // 2026-12-18 09:40 and 10:05 the camp split with two beasts and you left it short for the Gargoyle.
        var me = Plugin.ObjectTable.LocalPlayer;
        var myPct = me == null || me.MaxHp == 0 ? 100 : me.CurrentHp * 100.0 / me.MaxHp;
        var rest = myPct >= 85 ? beasts.Where(b => b.Hp > 0 && b.Hp < b.MaxHp).OrderBy(b => b.HpPct).Take(2).ToList() : new List<Beast>();
        Note($"Campsite ({myPct:0}% HP): resting you{(rest.Count > 0 ? " and " + string.Join(", ", rest.Select(b => $"{b.Name} {b.Hp}/{b.MaxHp}")) : "")}.");
        foreach (var b in rest) Queue("XBMPetParty", 1, b.Row);
        Queue("XBMPetParty", 3);
        lastAction = DateTime.UtcNow.AddSeconds(3);
    }

    private static readonly Regex HpText = new(@"^(\d+)\s*/\s*(\d+)$");
    private static readonly Regex Number = new(@"^\d+$");
    private static readonly HashSet<string> Labels = new() { "HP", "EXP", "STR", "INT", "PHY R", "MAG R", "CON" };

    /// <summary>
    /// The team window's rows: its list's item renderers (one per beast; the window's own node list only
    /// holds an empty row template). Each row: its list index (what [1, row] toggles), the name, HP ("574/574"),
    /// and the numbers on the HP line (STR, PHY R, CON) and the line below (INT, MAG R), left to right.
    /// </summary>
    private static List<Beast> Beasts(AtkUnitBase* party)
    {
        var result = new List<Beast>();
        foreach (var (index, texts) in ListRows(party))
        {
            var hp = texts.FirstOrDefault(t => HpText.IsMatch(t.Text));
            if (hp.Text == null) continue;
            var m = HpText.Match(hp.Text);
            var nameText = texts.FirstOrDefault(t => !Labels.Contains(t.Text) && !Number.IsMatch(t.Text) && !HpText.IsMatch(t.Text));
            var name = nameText.Text ?? $"row {index}";
            // The level is the number left of the name on its line ("5@2093,222 | Cu Sith@2131,222").
            var lv = nameText.Text == null ? null : texts.Where(t => Number.IsMatch(t.Text) && Math.Abs(t.Y - nameText.Y) < 4 && t.X < nameText.X)
                                                         .OrderByDescending(t => t.X).Select(t => t.Text).FirstOrDefault();
            var nums = texts.Where(t => Number.IsMatch(t.Text) && !(nameText.Text != null && Math.Abs(t.Y - nameText.Y) < 4 && t.X < nameText.X)).ToList();
            var line1 = nums.Where(n => Math.Abs(n.Y - hp.Y) < 6).OrderBy(n => n.X).ToList();
            var line2 = nums.Where(n => n.Y - hp.Y >= 6).OrderBy(n => n.X).ToList();
            // Positions not laid out yet: fall back to node order (STR first, INT second).
            int str = line1.Count > 0 ? int.Parse(line1[0].Text) : nums.Count > 0 ? int.Parse(nums[0].Text) : 0;
            int intl = line2.Count > 0 ? int.Parse(line2[0].Text) : nums.Count > 1 ? int.Parse(nums[1].Text) : 0;
            result.Add(new Beast(index, name, int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), str, intl, lv == null ? 0 : int.Parse(lv)));
        }
        return result;
    }

    /// <summary>Each list item renderer of a window's list components: (its list index, its texts).</summary>
    internal static List<(int Index, List<UiText> Texts)> ListRows(AtkUnitBase* a)
    {
        var rows = new List<(int, List<UiText>)>();
        for (var i = 0; i < a->UldManager.NodeListCount; i++)
        {
            var n = a->UldManager.NodeList[i];
            if (n == null || (int)n->Type < 1000) continue;
            var comp = ((AtkComponentNode*)n)->Component;
            if (comp == null || comp->GetComponentType() != ComponentType.List) continue;
            var list = (AtkComponentList*)comp;
            for (var r = 0; r < list->AllocatedItemRendererListLength; r++)
            {
                var renderer = list->ItemRendererList[r].AtkComponentListItemRenderer;
                if (renderer == null || renderer->ListItemIndex < 0) continue;
                var texts = new List<UiText>();
                Collect(&((AtkComponentBase*)renderer)->UldManager, texts, 0);
                if (texts.Count > 0) rows.Add((renderer->ListItemIndex, texts));
            }
        }
        return rows.OrderBy(r => r.Item1).ToList();
    }

    /// <summary>
    /// The enemies' resistance stars from the enemy panel: each enemy has a line of three star groups
    /// (Strength, Phys. Resistance, Constitution) and one of two (Intelligence, Mag. Resistance).
    /// </summary>
    private static (int Phys, int Mag) Resistances(AtkUnitBase* detail)
    {
        if (detail == null) return (0, 0);
        var stars = Texts(detail).Where(t => t.Text.Length > 0 && t.Text.All(c => c == '★')).ToList();
        int phys = 0, mag = 0;
        foreach (var line in stars.GroupBy(s => (int)MathF.Round(s.Y / 6f)))
        {
            var row = line.OrderBy(s => s.X).ToList();
            if (row.Count >= 3) phys += row[1].Text.Length;
            else if (row.Count == 2) mag += row[1].Text.Length;
        }
        return (phys, mag);
    }

    // ---- Treasure -------------------------------------------------------------------------------------

    /// <summary>
    /// The offers in a treasure or shop window: item icons left of its "Board Layout" panel (the panel on the
    /// right lists what you already hold - 0.6.x read those as offers and kept picking an Astral Wristlet you
    /// had, for 7 minutes), in reading order. Null while the icons are still loading (they read 0xFFFFFFFF at
    /// first, and 0.4-0.6 took card 1 / left the shop with nothing on that first read).
    /// </summary>
    private static List<(float X, float Y, CrucibleItems.Item Item)>? Offers(AtkUnitBase* a)
    {
        var icons = new List<(uint Icon, float X, float Y, float W)>();
        Crucible.Images(&a->UldManager, icons, 0);
        var panel = Texts(a).Where(t => t.Text == "Board Layout").Select(t => t.X).DefaultIfEmpty(float.MaxValue).Min();
        var left = icons.Where(i => i.X + i.W < panel - 10 && i.W >= 30).ToList();
        if (left.Count == 0 || left.All(i => i.Icon == uint.MaxValue || i.Icon == 0)) return null;
        return left.Select(i => (i.X, i.Y, Item: CrucibleItems.ByIcon(i.Icon, Array.Empty<uint>())))
                   .Where(c => c.Item != null)
                   .GroupBy(c => (MathF.Round(c.X / 8f), MathF.Round(c.Y / 8f))).Select(g => g.First())
                   .OrderBy(c => MathF.Round(c.Y / 20f)).ThenBy(c => c.X)
                   .Select(c => (c.X, c.Y, c.Item!)).ToList();
    }

    private DateTime treasureSince = DateTime.MinValue, treasureStart;
    private readonly HashSet<int> treasureTried = new();
    private readonly Dictionary<string, int> treasureMap = new();   // card -> the number the game knows it by
    private readonly HashSet<int> treasureMisses = new();
    private (string Want, int Index, int Card)? treasurePending;
    private string treasureKey = "";

    private void Treasure(AtkUnitBase* tr)
    {
        // A new treasure window when none has been seen for 10 s.
        if ((DateTime.UtcNow - treasureSince).TotalSeconds > 10) { treasureTried.Clear(); treasureStart = DateTime.UtcNow; }
        treasureSince = DateTime.UtcNow;
        var offers = Offers(tr);
        if (offers == null && (DateTime.UtcNow - treasureStart).TotalSeconds < 4) { Status = "Treasure: waiting for the cards to load"; return; }
        var cards = (offers ?? new()).Select(o => (o.X, o.Y, Item: (CrucibleItems.Item?)o.Item)).ToList();
        // New cards (a second pick from a Thief's Knife deals fresh ones): forget what was tried.
        var key = string.Join(",", cards.Select(c => c.Item!.Name));
        if (key != treasureKey) { treasureKey = key; treasureTried.Clear(); treasureMap.Clear(); treasureMisses.Clear(); }
        // A pick that didn't take (the window stayed up): try the next best. All tried: close it.
        if (cards.Count > 0 && treasureTried.Count >= cards.Count) { Act(tr, "XBMContentsTreasure", "Treasure: every card tried, closing", -1); return; }
        if (cards.Count > 0)
        {
            var pick = 0; var top = int.MinValue;
            for (var i = 0; i < cards.Count; i++)
            {
                // Food nobody in the roster can eat sinks below everything else.
                var sc = BoardScore(cards[i].Item!) - (Edible(cards[i].Item!) ? 0 : 1000);
                if (treasureTried.Count == 0) Plugin.Log.Information($"Beastmaster Helper board: treasure card {i + 1}: {cards[i].Item!.Name}: {Flat(cards[i].Item!.Description)} (score {sc})");
                if (!treasureTried.Contains(i) && sc > top) { top = sc; pick = i; }
            }
            // The game's card numbers don't follow reading order (09:05: card 2 brought up Mystic Boots, card 3
            // the Power Armlet - down the columns, not along the rows). Which number is which card is learned from
            // the "Choose the ...?" it asks (wrong card: No), so the wanted card is picked within a try or two.
            var want = cards[pick].Item!.Name;
            int idx;
            if (treasureMap.TryGetValue(want, out var known)) idx = known;
            else
            {
                var free = Enumerable.Range(0, cards.Count).Where(i => !treasureMap.ContainsValue(i)).ToList();
                idx = free.Contains(pick) && !treasureMisses.Contains(pick) ? pick : free.FirstOrDefault(i => !treasureMisses.Contains(i));
            }
            treasurePending = (want, idx, pick);
            Act(tr, "XBMContentsTreasure", $"Treasure: {want} (card {pick + 1}, asking for number {idx + 1})", 2, idx);
            return;
        }
        Plugin.Log.Information($"Beastmaster Helper board: treasure icons none loaded or none in the item table after 4 s; reading the card labels.");
        var texts = Texts(tr);
        // Each card has one type label ("Beast Gear" / "Crucible Item"); its text is below it in its column.
        var labels = texts.Where(t => t.Text is "Beast Gear" or "Crucible Item").OrderBy(t => MathF.Round(t.Y / 10f)).ThenBy(t => t.X).ToList();
        if (labels.Count == 0) { Act(tr, "XBMContentsTreasure", "Treasure: first card (couldn't read them)", 2, 0); Dump(tr, "XBMContentsTreasure"); return; }
        var midX = labels.Average(l => l.X);
        var best = 0; var bestScore = -1;
        for (var i = 0; i < labels.Count; i++)
        {
            var l = labels[i];
            var left = l.X <= midX;
            var below = labels.Where(o => (o.X <= midX) == left && o.Y > l.Y + 5).Select(o => o.Y).DefaultIfEmpty(float.MaxValue).Min();
            var body = string.Join(" ", texts.Where(t => t.Y >= l.Y && t.Y < below && (t.X <= midX + 60) == left).Select(t => t.Text));
            // The card shows the item's name; its effect is in the game's item table.
            var item = CrucibleItems.InText(body);
            var sc = item != null ? BoardScore(item) : BoardScore(body);
            var what = item == null ? "not in the item table" : $"{item.Name}: {Flat(item.Description)}";
            Plugin.Log.Information($"Beastmaster Helper board: treasure card {i + 1}: {Short(body)} -> {what} (score {sc})");
            if (sc > bestScore) { bestScore = sc; best = i; }
        }
        Act(tr, "XBMContentsTreasure", $"Treasure: card {best + 1}", 2, best);
    }

    // ---- Shop -----------------------------------------------------------------------------------------
    // Recorded (the owner, Second Board): [2, i] buys offer i; beast gear then opens the team window to pick who
    // wears it ([1, row]) and a Yes/No; [0] + Yes leaves. The offers are icons: named by the item table, in
    // reading order [Assumption: that's the order [2, i] counts]. Every offer and buy is logged.

    private readonly HashSet<int> shopTried = new();
    private readonly HashSet<string> shopBoughtNames = new();   // this board
    private int shopBought;
    private bool shopGearPending;
    private DateTime shopSince = DateTime.MinValue, shopPartySince = DateTime.MinValue, shopStart;

    private void Shop(AtkUnitBase* shop)
    {
        // A new visit when the shop hasn't been open for 10 s.
        if ((DateTime.UtcNow - shopSince).TotalSeconds > 10) { shopTried.Clear(); shopBought = 0; shopStart = DateTime.UtcNow; }
        shopSince = DateTime.UtcNow;

        // Gear bought: who wears it. The strongest beast (the highest level, then HP) - it fights the most.
        var party = Get("XBMPetParty");
        if (party == null) shopPartySince = DateTime.MinValue;
        else if (shopPartySince == DateTime.MinValue) shopPartySince = DateTime.UtcNow;
        if (party != null)
        {
            if ((DateTime.UtcNow - shopPartySince).TotalSeconds < 1.2) return; // rows fill in after a moment
            if (!Once("shopparty", 6)) return;
            // Gear counts once, when its wearer is picked; food counted when bought. 0.14 counted every give
            // attempt (the owner: "28 foods bought" - one food tried on beast after beast).
            if (shopGearPending) { shopBought++; shopGearPending = false; }
            GiveTo(party, PromptOf(party) ?? "gear");
            return;
        }

        var offerList = Offers(shop);
        if (offerList == null && (DateTime.UtcNow - shopStart).TotalSeconds < 4) { Status = "Shop: waiting for the offers to load"; return; }
        var offers = (offerList ?? new()).Select(o => (o.X, o.Y, Item: (CrucibleItems.Item?)o.Item)).ToList();
        if (Once("shoplog", 120))
        {
            for (var i = 0; i < offers.Count; i++)
                Plugin.Log.Information($"Beastmaster Helper board: shop offer {i}: {offers[i].Item!.Type} {offers[i].Item!.Name}: {Flat(offers[i].Item!.Description)} (score {BoardScore(offers[i].Item!)})");
            if (offers.Count == 0) Dump(shop, "XBMContentsItemShop");
        }

        if (config.BoardShop && shopBought < config.BoardShopMax)
        {
            // The best untried offer worth having (score 10+: no Feral potions, no loot-only items).
            // Food once a board: each beast eats a kind once, and few have room (the owner, 2026-12-11: the same
            // cornbread was bought and fed to the same diremite until it refused).
            // And only food someone in the roster can eat ("[Suitable for ...]"); the next best offer otherwise.
            var next = Enumerable.Range(0, offers.Count).Where(i => !shopTried.Contains(i) && !(offers[i].Item!.Type == "Feed" && shopBoughtNames.Contains(offers[i].Item!.Name)) && Edible(offers[i].Item!))
                                 .Select(i => (I: i, Sc: BoardScore(offers[i].Item!)))
                                 .Where(o => o.Sc >= 10).OrderByDescending(o => o.Sc).FirstOrDefault();
            if (next.Sc >= 10)
            {
                shopTried.Add(next.I);
                var it = offers[next.I].Item!;
                shopBoughtNames.Add(it.Name);
                if (it.Type != "Beast Gear") shopBought++;   // gear counts when its wearer is picked
                else shopGearPending = true;
                Act(shop, "XBMContentsItemShop", $"Shop: buying {it.Name} (offer {next.I}, score {next.Sc})", 2, next.I);
                lastAction = DateTime.UtcNow.AddSeconds(1.5);
                return;
            }
        }
        Act(shop, "XBMContentsItemShop", $"Shop: leaving ({shopBought} bought)", 0);
    }

    // ---- Walking --------------------------------------------------------------------------------------

    private void Walk(IBattleChara me, Vector2[] route, bool partial = false, bool builtIn = false)
    {
        var here = new Vector2(me.Position.X, me.Position.Z);
        if (here.X > -300) { Status = "Waiting to return to the board"; return; } // the arena is elsewhere in the zone
        // Where on the board are we? The space nearest you (0.17.29: by distance, not by row - a row can hold two
        // spaces of the route, the Second Master's space 1 and its move-2 shop). Started mid-board (or after a
        // reload): every space before it is done, and the one you stand on is done once its event has come and
        // gone (below). Never walk back to a space that's done.
        var row = 0;
        for (var i = 1; i < route.Length; i++) if (Vector2.Distance(route[i], here) < Vector2.Distance(route[row], here)) row = i;
        var onStart = here.Y > route[0].Y + 4; // the start platform, before the first space
        if (Space == -2) { Space = onStart ? -1 : row - 1; Note($"On the board at space {Space + 2}/{route.Length}."); }
        if (!onStart && row - 1 > Space && Vector2.Distance(route[row], here) < 2) Space = row - 1; // walked on past (by hand)
        var next = Space + 1;
        NextIsBoss = !partial && next == route.Length - 1;
        if (next >= route.Length) { Status = "Board done: waiting for the results"; return; }
        var target = route[next];
        // On a branch (x off the middle) going to another branch row: stay on your side, the sides aren't joined.
        // Built-in routes only (recorded with that assumption); a learned route is walked as it was walked.
        if (builtIn && Math.Abs(here.X - route[0].X) > 2 && Math.Abs(target.X - route[0].X) > 2 && Math.Sign(here.X - route[0].X) != Math.Sign(target.X - route[0].X))
            target = new Vector2(route[0].X - (target.X - route[0].X), target.Y);
        if (Vector2.Distance(here, target) < 1.2f)
        {
            travel.Stop();
            if (arrivedAtSpace != next) { arrivedAtSpace = next; arrivedAt = DateTime.UtcNow; }
            // Its event (window or fight) has come and gone: the space is done.
            if ((DateTime.UtcNow - arrivedAt).TotalSeconds > 3) { Space = next; NoteMove(next + 1, ""); Note($"Space {next + 1}/{route.Length} done."); }
            else Status = $"On space {next + 1}/{route.Length}";
            return;
        }
        Status = $"Walking to space {next + 1}/{route.Length}";
        // 0.17.30: a learned space you can't get to (2026-12-23: the saved route went diagonally from (-682, -54) to
        // (-700, -63), past the space at (-700, -54) - the walk stopped partway). 8 s without 0.3 y closer: the learned
        // route is cut back to the spaces done so far and the explorer finds the rest from here.
        var left = Vector2.Distance(here, target);
        var lastCall = walkLastCall; walkLastCall = DateTime.UtcNow;
        // Counted only while walking (not across a fight or a window), once vnavmesh has the board's mesh, and not
        // for the first walk from the start platform.
        if (walkTo != next || (DateTime.UtcNow - lastCall).TotalSeconds > 2 || !travel.NavReady) { walkTo = next; walkBest = left; walkBestAt = DateTime.UtcNow; }
        else if (left < walkBest - 0.3f) { walkBest = left; walkBestAt = DateTime.UtcNow; }
        else if (!builtIn && Space >= 0 && (DateTime.UtcNow - walkBestAt).TotalSeconds > 8)
        {
            RelearnFrom(Space, $"couldn't reach space {next + 1} at ({target.X:0.#}, {target.Y:0.#}): stuck at ({here.X:0.0}, {here.Y:0.0}), {left:0.0} y left");
            return;
        }
        if ((DateTime.UtcNow - lastAction).TotalSeconds > 1.5)
        {
            lastAction = DateTime.UtcNow;
            travel.Walk(new Vector3(target.X, me.Position.Y, target.Y));
        }
    }

    private int walkTo = -9;
    private DateTime walkLastCall = DateTime.MinValue;
    private float walkBest;
    private DateTime walkBestAt;

    /// <summary>Cut this board's learned route back to its first <paramref name="done"/>+1 spaces and explore on.</summary>
    private void RelearnFrom(int done, string why)
    {
        var key = Plugin.ClientState.TerritoryType.ToString();
        if (!config.LearnedRoutes.TryGetValue(key, out var list)) return;
        var keep = Math.Clamp(done + 1, 0, list.Count);
        var dropped = list.Skip(keep).Select(q => $"({q[0]}, {q[1]})").ToList();
        list.RemoveRange(keep, list.Count - keep);
        config.LearnedComplete.Remove(key);
        config.Save();
        learnCur = keep - 1; learnSerial++; walkTo = -9;
        travel.Stop();
        Note($"Route: {why}. Keeping the first {keep} space{(keep == 1 ? "" : "s")}, finding the rest again (dropped {string.Join(" ", dropped)}).");
    }

    // ---- Lauda ----------------------------------------------------------------------------------------

    private const uint CentralShroud = 148;

    /// <summary>Lauda's spot in world X/Z from her map coordinates and the zone map's scale and offset.</summary>
    private static Vector2 LaudaSpot()
    {
        float off(float m, float c, short o) => ((m - 1f) * c * 2048f / 41f - 1024f) / c - o;
        var map = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().GetRowOrDefault(CentralShroud)?.Map.ValueNullable;
        var c = map == null ? 1f : map.Value.SizeFactor / 100f;
        short ox = map?.OffsetX ?? 0, oy = map?.OffsetY ?? 0;
        return new Vector2(off(21.9f, c, ox), off(22.8f, c, oy));
    }

    // ---- Job ----------------------------------------------------------------------------------------
    // The owner, 2026-12-14: "I just tried to queue as a carpenter." Before anything at Lauda the runner puts on
    // your Beastmaster gearset (the first one in your list). Not the game's "Equip Recommended": it picks by
    // item level and would swap out the Beastmaster job gear, which carries Crucible bonuses (FFXIV Wiki, A
    // Beastmaster's Path: wear it inside "even if they have IL 130 gear"), and the Crucible syncs item level.
    private int jobTries;
    private DateTime jobAt = DateTime.MinValue;

    private bool EnsureBeastmaster(IBattleChara me)
    {
        if (me.ClassJob.RowId == CaptureRunner.BeastmasterJob) { jobTries = 0; return false; }
        if ((DateTime.UtcNow - jobAt).TotalSeconds < 3 || Plugin.Condition[ConditionFlag.InCombat] || Plugin.Condition[ConditionFlag.Casting]) return true;
        var gs = RaptureGearsetModule.Instance();
        if (gs == null) return true;
        var set = -1;
        for (var i = 0; i < 100 && set < 0; i++)
        {
            var e = gs->GetGearset(i);
            if (e != null && e->Flags.HasFlag(RaptureGearsetModule.GearsetFlag.Exists) && e->ClassJob == CaptureRunner.BeastmasterJob) set = i;
        }
        if (set < 0) { Stop("there's no Beastmaster gearset to switch to: save one (Character > Gear Set), then start again"); return true; }
        if (++jobTries > 3) { Stop($"gearset {set + 1} (Beastmaster) didn't equip after 3 tries: is its gear in your inventory?"); return true; }
        jobAt = DateTime.UtcNow;
        gs->EquipGearset(set);
        Note($"Switching to Beastmaster: gearset {set + 1}.");
        return true;
    }

    // ---- Repair -------------------------------------------------------------------------------------
    // The owner, 2026-12-15: repair checks. Before each run at Lauda: any equipped piece under CrucibleRepairBelow
    // (50%) is self-repaired - the game's "repair all equipped" (Dark Matter, and a crafter high enough for the
    // gear, as in the Repair window). Checked after: still low after 3 tries, the run stops at 0% (broken gear
    // gives nothing) and otherwise goes on with a warning.
    private bool repairAsked;
    private int repairTries;
    private DateTime repairAt = DateTime.MinValue;

    private static int LowestCondition(out string which)
    {
        which = "";
        var im = FFXIVClientStructs.FFXIV.Client.Game.InventoryManager.Instance();
        if (im == null) return 100;
        var lowest = 100;
        for (var i = 0; i < 14; i++)
        {
            var it = im->GetInventorySlot(FFXIVClientStructs.FFXIV.Client.Game.InventoryType.EquippedItems, i);
            if (it == null || it->ItemId == 0 || i == 13) continue; // 13: soul crystal
            var pct = it->Condition / 300;
            if (pct < lowest) { lowest = pct; which = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRowOrDefault(it->ItemId)?.Name.ExtractText() ?? $"#{it->ItemId}"; }
        }
        return lowest;
    }

    private bool EnsureRepaired()
    {
        var low = LowestCondition(out var which);
        if (low >= config.CrucibleRepairBelow) { repairTries = 0; repairAsked = false; return false; }
        if ((DateTime.UtcNow - repairAt).TotalSeconds < 4 || Plugin.Condition[ConditionFlag.InCombat] || Plugin.Condition[ConditionFlag.Casting]) return true;
        if (repairTries >= 3)
        {
            repairAsked = false;
            if (low == 0) { Stop($"{which} is broken (0%) and self-repair didn't work: Dark Matter, or a crafter high enough for it? Repair it, then start again"); return true; }
            if (repairTries == 3) { Note($"Couldn't self-repair ({which} at {low}%): Dark Matter, or a crafter high enough? Going on - repair soon."); repairTries++; }
            return false;
        }
        repairTries++;
        repairAt = DateTime.UtcNow;
        repairAsked = true;
        FFXIVClientStructs.FFXIV.Client.Game.RepairManager.Instance()->RepairEquipped(false);
        Note($"Repairing: {which} at {low}% (self-repair, try {repairTries}).");
        return true;
    }

    private void Lauda(IBattleChara me)
    {
        if (EnsureBeastmaster(me)) { Status = "Switching to Beastmaster"; return; }
        if (EnsureRepaired()) { Status = "Repairing gear"; return; }
        // The Lauda you can talk to: targetable, the nearest (the owner got "unable to execute" beside her - another
        // object by that name, or talking while mounted).
        if (Once("laudalog", 60))
            foreach (var o in Plugin.ObjectTable.Where(o => o.Name.TextValue == "Lauda"))
                Plugin.Log.Information($"Beastmaster Helper board: Lauda object {o.ObjectKind} base {o.BaseId} targetable {o.IsTargetable} at {Vector3.Distance(o.Position, me.Position):0.0} y; mounted {Travel.IsMounted()}");
        var lauda = Plugin.ObjectTable.Where(o => o.Name.TextValue == "Lauda" && o.IsTargetable)
                                      .OrderBy(o => Vector3.Distance(o.Position, me.Position)).FirstOrDefault();
        if (lauda == null)
        {
            if (travel.Busy) { Status = $"To Lauda: {travel.Status}"; return; }
            // Lauda: Central Shroud map (21.9, 22.8), by Bentbranch Meadows' aetheryte (FFXIV Wiki). 0.3-0.6 went
            // to world (20, 10) - about 55 yalms short - and only ever found her when the run began beside her.
            var spot = LaudaSpot();
            Status = $"Going to Lauda (Central Shroud {spot.X:0},{spot.Y:0}){(travel.Status.Length > 0 ? $": {travel.Status}" : "")}";
            lastAction = DateTime.UtcNow.AddSeconds(3);
            if (Plugin.ClientState.TerritoryType != CentralShroud || Vector2.Distance(new Vector2(me.Position.X, me.Position.Z), spot) > 15)
                travel.Go(CentralShroud, spot.X, spot.Y);
            return;
        }
        if (Vector3.Distance(lauda.Position, me.Position) > 4)
        {
            Status = "Walking to Lauda";
            if ((DateTime.UtcNow - lastAction).TotalSeconds > 1.5) { lastAction = DateTime.UtcNow; travel.Walk(lauda.Position); }
            return;
        }
        travel.Stop();
        if (Travel.IsMounted()) { Status = "Dismounting to talk to Lauda"; Travel.DoDismount(); lastAction = DateTime.UtcNow.AddSeconds(1.5); return; }
        Status = $"Talking to Lauda ({lauda.ObjectKind}, {Vector3.Distance(lauda.Position, me.Position):0.0} y)";
        lastAction = DateTime.UtcNow.AddSeconds(2);
        Plugin.TargetManager.Target = lauda;
        TargetSystem.Instance()->InteractWithObject((GameObjectStruct*)lauda.Address, true);
    }

    // ---- UI helpers -----------------------------------------------------------------------------------

    private readonly Dictionary<string, DateTime> onceAt = new();

    /// <summary>True the first time per <paramref name="seconds"/> (one team pick per battle window, ...).</summary>
    private bool Once(string key, double seconds)
    {
        if (onceAt.TryGetValue(key, out var t) && (DateTime.UtcNow - t).TotalSeconds < seconds) return false;
        onceAt[key] = DateTime.UtcNow;
        return true;
    }

    /// <summary>A window's text: its string values (prompts live there) and its text nodes.</summary>
    private static string AllText(AtkUnitBase* a)
    {
        var parts = new List<string>();
        for (var i = 0; i < a->AtkValuesCount && i < 40; i++)
        {
            var v = &a->AtkValues[i];
            if (!v->Type.ToString().Contains("String")) continue;
            var ptr = *(nint*)((byte*)v + 8);
            if (ptr != 0) parts.Add(MemoryHelper.ReadSeStringNullTerminated(ptr).TextValue);
        }
        parts.AddRange(Texts(a).Select(t => t.Text));
        return string.Join(" ", parts);
    }

    private static List<string> MenuEntries(AtkUnitBase* addon)
    {
        var result = new List<string>();
        var menu = &((AddonSelectString*)addon)->PopupMenu.PopupMenu;
        var names = (byte**)menu->EntryNames;
        for (var i = 0; i < menu->EntryCount; i++)
            result.Add(names[i] == null ? "" : MemoryHelper.ReadSeStringNullTerminated((nint)names[i]).TextValue);
        return result;
    }

    private static AtkUnitBase* Get(string name)
    {
        var mgr = RaptureAtkUnitManager.Instance();
        if (mgr == null) return null;
        var a = mgr->GetAddonByName(name);
        return a != null && a->IsVisible && a->UldManager.LoadedState == AtkLoadState.Loaded ? a : null;
    }

    private void Act(AtkUnitBase* a, string name, string what, params int[] args)
    {
        Note(what);
        Fire(a, name, args);
        lastAction = DateTime.UtcNow.AddSeconds(0.7);
    }

    private void Queue(string addon, params int[] args) => pending.Enqueue((addon, args));

    private void Fire(AtkUnitBase* a, string name, int[] args)
    {
        var values = stackalloc AtkValue[args.Length];
        for (var i = 0; i < args.Length; i++)
        {
            values[i] = default;
            values[i].Type = AtkValueType.Int;
            values[i].Int = args[i];
        }
        // The bestiary's hover events ([5, i], [6]) are 100 a roster: Debug only.
        if (name == "XBMMonsterNotebook" && args.Length > 0 && args[0] is 5 or 6) Plugin.Log.Debug($"Beastmaster Helper board: {name} [{string.Join(", ", args)}]");
        else Plugin.Log.Information($"Beastmaster Helper board: {name} [{string.Join(", ", args)}]");
        a->FireCallback((uint)args.Length, values, true);
        lastFire = DateTime.UtcNow;
    }

    internal readonly record struct UiText(string Text, float X, float Y);

    /// <summary>
    /// Every visible text node of a window with its place on screen: the window's node list, and inside each
    /// component (list rows, buttons) its own node list. Text that's empty or on a hidden node is left out.
    /// </summary>
    internal static List<UiText> Texts(AtkUnitBase* a)
    {
        var list = new List<UiText>();
        Collect(&a->UldManager, list, 0);
        return list;
    }

    internal static void CollectTexts(AtkUldManager* uld, List<UiText> list) => Collect(uld, list, 0);

    private static void Collect(AtkUldManager* uld, List<UiText> list, int depth)
    {
        if (uld == null || depth > 8) return;
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var n = uld->NodeList[i];
            if (n == null || !n->IsVisible()) continue;
            if (n->Type == NodeType.Text)
            {
                var ptr = *(nint*)&((AtkTextNode*)n)->NodeText;
                if (ptr == 0) continue;
                var s = MemoryHelper.ReadSeStringNullTerminated(ptr).TextValue.Trim();
                if (s.Length > 0) list.Add(new UiText(s, n->ScreenX, n->ScreenY));
            }
            else if ((int)n->Type >= 1000)
            {
                var comp = ((AtkComponentNode*)n)->Component;
                if (comp != null) Collect(&comp->UldManager, list, depth + 1);
            }
        }
    }

    private static void Dump(AtkUnitBase* a, string name)
    {
        Plugin.Log.Information($"Beastmaster Helper board: {name}: {a->UldManager.NodeListCount} nodes, {Texts(a).Count} texts");
        foreach (var t in Texts(a)) Plugin.Log.Information($"Beastmaster Helper board: {name} text ({t.X:0}, {t.Y:0}) {t.Text}");
    }

    private static string Flat(string s) => s.Replace('\n', ' ').Replace('\r', ' ');

    private static string Short(string s) => s.Length > 60 ? s[..60] + "…" : s;

    private void Note(string what)
    {
        Status = what;
        Plugin.Log.Information($"Beastmaster Helper board: {what}");
        if (config.ChatFeedback) Plugin.ChatGui.Print($"[Beastmaster Helper] {what}");
    }
}
