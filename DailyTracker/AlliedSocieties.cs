using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel.Sheets;

namespace DailyTracker;

/// <summary>One allied society, from game data: its daily (repeatable) quests and its other quests (rank-ups, story).</summary>
public sealed class Society
{
    public uint Id { get; init; }
    public string Name { get; init; } = "";
    public List<uint> Dailies { get; } = new();
    public List<uint> StoryQuests { get; } = new();
}

/// <summary>A society's state right now (refreshed every few seconds while the window is open).</summary>
public sealed class SocietyState
{
    public required Society Society { get; init; }
    public byte Rank { get; init; }
    public string RankName { get; init; } = "";
    public ushort Rep { get; init; }
    public ushort RepNeeded { get; init; }
    public int StoryDone { get; init; }
    public int DoneToday { get; init; }
    public List<uint> Accepted { get; init; } = new();
    /// <summary>Offered today and not done/accepted (Questionable's answer). Empty if Questionable isn't loaded.</summary>
    public List<uint> Ready { get; init; } = new();
    public bool Unlocked => Rank > 0;
    public bool Maxed => Unlocked && RepNeeded == 0;
}

public sealed unsafe class AlliedSocieties
{
    private readonly Configuration config;
    private readonly QuestionableIpc qst;
    private List<Society>? societies;
    private List<SocietyState> states = new();
    private DateTime refreshedAt = DateTime.MinValue;

    public string Status { get; private set; } = "";
    /// <summary>Changes class between dailies (set by the plugin after both are built).</summary>
    public ClassSwitcher? Switcher { get; set; }
    public BossModSwap? Swap { get; set; }

    public AlliedSocieties(Configuration config, QuestionableIpc qst)
    {
        this.config = config;
        this.qst = qst;
    }

    /// <summary>All societies with daily quests, in game order (A Realm Reborn first).</summary>
    public IReadOnlyList<Society> All => societies ??= Load();

    private static List<Society> Load()
    {
        var byId = new Dictionary<uint, Society>();
        var tribes = Plugin.DataManager.GetExcelSheet<BeastTribe>();
        foreach (var q in Plugin.DataManager.GetExcelSheet<Quest>())
        {
            var tribe = q.BeastTribe.RowId;
            if (tribe == 0 || q.Name.IsEmpty) continue;
            if (!byId.TryGetValue(tribe, out var s))
            {
                var name = tribes.GetRowOrDefault(tribe)?.Name.ExtractText() ?? $"Society {tribe}";
                byId[tribe] = s = new Society { Id = tribe, Name = Title(name) };
            }
            (q.IsRepeatable ? s.Dailies : s.StoryQuests).Add(q.RowId);
        }
        return byId.Values.Where(s => s.Dailies.Count > 0).OrderBy(s => s.Id).ToList();
    }

    private static string Title(string s) =>
        string.IsNullOrEmpty(s) ? s : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(s);

    /// <summary>Allowances left today (12 a day, shared by all societies).</summary>
    public static int AllowancesLeft()
    {
        var qm = QuestManager.Instance();
        return qm == null ? -1 : (int)qm->GetBeastTribeAllowance();
    }

    public IReadOnlyList<SocietyState> States(bool force = false)
    {
        if (force || (DateTime.UtcNow - refreshedAt).TotalSeconds > 3) Refresh();
        return states;
    }

    private void Refresh()
    {
        refreshedAt = DateTime.UtcNow;
        var ps = PlayerState.Instance();
        var qm = QuestManager.Instance();
        if (ps == null || qm == null || Plugin.ObjectTable.LocalPlayer == null) { states = new(); return; }
        var rankSheet = Plugin.DataManager.GetExcelSheet<BeastReputationRank>();
        var qstUp = qst.Available;
        var list = new List<SocietyState>();
        foreach (var s in All)
        {
            var id = (byte)s.Id;
            var rank = (byte)(ps->GetBeastTribeRank(id) & 0x7F);
            var accepted = s.Dailies.Where(q => qm->IsQuestAccepted((ushort)(q & 0xFFFF))).ToList();
            list.Add(new SocietyState
            {
                Society = s,
                Rank = rank,
                RankName = rank == 0 ? "Locked" : rankSheet.GetRowOrDefault(rank)?.Name.ExtractText() is { Length: > 0 } n ? n : $"Rank {rank}",
                Rep = rank == 0 ? (ushort)0 : ps->GetBeastTribeCurrentReputation(id),
                RepNeeded = rank == 0 ? (ushort)0 : ps->GetBeastTribeNeededReputation(id),
                StoryDone = s.StoryQuests.Count(q => QuestManager.IsQuestComplete(q)),
                DoneToday = s.Dailies.Count(q => qm->IsDailyQuestCompleted((ushort)(q & 0xFFFF))),
                Accepted = accepted,
                Ready = rank == 0 || !qstUp ? new() : s.Dailies.Where(q => !accepted.Contains(q) && qst.IsReadyToAccept(q)).ToList(),
            });
        }
        states = list;
    }

    /// <summary>
    /// For each ticked society: keep its accepted dailies, add today's offered ones up to
    /// <see cref="Configuration.PerSociety"/> (minus done/accepted) while allowances last,
    /// put them all on Questionable's priority list and start Questionable.
    /// </summary>
    public void QueueSelected()
    {
        if (!qst.Available) { Status = "Questionable isn't loaded."; return; }
        var left = AllowancesLeft();
        if (left < 0) { Status = "Log in first."; return; }
        var queue = new List<uint>();
        var summary = new List<string>();
        foreach (var st in States(force: true).Where(x => x.Unlocked && config.SelectedSocieties.Contains(x.Society.Id)))
        {
            var slots = Math.Max(0, config.PerSociety - st.DoneToday - st.Accepted.Count);
            var take = st.Ready.Take(Math.Min(slots, left)).ToList();
            left -= take.Count;
            queue.AddRange(st.Accepted);
            queue.AddRange(take);
            if (st.Accepted.Count + take.Count > 0) summary.Add($"{st.Society.Name} {st.Accepted.Count + take.Count}");
        }
        if (queue.Count == 0)
        {
            Status = config.SelectedSocieties.Count == 0
                ? "Tick at least one society."
                : "Nothing to queue: done for today, out of allowances, or no quests offered.";
            return;
        }
        if (config.SwitchClass)
        {
            // Quests your current class can take first, then grouped by class, so it switches as little as possible.
            var job = Plugin.ObjectTable.LocalPlayer?.ClassJob.RowId ?? 0;
            queue = queue.Select((q, i) => (q, i, jobs: ClassSwitcher.JobsFor(q)))
                .OrderBy(x => x.jobs.Contains(job) ? 0 : 1)
                .ThenBy(x => x.jobs.Length == 1 ? x.jobs[0] : 0)
                .ThenBy(x => x.i)
                .Select(x => x.q).ToList();
        }
        if (config.ClearQuestionablePriority) qst.ClearPriority();
        var added = queue.Count(qst.AddPriority);
        var started = Swap?.Begin(queue[0]) ?? qst.Start(queue[0]);
        Status = $"Queued {added} of {queue.Count} quests ({string.Join(", ", summary)})" +
                 (Swap?.Swapping == true ? "; Questionable starts once BossMod is swapped in." :
                  started ? "; Questionable started." : "; Questionable didn't start (open it to check).");
        Plugin.ChatGui.Print("[Daily Tracker] " + Status);
    }

    public static string QuestName(uint rowId) =>
        Plugin.DataManager.GetExcelSheet<Quest>().GetRowOrDefault(rowId)?.Name.ExtractText() ?? rowId.ToString();
}
