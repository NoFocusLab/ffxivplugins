using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using Lumina.Excel.Sheets;
using MaterialStash.Core;

namespace MaterialStash;

/// <summary>One piece of gear on you, and what the Gear tab suggests for it.</summary>
public sealed record GearRow(
    InventoryType Type, int Slot, uint Key, string Name, int Level, int ItemLevel, int Materia, bool Relic,
    GearAction Suggested, GearAction Action, long Value, string Why, List<string> Notes, List<GearAction> Choices)
{
    public uint ItemId => Key % 1_000_000;
    public bool InArmoury => !Tracker.Bags.Contains(Type);
}

/// <summary>
/// The Gear tab: old gear in your bags and armoury that isn't worth keeping on you. Lists it with a
/// suggestion each, and does only what you ticked and confirmed: takes the materia out, then
/// desynthesizes it, sells it, or puts it on a retainer or in the armoury. What may be touched is in
/// GearRule, and is checked again on the exact slot before every step.
/// </summary>
public sealed unsafe class GearCleanup : IDisposable
{
    private enum Phase { Idle, Prepare, Desynth, Bell, AtBell }
    private enum State { Waiting, NoRoom, Ready, Done, Skipped }

    private sealed class Job
    {
        public InventoryType Type;
        public int Slot;
        public uint Key;
        public GearAction Action;
        public string Name = "";
        public State State;
        public string Note = "";
        /// <summary>Where it was just sent; not confirmed there yet.</summary>
        public (InventoryType Type, int Slot)? MovingTo;
        public bool InArmoury => !Tracker.Bags.Contains(Type);
    }

    private static readonly InventoryType[] ArmouryTypes =
    {
        InventoryType.ArmoryMainHand, InventoryType.ArmoryOffHand, InventoryType.ArmoryHead, InventoryType.ArmoryBody,
        InventoryType.ArmoryHands, InventoryType.ArmoryLegs, InventoryType.ArmoryFeets, InventoryType.ArmoryEar,
        InventoryType.ArmoryNeck, InventoryType.ArmoryWrist, InventoryType.ArmoryRings,
    };
    private const int FullSpiritbond = 10000;
    /// <summary>Bag slots kept free: materia and desynthesis results need somewhere to land.</summary>
    private const int SpareSlots = 2;

    private readonly Plugin plugin;
    private Configuration C => plugin.Configuration;

    private readonly Dictionary<(InventoryType, int, uint), GearAction> picked = new();
    private readonly HashSet<(InventoryType, int, uint, GearAction)> approved = new();
    private DateTime scanned = DateTime.MinValue;

    private Phase phase = Phase.Idle;
    private DateTime next = DateTime.MinValue, jobStart = DateTime.MinValue, phaseStart = DateTime.MinValue;
    private List<Job> jobs = new();
    private Job? current;
    private int tries, doneBefore;

    public List<GearRow> Rows { get; private set; } = new();
    /// <summary>Why gear on you isn't in the list: reason -> pieces.</summary>
    public Dictionary<string, int> LeftOut { get; private set; } = new();
    public string Status { get; private set; } = "";
    public bool Busy => phase != Phase.Idle;

    public GearCleanup(Plugin plugin)
    {
        this.plugin = plugin;
        Plugin.Framework.Update += OnUpdate;
    }

    public void Dispose() => Plugin.Framework.Update -= OnUpdate;

    public static string Label(GearAction a) => a switch
    {
        GearAction.Keep => "Leave it",
        GearAction.TurnIn => "Turn in (Turn-In Manager)",
        GearAction.Retainer => "Put on a retainer",
        GearAction.Armoury => "Put in the armoury",
        GearAction.Desynth => "Desynthesize",
        GearAction.Sell => "Sell (retainer vendors it)",
        GearAction.Market => "Sell on the market",
        _ => a.ToString(),
    };

    // ================================================================ reading

    /// <summary>
    /// Item ids (NQ) used by any gearset; null if none could be read, which blocks everything rather than
    /// treating every piece as unused.
    /// </summary>
    private static HashSet<uint>? GearsetItems()
    {
        var gs = RaptureGearsetModule.Instance();
        if (gs == null) return null;
        var ids = new HashSet<uint>();
        for (var i = 0; i < 100; i++)
        {
            var entry = gs->GetGearset(i);
            if (entry == null || !entry->Flags.HasFlag(RaptureGearsetModule.GearsetFlag.Exists)) continue;
            foreach (var item in entry->Items)
                if (item.ItemId != 0) ids.Add(item.ItemId % 1_000_000);
        }
        return ids.Count == 0 ? null : ids;
    }

    private static InventoryItem* At(InventoryType type, int slot)
    {
        var im = InventoryManager.Instance();
        var c = im == null ? null : im->GetInventoryContainer(type);
        return c == null || !c->IsLoaded || slot >= c->Size ? null : c->GetInventorySlot(slot);
    }

    /// <summary>Item id incl. HQ offset; 0 for an empty slot, uint.MaxValue if the slot can't be read.</summary>
    private static uint KeyAt(InventoryType type, int slot)
    {
        var s = At(type, slot);
        if (s == null) return uint.MaxValue;
        return s->ItemId == 0 ? 0 : s->ItemId + (s->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality) ? 1_000_000u : 0u);
    }

    private static int MateriaIn(InventoryItem* s)
    {
        var n = 0;
        for (var i = 0; i < 5; i++) if (s->Materia[i] != 0) n++;
        return n;
    }

    private GearFacts Facts(InventoryItem* s, Item r, HashSet<uint>? sets) => new(
        r.Rarity, r.EquipSlotCategory.RowId, r.LevelEquip, (int)r.LevelItem.RowId, sets?.Contains(r.RowId), C.KeepOnMe.Contains(r.RowId), MateriaIn(s));

    /// <summary>Read the slot again: is it still this piece, and may this be done to it? Null = go ahead.</summary>
    private string? Guard(InventoryType type, int slot, uint key, GearAction action, bool ignoreMateria = false)
    {
        if (KeyAt(type, slot) != key) return "it moved";
        if (Row(key) is not { } r) return "unknown item";
        var f = Facts(At(type, slot), r, GearsetItems());
        return GearRule.Blocked(action, ignoreMateria ? f with { Materia = 0 } : f, C.GearMaxLevel, C.GearMaxItemLevel);
    }

    private static Item? Row(uint key) => Plugin.DataManager.GetExcelSheet<Item>().GetRowOrDefault(key % 1_000_000);

    private static InventoryType? ArmouryFor(uint equipSlotCategory)
    {
        if (Plugin.DataManager.GetExcelSheet<EquipSlotCategory>().GetRowOrDefault(equipSlotCategory) is not { } c) return null;
        if (c.MainHand == 1) return InventoryType.ArmoryMainHand;
        if (c.OffHand == 1) return InventoryType.ArmoryOffHand;
        if (c.Head == 1) return InventoryType.ArmoryHead;
        if (c.Body == 1) return InventoryType.ArmoryBody;
        if (c.Gloves == 1) return InventoryType.ArmoryHands;
        if (c.Legs == 1) return InventoryType.ArmoryLegs;
        if (c.Feet == 1) return InventoryType.ArmoryFeets;
        if (c.Ears == 1) return InventoryType.ArmoryEar;
        if (c.Neck == 1) return InventoryType.ArmoryNeck;
        if (c.Wrists == 1) return InventoryType.ArmoryWrist;
        if (c.FingerL == 1 || c.FingerR == 1) return InventoryType.ArmoryRings;
        return null;
    }

    private static int? EmptySlot(InventoryType type)
    {
        var im = InventoryManager.Instance();
        var c = im == null ? null : im->GetInventoryContainer(type);
        if (c == null || !c->IsLoaded) return null;
        for (var i = 0; i < c->Size; i++)
            if (c->GetInventorySlot(i) is var s && s != null && s->ItemId == 0) return i;
        return null;
    }

    private static (InventoryType Type, int Slot)? EmptyBagSlot()
    {
        foreach (var t in Tracker.Bags)
            if (EmptySlot(t) is { } i) return (t, i);
        return null;
    }

    private static int FreeBagSlots()
    {
        var im = InventoryManager.Instance();
        return im == null ? 0 : (int)im->GetEmptySlotsInBag();
    }

    // ================================================================ the list

    /// <summary>Rebuild the list if it's older than a few seconds (or now, if forced).</summary>
    public void Refresh(CharacterData me, bool force = false)
    {
        if (Busy || !force && (DateTime.UtcNow - scanned).TotalSeconds < 3) return;
        scanned = DateTime.UtcNow;
        var rows = new List<GearRow>();
        var leftOut = new Dictionary<string, int>();
        var sets = GearsetItems();
        var ask = new HashSet<uint>();
        foreach (var type in C.GearArmoury ? Tracker.Bags.Concat(ArmouryTypes) : Tracker.Bags)
            foreach (var st in Tracker.Stacks(new[] { type }))
            {
                if (Row(st.ItemId) is not { } r || r.EquipSlotCategory.RowId == 0 || Tracker.Collectable(st.Type, st.Slot)) continue;
                var slot = At(st.Type, st.Slot);
                var f = Facts(slot, r, sets);
                if (GearRule.LeftOut(f, C.GearMaxLevel, C.GearMaxItemLevel) is { } why) { leftOut[why] = leftOut.GetValueOrDefault(why) + 1; continue; }
                rows.Add(Judge(st, r, f, me, slot->SpiritbondOrCollectability, ask));
            }
        if (ask.Count > 0) plugin.Market.Request(ask, Selling.HomeWorld(), Math.Max(10, C.PriceRefreshMinutes));

        // A tick stands only for the same piece, in the same slot, with the same action.
        approved.IntersectWith(rows.Where(r => r.Action is not (GearAction.Keep or GearAction.TurnIn)).Select(Id));
        var here = rows.Select(r => (r.Type, r.Slot, r.Key)).ToHashSet();
        foreach (var gone in picked.Keys.Where(k => !here.Contains(k)).ToList()) picked.Remove(gone);
        Rows = rows;
        LeftOut = leftOut;
    }

    private GearRow Judge(Tracker.Stack st, Item r, GearFacts f, CharacterData me, int spiritbond, HashSet<uint> ask)
    {
        var bound = spiritbond > 0;
        var line = plugin.Cleanup.JudgeGear(st.ItemId, me, bound, ask);
        var inArmoury = !Tracker.Bags.Contains(st.Type);
        var choices = new List<GearAction> { GearAction.Keep };
        if (GearRule.CanTurnIn(f.Rarity)) choices.Add(GearAction.TurnIn);
        choices.Add(GearAction.Retainer);
        if (!inArmoury && ArmouryFor(f.EquipSlotCategory) != null) choices.Add(GearAction.Armoury);
        if (!f.Relic)
        {
            if (Cleanup.CanDesynth(r.RowId, out _)) choices.Add(GearAction.Desynth);
            if (r.PriceLow > 0) choices.Add(GearAction.Sell);
            if (!bound && r.ItemSearchCategory.RowId != 0 && !r.IsUntradable) choices.Add(GearAction.Market);
        }

        var notes = line?.Notes.ToList() ?? new List<string>();
        if (spiritbond >= FullSpiritbond) notes.Add("100% spiritbond: Extract Materia on it first, or that materia is lost");
        var (suggested, why) = Suggest();
        if (!choices.Contains(suggested)) (suggested, why) = (GearAction.Keep, $"can't do \"{Label(suggested)}\" with this one: your call");
        var action = picked.TryGetValue((st.Type, st.Slot, st.ItemId), out var mine) && choices.Contains(mine) ? mine : suggested;
        var name = r.Name.ExtractText() + (st.ItemId >= 1_000_000 ? " (HQ)" : "");
        return new GearRow(st.Type, st.Slot, st.ItemId, name, f.Level, f.ItemLevel, f.Materia, f.Relic, suggested, action, line?.Value ?? 0, why, notes, choices);

        (GearAction, string) Suggest()
        {
            if (f.Relic)
            {
                if (C.GearRelics == GearAction.Armoury && inArmoury) return (GearAction.Keep, "relic, already in the armoury");
                return C.GearRelics is GearAction.Retainer or GearAction.Armoury ? (C.GearRelics, "relic: stored, never sold or desynthesized") : (GearAction.Keep, "relic");
            }
            if (GearRule.CanTurnIn(f.Rarity)) return (GearAction.TurnIn, "green/blue: worth seals at your Grand Company");
            if (line == null) return (GearAction.Keep, "unknown item");
            if (line.Auto == Verdict.Dresser && (C.GearDo == GearAction.Keep || GearRule.Destroys(C.GearDo))) return (GearAction.Keep, line.Why);
            switch (C.GearDo)
            {
                case GearAction.Armoury when inArmoury: return (GearAction.Keep, "already in the armoury");
                case GearAction.Desynth or GearAction.Sell or GearAction.Retainer or GearAction.Armoury: return (C.GearDo, "your setting");
            }
            return line.Auto switch
            {
                Verdict.Market => (GearAction.Market, line.Why),
                Verdict.Vendor => (GearAction.Sell, line.Why),
                Verdict.Desynth when choices.Contains(GearAction.Desynth) => (GearAction.Desynth, line.Why),
                Verdict.Desynth when r.PriceLow > 0 => (GearAction.Sell, $"vendor pays {r.PriceLow:N0} (you can't desynthesize it yet)"),
                _ => (GearAction.Keep, line.Why),
            };
        }
    }

    private static (InventoryType, int, uint, GearAction) Id(GearRow r) => (r.Type, r.Slot, r.Key, r.Action);

    public bool Approved(GearRow r) => approved.Contains(Id(r));

    public void Approve(GearRow r, bool on)
    {
        if (on && r.Action is not (GearAction.Keep or GearAction.TurnIn)) approved.Add(Id(r)); else approved.Remove(Id(r));
    }

    /// <summary>Your choice for this piece instead of the suggestion. It needs a new tick.</summary>
    public void Pick(GearRow r, GearAction a)
    {
        if (!r.Choices.Contains(a)) return;
        approved.Remove(Id(r));
        if (a == r.Suggested) picked.Remove((r.Type, r.Slot, r.Key)); else picked[(r.Type, r.Slot, r.Key)] = a;
    }

    public List<GearRow> ApprovedRows() => Rows.Where(Approved).ToList();

    // ================================================================ the run

    /// <summary>Why a run can't start right now, or null if it can.</summary>
    public string? CantStart()
    {
        if (Busy) return "Already running.";
        if (Plugin.ObjectTable.LocalPlayer == null) return "Not logged in.";
        if (Plugin.Condition[ConditionFlag.InCombat] || Plugin.Condition[ConditionFlag.BoundByDuty]) return "Not in combat or a duty.";
        if (plugin.Runner.Busy || plugin.Cleanup.Desynthing || plugin.Cleanup.Using || plugin.Cleanup.Restoring || plugin.Bell.Busy || plugin.Saddle.Busy ||
            plugin.Wardrobe.Busy || plugin.Storeroom.Busy || plugin.Scrips.Busy || plugin.TurnIns.Busy || plugin.AfterAr.Busy || plugin.IceBreak.Active)
            return "Material Stash is doing something else.";
        if (plugin.AutoRetainer.IsBusy) return "AutoRetainer is busy: press again when it's done.";
        if (FreeBagSlots() <= SpareSlots) return $"Free up some bag slots first (more than {SpareSlots}).";
        return null;
    }

    /// <summary>Do what was confirmed: exactly these rows.</summary>
    public void Start(IReadOnlyCollection<GearRow> rows)
    {
        if (CantStart() is { } why) { Status = why; return; }
        jobs = rows.Where(Approved).Select(r => new Job { Type = r.Type, Slot = r.Slot, Key = r.Key, Action = r.Action, Name = r.Name }).ToList();
        approved.Clear();
        if (jobs.Count == 0) { Status = "Nothing ticked."; return; }
        Plugin.Log.Info($"Gear: starting. {string.Join("; ", jobs.Select(j => $"{j.Name} {j.Type}/{j.Slot} -> {j.Action}"))}");
        current = null;
        doneBefore = 0;
        Set(Phase.Prepare);
    }

    public void Stop(string why = "Stopped.")
    {
        if (!Busy) return;
        var was = phase;
        phase = Phase.Idle;
        if (was == Phase.Desynth) plugin.Cleanup.StopAll();
        if (was == Phase.Bell && plugin.Bell.Busy) plugin.Bell.Stop();
        if (was == Phase.AtBell) plugin.Runner.Stop();
        CloseItemWindows();
        Finish(why);
    }

    private void Set(Phase p)
    {
        phase = p;
        tries = 0;
        phaseStart = DateTime.UtcNow;
        next = DateTime.UtcNow.AddSeconds(0.4);
    }

    private void Finish(string? why = null)
    {
        phase = Phase.Idle;
        current = null;
        scanned = DateTime.MinValue;
        var done = jobs.Where(j => j.State == State.Done).GroupBy(j => j.Action).Select(g => $"{g.Count()} {Past(g.Key)}").ToList();
        var left = jobs.Where(j => j.State != State.Done).ToList();
        Status = (why == null ? "" : why + " ") + "Gear: " + (done.Count > 0 ? string.Join(", ", done) : "nothing done") + "." +
                 (left.Count > 0 ? $" Not done: {string.Join("; ", left.Take(6).Select(j => j.Name + (j.Note.Length > 0 ? $" ({j.Note})" : "")))}{(left.Count > 6 ? $" and {left.Count - 6} more" : "")}." : "");
        foreach (var j in jobs) Plugin.Log.Info($"Gear: {j.Name} -> {j.Action}: {j.State} {j.Note}");
        Plugin.ChatGui.Print($"[Stash] {Status}");
    }

    private static string Past(GearAction a) => a switch
    {
        GearAction.Retainer => "put on retainers",
        GearAction.Armoury => "put in the armoury",
        GearAction.Desynth => "desynthesized",
        GearAction.Sell => "sold to the vendor",
        GearAction.Market => "listed on the market",
        _ => "left",
    };

    private void OnUpdate(IFramework framework)
    {
        if (!Busy || DateTime.UtcNow < next) return;
        next = DateTime.UtcNow.AddSeconds(0.5);
        try
        {
            if (Plugin.Condition[ConditionFlag.InCombat] || Plugin.Condition[ConditionFlag.BoundByDuty] || Plugin.ObjectTable.LocalPlayer == null)
            {
                Stop("Stopped (combat, duty or logout).");
                return;
            }
            switch (phase)
            {
                case Phase.Prepare: TickPrepare(); break;
                case Phase.Desynth: TickDesynth(); break;
                case Phase.Bell: TickBell(); break;
                case Phase.AtBell: TickAtBell(); break;
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Material Stash: gear run failed");
            Stop("Error (see /xllog).");
        }
    }

    // ---------------------------------------------------------------- 1. into the bags, materia out, armoury

    private void TickPrepare()
    {
        if (current == null)
        {
            current = jobs.FirstOrDefault(j => j.State == State.Waiting);
            if (current == null) { AfterPrepare(); return; }
            tries = 0;
            jobStart = DateTime.UtcNow;
            Status = $"Gear: {current.Name}...";
        }
        var j = current;
        if ((DateTime.UtcNow - jobStart).TotalSeconds > 60) { Skip(j, "took too long"); return; }

        if (j.MovingTo is { } to)
        {
            if (KeyAt(j.Type, j.Slot) == 0 && KeyAt(to.Type, to.Slot) == j.Key)
            {
                (j.Type, j.Slot) = to;
                j.MovingTo = null;
                tries = 0;
                if (j.Action == GearAction.Armoury && j.InArmoury) { j.State = State.Done; current = null; }
            }
            else if (++tries > 8) Skip(j, "the game didn't move it");
            return;
        }

        if (Guard(j.Type, j.Slot, j.Key, j.Action, ignoreMateria: true) is { } no) { Skip(j, no); return; }
        var facts = Facts(At(j.Type, j.Slot), Row(j.Key)!.Value, GearsetItems());
        var materia = GearRule.TakeMateriaOut(j.Action, facts);

        // Everything but the retainer steps needs the bell closed.
        if ((materia || j.InArmoury || j.Action == GearAction.Armoury) && !BellClosed()) return;

        if (j.InArmoury)
        {
            if (FreeBagSlots() <= SpareSlots || EmptyBagSlot() is not { } bag) { NoRoom(j); return; }
            Move(j, bag);
            return;
        }
        if (materia) { TakeMateria(j, facts.Materia); return; }
        if (j.Action == GearAction.Armoury)
        {
            if (ArmouryFor(facts.EquipSlotCategory) is not { } type) { Skip(j, "no armoury section for it"); return; }
            if (EmptySlot(type) is not { } free) { Skip(j, "that armoury section is full"); return; }
            Move(j, (type, free));
            return;
        }
        j.State = State.Ready;
        current = null;
    }

    private void Move(Job j, (InventoryType Type, int Slot) to)
    {
        InventoryManager.Instance()->MoveItemSlot(j.Type, (ushort)j.Slot, to.Type, (ushort)to.Slot, true);
        j.MovingTo = to;
        tries = 0;
    }

    private void Skip(Job j, string why)
    {
        CloseItemWindows();
        j.State = State.Skipped;
        j.Note = why;
        current = null;
    }

    private void NoRoom(Job j)
    {
        CloseItemWindows();
        j.State = State.NoRoom;
        j.Note = "bags full";
        current = null;
    }

    private static void CloseItemWindows()
    {
        GameUi.Close("MateriaRetrieveDialog");
        GameUi.Close("ContextMenu");
    }

    /// <summary>Close the retainer list and wait until the bell lets go. True once it has.</summary>
    private static bool BellClosed()
    {
        if (GameUi.Get("Talk") is var talk && talk != null) { GameUi.ClickTalk(talk); return false; }
        foreach (var n in new[] { "RetainerList", "SelectString" })
            if (GameUi.Get(n) is var w && w != null) { w->Close(true); return false; }
        return !Plugin.Condition[ConditionFlag.OccupiedSummoningBell];
    }

    /// <summary>
    /// One materia per round: the item's own "Retrieve Materia", then Begin (Turn-In Manager's steps).
    /// The piece goes on only once the game shows no materia left in it.
    /// </summary>
    private void TakeMateria(Job j, int left)
    {
        if (FreeBagSlots() < 1) { NoRoom(j); return; }
        Status = $"Gear: taking materia out of {j.Name} ({left} left)...";
        var dialog = GameUi.Get("MateriaRetrieveDialog");
        if (dialog != null)
        {
            var begin = dialog->GetComponentButtonById(17);
            if (begin == null || !begin->IsEnabled)
            {
                if (++tries > 10) { GameUi.Dump("MateriaRetrieveDialog"); Skip(j, "couldn't take its materia out"); }
                return;
            }
            GameUi.ClickButton(dialog, begin);
            tries = 0;
            jobStart = DateTime.UtcNow;
            next = DateTime.UtcNow.AddSeconds(3); // the retrieval animation
            return;
        }
        if (Plugin.Condition[ConditionFlag.Occupied39] || Plugin.Condition[ConditionFlag.Occupied]) return;
        var menu = GameUi.Get("ContextMenu");
        if (menu != null)
        {
            var index = -1;
            for (var i = 7; i < menu->AtkValuesCount && index < 0; i++)
                if (GameUi.Str(menu, i).Contains("Retrieve Materia", StringComparison.OrdinalIgnoreCase)) index = i - 8;
            if (index < 0) { GameUi.Dump("ContextMenu", $"gear: no Retrieve Materia for {j.Name}"); Skip(j, "no Retrieve Materia option"); return; }
            GameUi.Fire(menu, 0, index, 0);
            next = DateTime.UtcNow.AddSeconds(1.2);
            return;
        }
        if (++tries > 10) { Skip(j, "couldn't take its materia out"); return; }
        AgentInventoryContext.Instance()->OpenForItemSlot(j.Type, j.Slot, 0, BagWindow());
        next = DateTime.UtcNow.AddSeconds(1);
    }

    /// <summary>The inventory window (opened if needed): the item menu has to belong to one.</summary>
    private static uint BagWindow()
    {
        foreach (var n in new[] { "InventoryLarge", "Inventory", "InventoryExpansion" })
            if (GameUi.Get(n) is var a && a != null) return a->Id;
        AgentModule.Instance()->GetAgentByInternalId(AgentId.Inventory)->Show();
        foreach (var n in new[] { "InventoryLarge", "Inventory", "InventoryExpansion" })
            if (GameUi.Get(n) is var a && a != null) return a->Id;
        return 0;
    }

    private void AfterPrepare()
    {
        var desynth = jobs.Where(j => j.State == State.Ready && j.Action == GearAction.Desynth).ToList();
        if (desynth.Count > 0)
        {
            plugin.Cleanup.StartDesynth(desynth.Select(j => new Tracker.Stack(j.Type, j.Slot, j.Key, 1)).ToList(),
                s => Guard(s.Type, s.Slot, s.ItemId, GearAction.Desynth));
            Status = "Gear: desynthesizing...";
            Set(Phase.Desynth);
            return;
        }
        if (jobs.Any(j => j.State == State.Ready)) { Set(Phase.Bell); return; }
        // Pieces that waited for room: again, as long as the last round got something done.
        var done = jobs.Count(j => j.State == State.Done);
        if (done > doneBefore && jobs.Any(j => j.State == State.NoRoom))
        {
            doneBefore = done;
            foreach (var j in jobs.Where(j => j.State == State.NoRoom)) { j.State = State.Waiting; j.Note = ""; }
            return;
        }
        Finish();
    }

    // ---------------------------------------------------------------- 2. desynthesis

    private void TickDesynth()
    {
        if (plugin.Cleanup.Desynthing) return;
        Settle(j => j.Action == GearAction.Desynth, "not desynthesized");
        Set(Phase.Prepare);
    }

    /// <summary>A step that takes pieces away has ended: what left its slot is done, the rest is reported.</summary>
    private void Settle(Func<Job, bool> which, string note)
    {
        foreach (var j in jobs.Where(j => j.State == State.Ready && which(j)))
        {
            var gone = KeyAt(j.Type, j.Slot) is var k && k != j.Key && k != uint.MaxValue;
            j.State = gone ? State.Done : State.Skipped;
            if (!gone) j.Note = note;
        }
    }

    // ---------------------------------------------------------------- 3. at the bell

    private void TickBell()
    {
        if (plugin.Bell.Busy) return;
        if (Runner.BellListOpen)
        {
            plugin.Runner.Start(Runner.RunMode.Gear);
            if (plugin.Runner.Busy) { Status = "Gear: at the bell..."; Set(Phase.AtBell); return; }
            if (++tries < 6) return; // the retainer list takes a moment to read
            GiveUpAtBell(plugin.Runner.Status);
            return;
        }
        if (Plugin.Condition[ConditionFlag.OccupiedSummoningBell] && (DateTime.UtcNow - phaseStart).TotalSeconds < 15) return;
        if (++tries > 1) { GiveUpAtBell(plugin.Bell.Status); return; }
        Status = "Gear: going to a summoning bell...";
        plugin.Bell.Start();
    }

    private void GiveUpAtBell(string why)
    {
        foreach (var j in jobs.Where(j => j.State == State.Ready)) { j.State = State.Skipped; j.Note = "still in your bags"; }
        Finish(why);
    }

    private void TickAtBell()
    {
        if (plugin.Runner.Busy) return;
        Settle(_ => true, "still in your bags");
        if (plugin.Runner.Status == "Stopped.") { Finish("Stopped."); return; }
        Set(Phase.Prepare);
    }

    /// <summary>Pieces waiting in your bags for this step at the bell, each checked again just now.</summary>
    public List<Tracker.Stack> Waiting(GearAction action) =>
        jobs.Where(j => Busy && j.State == State.Ready && j.Action == action && Guard(j.Type, j.Slot, j.Key, action) == null)
            .Select(j => new Tracker.Stack(j.Type, j.Slot, j.Key, 1)).ToList();
}
