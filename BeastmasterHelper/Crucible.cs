using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Bindings.ImGui;
using Dalamud.Memory;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using Action = Lumina.Excel.Sheets.Action;

namespace BeastmasterHelper;

/// <summary>
/// Crucible of the Unbroken, first part: the fights, plus a recorder for the Crucible's own windows.
///
/// From the FFXIV Wiki (Crucible of the Unbroken): three familiars per battle, one out at a time; HP doesn't
/// come back on its own; you KO'd ends the board. Challenge (you take enmity, 15 s recast) and Snarl (your
/// familiar takes enmity and the hits meant for you for 15 s, 15 s recast) are duty actions.
///
/// In a Crucible arena: BossMod Reborn's AI moves you (dodging; /bmrai on, forbidactions on so it doesn't press
/// anything, followtarget on), Combat Pilot fights, and this swaps a familiar that runs low for another
/// Battlehorn, and uses Snarl / Challenge to put the hits on whichever of you two has HP to spare.
///
/// The board, team and shop windows haven't been seen yet: every window that opens in the Crucible (or one
/// whose name looks like it belongs to it) is written to pluginConfigs/BeastmasterHelper/crucible-ui/, so the
/// board runner can be built from real layouts.
/// </summary>
public sealed unsafe class Crucible : IDisposable
{
    private readonly Configuration config;
    private readonly Dictionary<uint, bool> crucibleTerritory = new();
    private uint lastTerritory;
    private bool bmrOn;
    private DateTime lastTick, lastPress, lastSwap;
    private int hornOut;               // the Battlehorn (0-2) the helper last blew
    private ulong swappedFrom;         // the familiar the last swap was away from
    private readonly Dictionary<string, int> recorded = new();

    private static readonly string[] HornNames = { "First Battlehorn", "Second Battlehorn", "Third Battlehorn" };
    private static readonly string[] Keywords = { "Crucible", "Unbroken", "Bst", "BST", "Beast", "XBM", "Kornago", "Board" };

    public string Status { get; private set; } = "";
    public bool InCrucible { get; private set; }

    /// <summary>For the capture runner: it stands down inside a Crucible board.</summary>
    public static bool Active { get; private set; }

    private readonly Travel travel;
    private readonly PilotIpc pilot;

    public Crucible(Configuration config, Travel travel, PilotIpc pilot)
    {
        this.config = config;
        this.travel = travel;
        this.pilot = pilot;
        if (!config.CruciblePrioritySeeded)
        {
            config.CruciblePriority.Add("Bone Bishop");
            config.CruciblePrioritySeeded = true;
        }
        if (!config.CrucibleBossAddsSeeded)
        {
            foreach (var n in new[] { "Succubus Mage", "Succubus Knight", "Pheromone" }) config.CruciblePriority.Add(n);
            config.CrucibleBossAddsSeeded = true;
            config.Save();
        }
        // The Lakhamu's Golem Pieces (the owner, 2026-12-14: left alive they do a lot of needless damage to you):
        // killed before going back to the Lakhamu. On the list, they're also exempt from the respawning-adds rule.
        // First Master's Board (Icy Veins): the Administrator's adds as they come, the Bug first; the
        // Progenitrix's Grenade before it reaches 16 stacks (it's immune while they build).
        // The Siren's zombies (the owner, 2026-12-16: left alive they stack up and kill you): BossMod's script kills the
        // Crawling Piece first (it tethers, binds and Death Throes you), then the Shambling Pieces, the Siren last.
        if (!config.CrucibleSirenSeeded)
        {
            foreach (var n in new[] { "Crawling Piece", "Shambling Piece" }) if (!config.CruciblePriority.Contains(n)) config.CruciblePriority.Add(n);
            config.CrucibleSirenSeeded = true;
            config.Save();
        }
        if (!config.CrucibleMaster1Seeded)
        {
            foreach (var n in new[] { "Bug Piece", "Grenade Piece" }) if (!config.CruciblePriority.Contains(n)) config.CruciblePriority.Add(n);
            config.CrucibleMaster1Seeded = true;
            config.Save();
        }
        // First Master's Board kill orders from BossMod Reborn's scripts (2026-12-17: the Treant's Sapling Piece
        // stood untouched for 40 s, its Stone hitting for 600-700 every 3 s, and killed both runs at move 7 with
        // the Treant on 10%). Highest first; the bosses (Treant, Gargoyle...) stay last on their own.
        if (!config.CrucibleMaster1KillOrderSeeded)
        {
            var at = 0;
            foreach (var n in new[] { "Sapling Piece", "Biloko Piece", "Diremite Piece", "Queen Hawk Piece", "Ice Sprite", "Strix Plume",
                                      "Cobra Piece", "Dreadnaught Piece", "Pyrobolus Piece", "Bomb Piece", "Toxic Mass" })
            {
                config.CruciblePriority.Remove(n);
                config.CruciblePriority.Insert(Math.Min(at++, config.CruciblePriority.Count), n);
            }
            config.CrucibleMaster1KillOrderSeeded = true;
            config.Save();
        }
        if (!config.CrucibleMorbolBossFirst)
        {
            foreach (var n in new[] { "Carrion Broth", "Seedling Piece", "Ochu Piece" }) config.CruciblePriority.Remove(n);
            config.CrucibleMorbolBossFirst = true;
            config.Save();
        }
        // Adds the logs say must die (the owner, 2026-12-18: "Are we not killing adds before the main targets?"):
        // - Slug Piece (Treant): BossMod's order is Sapling, Biloko, Diremite/Slug, then the Treant. The Slugs fell
        //   to the respawning rule after two kills and lived the fight - their Aqueous Discharge and attacks did
        //   1,300-4,200 to you in the 19:10 and 19:44 KOs.
        // - Seedling Piece (Morbol): 1,294 HP each, and their poison was the Morbol fight's biggest damage (2,200-
        //   2,700 a fight, both 18:52 and 19:21 KOs there). The boss-first rule kept them alive; listed adds still
        //   go first in a boss-first fight, so the Seedlings die and then the Morbol.
        if (!config.CrucibleAddsV2Seeded)
        {
            void After(string anchor, string n)
            {
                config.CruciblePriority.Remove(n);
                var i = config.CruciblePriority.IndexOf(anchor);
                config.CruciblePriority.Insert(i < 0 ? config.CruciblePriority.Count : i + 1, n);
            }
            After("Diremite Piece", "Slug Piece");
            After("Strix Plume", "Seedling Piece");
            config.CrucibleAddsV2Seeded = true;
            config.Save();
        }
        // Second Master's Board kill orders (BossMod Reborn's 05SecondMasterBoard scripts, read 2026-12-20). The
        // list is one for all boards; these names only meet each other in their own fights, so they go at the end:
        // Boogyman: the Bombs (listed already, from the Progenitrix), then the Deepeye; Atomos: Bavarois, Pudding,
        // Flan, Dahak, Red Gremlin, Gremlin, Vodoriga; Drake: the Morpho (the Abaddon can't be hurt while it lives);
        // Durga: the Spinner-rooks; Medusa: the Lamias, then the Cyclopes (also the Gigantis' first); King Ahriman:
        // the Final Hourglass; Lauda: the Magicked and Indefatigable Blades, then the Thanatos.
        // Not listed (left to the adds-first and keep-coming rules): Lightning Sprites, Light Sprites, Myconids,
        // Ball Lightning, the slimes - BossMod gives them no fixed place or they keep coming.
        // [Assumption] the in-game names match BossMod's actor names with spaces ("Spinner-rook Piece").
        if (!config.CrucibleMaster2Seeded)
        {
            foreach (var n in new[] { "Bomb Piece", "Deepeye Piece", "Bavarois Piece", "Pudding Piece", "Flan Piece", "Menacing Dahak Piece",
                                      "Red Gremlin Piece", "Gremlin Piece", "Vodoriga Piece", "Morpho Piece", "Spinner-rook Piece",
                                      "Lamia Piece", "Cyclops Piece", "Final Hourglass", "Magicked Blade", "Indefatigable Blade", "Thanatos Piece" })
                if (!config.CruciblePriority.Contains(n)) config.CruciblePriority.Add(n);
            config.CrucibleMaster2Seeded = true;
            config.Save();
        }
        if (!config.CrucibleGolemSeeded)
        {
            if (!config.CruciblePriority.Contains("Golem Piece")) config.CruciblePriority.Add("Golem Piece");
            config.CrucibleGolemSeeded = true;
            config.Save();
        }
        Plugin.Framework.Update += OnUpdate;
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, OnSetup);
        try
        {
            callbackHook = Plugin.GameInterop.HookFromAddress<AtkUnitBase.Delegates.FireCallback>(
                AtkUnitBase.MemberFunctionPointers.FireCallback, OnFireCallback);
            callbackHook.Enable();
        }
        catch (Exception ex) { Plugin.Log.Warning(ex, "Beastmaster Helper: couldn't hook window callbacks (clicks won't be recorded)"); }
        // The duty's own messages (director updates, ActorControl category 109): the Sphinx's memory riddle names its
        // kin in one. Same hook as Rescue Helper's head markers and Combat Recorder's meter.
        try
        {
            actorControlHook = Plugin.GameInterop.HookFromAddress<FFXIVClientStructs.FFXIV.Client.Network.PacketDispatcher.Delegates.HandleActorControlPacket>(
                FFXIVClientStructs.FFXIV.Client.Network.PacketDispatcher.MemberFunctionPointers.HandleActorControlPacket, OnActorControl);
            actorControlHook.Enable();
        }
        catch (Exception ex) { Plugin.Log.Warning(ex, "Beastmaster Helper: couldn't hook the duty's messages (the Sphinx riddle falls back to BossMod's pick)"); }
    }

    private readonly Dalamud.Hooking.Hook<AtkUnitBase.Delegates.FireCallback>? callbackHook;

    /// <summary>
    /// Records what a click in a Crucible window sends to the game (window name and callback values), so the
    /// board runner can send the same: moving to a space, picking a beast, Yes/No. Recording only.
    /// </summary>
    private bool OnFireCallback(AtkUnitBase* a, uint count, AtkValue* values, bool close)
    {
        try
        {
            // Learn the item bar from your own clicks: [6, slot, 0] with the mouse on that slot's icon.
            if (a != null && count >= 2 && values[0].Type == AtkValueType.Int && values[0].Int == 6 && a->NameString == "XBMContentsMainHUD"
                && (DateTime.UtcNow - lastHudFire).TotalSeconds > 0.5)
                LearnSlot(a, values[1].Int);
            if (config.RecordCrucibleUi && a != null)
            {
                var name = a->NameString;
                if (InCrucible || name.StartsWith("XBM", StringComparison.Ordinal))
                {
                    var parts = new List<string>();
                    for (var i = 0; i < count && i < 16; i++)
                    {
                        var v = &values[i];
                        var t = v->Type.ToString();
                        parts.Add(t.Contains("String") ? $"\"{(*(nint*)((byte*)v + 8) == 0 ? "" : MemoryHelper.ReadSeStringNullTerminated(*(nint*)((byte*)v + 8)).TextValue)}\""
                                                       : t.Contains("Bool") ? ((byte)v->Int != 0).ToString() : v->Int.ToString());
                    }
                    var line = $"{DateTime.Now:HH:mm:ss} CLICK {name} [{string.Join(", ", parts)}] close={close}";
                    // To the crucible-ui file only: in the Dalamud log these filled ~10 MB a day (the bestiary's hover
                    // events alone were 20000 lines) and the log hit its size cap at 14:10 on 2026-12-11.
                    Plugin.Log.Debug($"Beastmaster Helper Crucible: {line}");
                    var dir = System.IO.Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "crucible-ui");
                    System.IO.Directory.CreateDirectory(dir);
                    System.IO.File.AppendAllText(System.IO.Path.Combine(dir, $"{DateTime.Now:yyyyMMdd}.txt"), line + "\n");
                }
            }
        }
        catch (Exception) { }
        return callbackHook!.Original(a, count, values, close);
    }

    public void Dispose()
    {
        Plugin.Framework.Update -= OnUpdate;
        Plugin.AddonLifecycle.UnregisterListener(OnSetup);
        callbackHook?.Dispose();
        actorControlHook?.Dispose();
        BossMod(false);
    }

    /// <summary>Is this territory a Crucible duty (its duty name says Unbroken or Crucible)?</summary>
    private bool IsCrucible(uint territory)
    {
        if (crucibleTerritory.TryGetValue(territory, out var yes)) return yes;
        var tt = Plugin.DataManager.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory);
        var duty = tt?.ContentFinderCondition.ValueNullable?.Name.ExtractText() ?? "";
        var place = tt?.PlaceName.ValueNullable?.Name.ExtractText() ?? "";
        // The Master's Boards' names have neither word ("First Master's Board"): 2026-12-17 the runner took that board
        // for Lauda and pressed Commence Battle with no team, over and over. Names and the known ids (1339-1343).
        yes = territory is >= 1339 and <= 1343
              || new[] { duty, place }.Any(n => n.Contains("Unbroken", StringComparison.OrdinalIgnoreCase) || n.Contains("Crucible", StringComparison.OrdinalIgnoreCase)
                                             || n.Contains("Master's Board", StringComparison.OrdinalIgnoreCase));
        crucibleTerritory[territory] = yes;
        if (yes) Plugin.Log.Information($"Beastmaster Helper: territory {territory} is a Crucible duty ({duty} / {place}).");
        // The board tables are keyed by territory, and the Master's Boards' ids are assumed (1342, 1343 - from
        // BossMod's group ids): a board with no table, or a name that doesn't match its table, is said out loud.
        var boardName = new[] { duty, place }.FirstOrDefault(n => n.Contains("Board", StringComparison.OrdinalIgnoreCase)) ?? "";
        var expect = territory switch { 1339 => "First Board", 1340 => "Second Board", 1341 => "Third Board", 1342 => "First Master's Board", 1343 => "Second Master's Board", _ => "" };
        if (yes && boardName.Length > 0 && (!Elements.Boards.ContainsKey(territory) || (expect.Length > 0 && !boardName.Contains(expect, StringComparison.OrdinalIgnoreCase))))
            Note($"Board check: territory {territory} is \"{boardName}\", but the helper's tables {(Elements.Boards.ContainsKey(territory) ? $"have it as the {expect}" : "have no board for it")} - team picks and kinships may be off; tell Claude this territory number.");
        return yes;
    }

    private void OnUpdate(IFramework _)
    {
        if ((DateTime.UtcNow - lastTick).TotalSeconds < 0.25) return;
        lastTick = DateTime.UtcNow;
        try { Tick(); }
        catch (Exception ex) { Plugin.Log.Error(ex, "Beastmaster Helper: Crucible"); }
    }

    private void Tick()
    {
        var territory = Plugin.ClientState.TerritoryType;
        if (territory != lastTerritory)
        {
            lastTerritory = territory;
            InCrucible = IsCrucible(territory);
            Active = InCrucible;
            if (!InCrucible) { BossMod(false); bmrScript = null; }
        }
        if (InCrucible && config.RecordCrucibleUi) RecordObjects();
        if (!InCrucible || !config.CrucibleCombat) { Status = InCrucible ? "Crucible: fight help is off" : ""; return; }

        var me = Plugin.ObjectTable.LocalPlayer;
        if (me == null || me.IsDead) return;
        if (!Plugin.Condition[ConditionFlag.InCombat])
        {
            EndRiddle("out of combat"); riddleKinBeast = ""; riddlePickNow = false; EndLastBoss("out of combat"); tablitaursSeen.Clear(); EndParryHold(); EndDodge(); EndTsunami(); EndInterruptRun(); EndHornHold("out of combat"); usedThisFight.Clear(); famSeen.Clear(); exposed.Clear(); hornRefused.Clear(); hornBlownAt.Clear(); hornFails.Clear(); kinshipWanted = ""; killed.Clear(); kills.Clear(); whyNot.Clear(); casts.Clear(); kinshipSaid.Clear(); fightStart = DateTime.UtcNow;
            if (itemStep != 0) { Potion(me, null, 100, 100, new List<IBattleNpc>()); return; } // an item use in progress
            Engage(me);
            return;
        }
        // One driver at a time, decided here every fight - nothing to switch by hand (the owner, 2026-12-14: the
        // plugins automate; no per-run toggles). BossMod Reborn's AI is on in every fight. When it has a script
        // for this fight (it has one for every Crucible fight up to the Fifth Board) the script moves you; when
        // it hasn't, the helper's own dodge (hidden casters, arena edge) steps in. Tsunami and parries are the
        // helper's either way (it holds BossMod still while it walks).
        BossMod(true);
        var scripted = BmrScripted();
        if (scripted != bmrScript)
        {
            bmrScript = scripted;
            Note(scripted switch
            {
                true => $"BossMod Reborn has a script for this fight ({BmrModuleName()}): it does the dodging.",
                false => "BossMod Reborn has no script for this fight: the helper dodges from the casts it sees.",
                null => "Can't ask BossMod Reborn whether it has a script (older version?): the helper dodges too.",
            });
        }

        // Every tick, not only when an action could go: a familiar can go in under a second.
        var watched = Plugin.ObjectTable.OfType<IBattleNpc>()
            .Where(n => n.OwnerId == me.EntityId && n.BattleNpcKind == BattleNpcSubKind.Pet && !n.IsDead && n.CurrentHp > 0)
            .OrderByDescending(n => n.EntityId).FirstOrDefault();
        WatchFamiliar(watched, watched == null ? 0 : Pct(watched));

        HornHoldTick(me, watched != null);
        var am = ActionManager.Instance();
        if (am == null || am->AnimationLock > 0 || (DateTime.UtcNow - lastPress).TotalSeconds < 0.6) return;

        // Right after a swap the outgoing familiar lingers a moment beside the new one: the newest is the one out
        // (09:36:00 the helper read the old Buffalo, blew Coblyn's horn again and took the refusal for a KO).
        var familiar = Plugin.ObjectTable.OfType<IBattleNpc>()
            .Where(n => n.OwnerId == me.EntityId && n.BattleNpcKind == BattleNpcSubKind.Pet && !n.IsDead && n.CurrentHp > 0)
            .OrderByDescending(n => n.EntityId).FirstOrDefault();
        var myHp = Pct(me);
        var famHp = familiar == null ? 0 : Pct(familiar);
        if (familiar != null) famSeen[familiar.Name.TextValue] = famHp;
        var enemies = Plugin.ObjectTable.OfType<IBattleNpc>()
            .Where(n => (byte)n.BattleNpcKind == 5 && !n.IsDead && n.CurrentHp > 0 && (n.StatusFlags & StatusFlags.InCombat) != 0).ToList();
        var onMe = enemies.Count(e => e.TargetObjectId == me.GameObjectId);
        var onFamiliar = familiar == null ? 0 : enemies.Count(e => e.TargetObjectId == familiar.GameObjectId);
        Status = $"Crucible fight: you {myHp:0}%, familiar {(familiar == null ? "none" : $"{famHp:0}%")}, {onMe} on you / {onFamiliar} on it";

        LogTargetStatuses();
        LogCasts(me);
        KinshipCallout();
        if (SphinxRiddle(me)) return;
        Prioritise(me, enemies);
        if (LeavePuddle(me)) return;
        // Vileskin before the push-stand: the push-stand's hold returned before Beast Mode was ever reached, so
        // 2026-12-19 Vileskin never went up for a Tremblor (Vile Kinship held at 16 of 23 casts, Vileskin 0) -
        // Tremblor's ~1,000 raidwide landed every time, and every one of the 23 runs was KO'd in the Morbol fight.
        if (VileskinFirst(am, me, myHp, famHp, enemies)) return;
        if (Tsunami(me)) return;
        if (LastTablitaur(me)) return;
        if (bmrScript == true) EndDodge();
        else if (Dodge(me)) return;
        if (Parry(me)) return;
        // An interruptible cast going (Dreadwash: 8 s, then Hysteria): run to it and Soul Crush - it's melee.
        if (InterruptRun(am, me, enemies)) return;
        // An interruptible cast going (Dreadwash: 8 s, then Hysteria): Soul Crush before anything else.
        if (enemies.Any(e => e.IsCasting && e.IsCastInterruptible) && BeastMode(am, me, myHp, famHp, enemies)) return;
        if (StunCast(am, me, familiar, enemies)) return;
        if (Potion(me, familiar, myHp, famHp, enemies)) return;
        if (Kinship(am, me, familiar, enemies)) return;
        if (Shelter(am, me, familiar, famHp)) return;

        // A familiar running low: swap in another one before it's KO'd (a KO'd one is out for the board).
        var swapped = false;
        // Not the horn that's out (0.4.0 swapped to the same one three times: the gauge's slot number isn't
        // reliable here, so the helper remembers which horn it last blew), and the next one after it first.
        // The same line as the familiar tanking (35%): between the two, 0.13.0 pulled the boss onto you with
        // Challenge while the familiar - no longer hit - never dropped to the swap line (2026-12-14 06:57-06:59:
        // you tanked the Cavalier from 100% to a KO). A fresh familiar tanks instead; your HP carries over.
        if (familiar != null && famHp < Math.Max(config.CrucibleSwapBelow, 35) && (DateTime.UtcNow - lastSwap).TotalSeconds > 12
            && familiar.GameObjectId != swappedFrom)
        {
            // The healthiest other familiar, by the HP each was last seen at (out in this fight, or in the team
            // window before it). Never a weaker one: 0.16 blew the next horn whatever it held, and a nearly-dead
            // familiar swapped in is KO'd - and a KO'd one is out for the rest of the board (2026-12-14: Buffalo
            // and Ice Golem at 0 by the Catoblepas).
            var pets = am->BeastmasterPets.ToArray();
            var order = Enumerable.Range(0, HornNames.Length).Where(i => i != hornOut && i < pets.Length && pets[i] >= 1 && pets[i] <= Elements.ByNumber.Length)
                .Select(i => (I: i, Name: Elements.ByNumber[pets[i] - 1], Hp: FamiliarHp(Elements.ByNumber[pets[i] - 1])))
                .Where(c => c.Hp >= Math.Max(40, famHp + 15)).OrderByDescending(c => c.Hp).ToList();
            if (order.Count > 0 && !HornReady(me, $"swap to {order[0].Name}", am, order.Select(c => c.I).ToList())) return;
            foreach (var c in order)
            {
                if (swapped) break;
                if (Use(am, HornNames[c.I], 0xE0000000))
                {
                    swappedFrom = familiar.GameObjectId; hornOut = c.I; hornBlownAt[c.I] = DateTime.UtcNow;
                    lastSwap = DateTime.UtcNow; swapped = true; HornPressed(me, c.Name); Note($"familiar at {famHp:0}%: swapping to {c.Name} ({c.Hp:0}%, {HornNames[c.I]}).");
                }
            }
            if (swapped) return;
            noSwapAt = DateTime.UtcNow; // every other horn refused (KO'd or not ready)
        }
        // No familiar out (KO'd or sent away): summon one.
        if (familiar == null && (DateTime.UtcNow - lastSwap).TotalSeconds > 3)
        {
            if (!HornReady(me, "summon", am, Enumerable.Range(0, HornNames.Length).ToList())) return;
            // The healthiest first (by the HP each was last seen at).
            var pets0 = am->BeastmasterPets.ToArray();
            string Beast0(int i) => i < pets0.Length && pets0[i] >= 1 && pets0[i] <= Elements.ByNumber.Length ? Elements.ByNumber[pets0[i] - 1] : "";
            foreach (var i in Enumerable.Range(0, HornNames.Length).OrderByDescending(i => Beast0(i) == "" ? -1 : FamiliarHp(Beast0(i))))
                if (Use(am, HornNames[i], 0xE0000000)) { hornOut = i; lastSwap = DateTime.UtcNow; HornPressed(me, Beast0(i)); Note($"no familiar out: summoning {Beast0(i)} ({HornNames[i]}, {FamiliarHp(Beast0(i)):0}%, try {hornTries})."); return; }
        }

        // The familiar tanks: Snarl keeps the enemies on it (15 s, 15 s recast), so they face it and you hit
        // them from behind (BossMod Reborn keeps you at the rear) - that's also the answer to a frontal parry.
        var famTanks = familiar != null && famHp >= 35;
        // (Rear positional while the familiar tanks: Combat Pilot feeds it to BossMod Reborn.)
        // Snarl targets an enemy (25 y): the one that isn't on the familiar, nearest first.
        var loose = familiar == null ? null : enemies.Where(e => e.TargetObjectId != familiar.GameObjectId)
            .OrderBy(e => System.Numerics.Vector3.Distance(e.Position, me.Position)).FirstOrDefault();
        // Fights whose mechanics send you far from the boss (the owner, 2026-12-14: the Catoblepas' bursts kept you
        // across the arena while the familiar fought it alone): take the boss so it follows you, then give it
        // back. Only with HP to spare - yours carries to the next fight.
        if (Kite(am, me, myHp, familiar, enemies)) return;
        if (famTanks && loose != null && DateTime.UtcNow > kiteUntil && (Use(am, "Snarl", loose.GameObjectId) || Use(am, "Snarl", 0xE0000000)))
        { Note($"Snarl on {loose.Name}: the familiar takes it (you {myHp:0}%, familiar {famHp:0}%)."); return; }
        // Beast Mode (after Borrow it's the kinship's action): defensive ones when you or the familiar are hurt,
        // Seedsower (damage over time around you) whenever enemies are near. Combat Pilot plans the damage ones.
        if (BeastMode(am, me, myHp, famHp, enemies)) return;

        // The familiar is low and there's none healthier to swap in: take the enemies back - only with HP to spare,
        // since yours carries to the next fight (2026-12-14 08:24: 67% -> into the Siren at 33%, KO'd there).
        if (familiar != null && !famTanks && onFamiliar > 0 && myHp > 80 && (DateTime.UtcNow - noSwapAt).TotalSeconds < 5)
        {
            var t = enemies.FirstOrDefault(e => e.TargetObjectId == familiar.GameObjectId);
            if (t != null && Use(am, "Challenge", t.GameObjectId)) { Note($"Challenge: you take the enemies (familiar {famHp:0}%, you {myHp:0}%)."); return; }
        }
    }

    // ---- Standing still for a Battlehorn (0.17.29) ------------------------------------------------------
    // A Battlehorn has a 1 s cast (Action sheet: Cast100ms 10), and moving cancels it. 2026-12-22 (Second Master's
    // Board, Flauros): after the Golem was KO'd the Worm's horn was pressed 14 times in 44 s; each cast was cut off by
    // movement (0.9-6 y during the cast: BossMod's AI dodging the three Lightning Sprites' Line Voltage) and the one
    // that landed was cast standing still (0.2 y). The swap to the Golem a minute earlier went the same way once.
    // Now, before a horn: if no cast the helper can see covers where you stand, BossMod's AI is held still and
    // Combat Pilot paused, and the horn goes once you've stopped; both are let go 1.3 s after the press (or at once
    // if a cast starts covering you). Each press and whether it landed goes to the log.
    // [Assumption] Line Voltage and the like (1.7 s casts) can't start and land inside the 1 s hold, so standing
    // still where no cast is aimed is safe; a BossMod-only hazard the helper can't see (a puddle) isn't covered.
    private bool hornHold;
    private DateTime hornHoldAt = DateTime.MinValue, hornPressAt = DateTime.MinValue, hornWaitSaid = DateTime.MinValue;
    private System.Numerics.Vector2 hornLastPos, hornPressPos;
    private int hornTries;
    private string hornWhat = "";
    private bool hornAwaitLand;

    /// <summary>True when the horn can go now: you're standing still and nothing seen is aimed at your spot.</summary>
    private bool HornReady(IBattleChara me, string what, ActionManager* am, IEnumerable<int> horns)
    {
        // Only for a horn the game would take now (not every familiar KO'd, not on its 2 s recast): holding still
        // for nothing would freeze BossMod's dodging over and over.
        var any = false;
        foreach (var i in horns)
            if (ActionId(HornNames[i]) is var id and > 0 && am->GetActionStatus(ActionType.Action, id, 0xE0000000) == 0) { any = true; break; }
        if (!any) { if (hornHold) EndHornHold("no horn ready"); return false; }
        var here = new System.Numerics.Vector2(me.Position.X, me.Position.Z);
        var unsafeNow = Zones(me).FirstOrDefault(z => Inside(z, here));
        if (unsafeNow.What != null)
        {
            if (hornHold) EndHornHold($"{unsafeNow.What} covers you");
            if ((DateTime.UtcNow - hornWaitSaid).TotalSeconds > 5) { hornWaitSaid = DateTime.UtcNow; Note($"Horn ({what}): waiting - {unsafeNow.What} covers where you stand."); }
            return false;
        }
        if (!hornHold)
        {
            hornHold = true; hornHoldAt = DateTime.UtcNow; hornLastPos = here; hornWhat = what;
            travel.Stop();
            pilot.Pause();
            try { Plugin.CommandManager.ProcessCommand("/bmrai forbidmovement on"); } catch (Exception) { }
            return false;
        }
        var moved = System.Numerics.Vector2.Distance(here, hornLastPos);
        hornLastPos = here;
        // Stopped (under 0.15 y since the last look, a quarter second ago), or held 0.6 s already.
        return moved < 0.15f || (DateTime.UtcNow - hornHoldAt).TotalSeconds > 0.6;
    }

    private void HornPressed(IBattleChara me, string beast)
    {
        hornTries++;
        hornPressAt = DateTime.UtcNow; hornPressPos = new System.Numerics.Vector2(me.Position.X, me.Position.Z);
        hornAwaitLand = true; hornWhat = beast;
    }

    private void HornHoldTick(IBattleChara me, bool familiarOut)
    {
        var here = new System.Numerics.Vector2(me.Position.X, me.Position.Z);
        if (hornAwaitLand && familiarOut && (DateTime.UtcNow - hornPressAt).TotalSeconds < 3)
        {
            hornAwaitLand = false;
            Note($"Horn: {hornWhat} came out ({hornTries} press{(hornTries == 1 ? "" : "es")}, {System.Numerics.Vector2.Distance(here, hornPressPos):0.0} y moved since the press).");
            hornTries = 0;
        }
        else if (hornAwaitLand && (DateTime.UtcNow - hornPressAt).TotalSeconds > 2)
        {
            hornAwaitLand = false;
            Note($"Horn: {hornWhat} didn't come out (try {hornTries}): you moved {System.Numerics.Vector2.Distance(here, hornPressPos):0.0} y after the press{(me.StatusList.Any(st => st.StatusId == 5382) ? ", and you're paralysed" : "")}.");
        }
        if (!hornHold) return;
        if (hornPressAt > hornHoldAt && (DateTime.UtcNow - hornPressAt).TotalSeconds > 1.3) EndHornHold("cast done");
        else if ((DateTime.UtcNow - hornHoldAt).TotalSeconds > 3) EndHornHold("no press within 3 s");
        else if (Zones(me).FirstOrDefault(z => Inside(z, here)) is { What: not null } z) EndHornHold($"{z.What} covers you");
    }

    private void EndHornHold(string why)
    {
        if (!hornHold) return;
        hornHold = false;
        if (why != "cast done") Plugin.Log.Information($"Beastmaster Helper Crucible: horn hold ({hornWhat}) let go: {why}.");
        if (!dodging && !tsunamiHold && !parryHold && !lastBossHold && !interruptRunning && !riddleWalking) { pilot.Resume(); try { Plugin.CommandManager.ProcessCommand("/bmrai forbidmovement off"); } catch (Exception) { } }
        if (why == "out of combat") { hornTries = 0; hornAwaitLand = false; }
    }

    // ---- Kinship: the helper owns Borrow in the Crucible (Combat Pilot leaves it, and Soul Crush, alone there) --
    // Per fight it wants the kinships BossMod's scripts name (Elements.Kinships), first one first: summon the
    // Battlehorn whose beast is of that class (the summon gives One with Nature), Borrow (30 s recast, uses up One
    // with Nature), and keep it: the kinship lasts 90 s and its timer stops while a familiar is out, so it holds
    // through later swaps. Fights that want none: Borrow from whatever is out (Tempered Release waits for a kinship).
    private DateTime lastKinship = DateTime.MinValue, lastRebound = DateTime.MinValue;
    private DateTime vileskinAt = DateTime.MinValue;   // Vileskin's last use (90 s recast)

    /// <summary>Knockbacks Vileskin doesn't stop: 2026-12-18 09:36 and 10:00 it was up for the Strix Plume's
    /// Aero III and you were pushed into the wall anyway.</summary>
    // Fiery Fury (First Master's Progenitrix): Icy Veins - three knockbacks "you can't knockback-immune". The push-stand
    // still walks for it (PushFrom).
    // The Second Master's Medusa also casts a "Shockwave", but hers is a cone, not a knockback (BossMod: SimpleAOEs,
    // 60 y cone) - the Atomos' Shockwave is the knockback. Told apart by the caster where the checks run.
    private static readonly HashSet<string> VileskinUseless = new(StringComparer.OrdinalIgnoreCase) { "Aero III", "Fiery Fury" };

    /// <summary>Vileskin (Vile Kinship's Beast Mode: knockbacks nullified, 100% block, 15 s) for a knockback about
    /// to land, ahead of the push-stand. 2026-12-19: the three Tremblors that met Vileskin did 0 damage.</summary>
    private bool VileskinFirst(ActionManager* am, IBattleChara me, double myHp, double famHp, List<IBattleNpc> enemies)
    {
        if (HasStatus(me, "Vileskin") || !HasStatus(me, "Vile Kinship")) return false;
        var bm = ActionId("Beast Mode");
        if (bm == 0) return false;
        var now = am->GetAdjustedActionId(bm);
        if ((Plugin.DataManager.GetExcelSheet<Action>().GetRowOrDefault(now)?.Name.ExtractText() ?? "") != "Vileskin") return false;
        var kb = Plugin.ObjectTable.OfType<IBattleNpc>().Any(n => n.IsCasting && (byte)n.BattleNpcKind is 5 or 11 && n.TotalCastTime - n.CurrentCastTime < 4
            && Plugin.DataManager.GetExcelSheet<Action>().GetRowOrDefault(n.CastActionId)?.Name.ExtractText() is { } c && Knockbacks.Contains(c) && !VileskinUseless.Contains(c) && !(c == "Shockwave" && n.Name.TextValue == "Medusa Piece"));
        return kb && BeastMode(am, me, myHp, famHp, enemies);
    }
    private readonly Dictionary<int, DateTime> hornRefused = new();
    private string kinshipWanted = "";
    private readonly Dictionary<int, DateTime> hornBlownAt = new();
    private readonly Dictionary<int, int> hornFails = new();

    private static string KinshipStatus(string cls) => cls.Replace("kin", "") + " Kinship"; // Soulkin -> Soul Kinship

    private string[] FightKinships(List<IBattleNpc> enemies) =>
        Elements.KinshipsForEnemies(Plugin.ClientState.TerritoryType,
            enemies.Select(e => e.Name.TextValue).Concat(Plugin.ObjectTable.OfType<IBattleNpc>().Where(n => (byte)n.BattleNpcKind == 5).Select(n => n.Name.TextValue)));

    private bool Kinship(ActionManager* am, IBattleChara me, IBattleNpc? familiar, List<IBattleNpc> enemies)
    {
        if ((DateTime.UtcNow - lastKinship).TotalSeconds < 2.5 || familiar == null) return false;
        var borrow = ActionId("Borrow");
        if (borrow == 0) return false;
        // Not until Borrow is ready: no familiar swaps for a Borrow that can't happen yet.
        if (am->GetRecastTime(ActionType.Action, borrow) - am->GetRecastTimeElapsed(ActionType.Action, borrow) > 0.3f) return false;

        var pets = am->BeastmasterPets.ToArray(); // a copy: the lambdas below can't hold the game's span
        string? HornClass(int i) => i < pets.Length ? Elements.ClassOfNumber(pets[i]) : null;
        string HornBeast(int i) => i < pets.Length && pets[i] >= 1 && pets[i] <= Elements.ByNumber.Length ? Elements.ByNumber[pets[i] - 1] : "?";
        bool HornOk(int i) => HornClass(i) != null && !(hornRefused.TryGetValue(i, out var t) && (DateTime.UtcNow - t).TotalSeconds < 60);
        var outClass = Elements.Beasts.TryGetValue(familiar.Name.TextValue, out var bi) ? bi.Class : null;

        // The first wanted kinship a Battlehorn can give; none wanted (or none on a horn): the familiar's own.
        var wants = FightKinships(enemies);
        // Vileskin spent (90 s recast) and something to cleanse: the next wanted kinship (the Morbol's Ash: Scouring
        // Ash takes the Seedlings' poison off) until Vileskin is nearly back.
        if (wants.Length > 1 && wants[0] == "Vilekin" && (DateTime.UtcNow - vileskinAt).TotalSeconds < 75
            && (Cleansable(me) || HasStatus(me, KinshipStatus(wants[1]))))
            wants = wants.Skip(1).Append(wants[0]).ToArray();
        var want = wants.FirstOrDefault(k => Enumerable.Range(0, HornNames.Length).Any(i => HornOk(i) && HornClass(i) == k)) ?? (wants.Length == 0 ? outClass : null);
        if (want == null) return false;
        if (want != kinshipWanted) { kinshipWanted = want; Note($"Kinship for this fight: {KinshipStatus(want)} (wanted: {string.Join(", ", wants.Select(KinshipStatus).DefaultIfEmpty("none"))})."); }
        if (HasStatus(me, KinshipStatus(want))) return false;

        if (outClass == want)
        {
            if (HasStatus(me, "One with Nature"))
            {
                if (am->GetActionStatus(ActionType.Action, borrow) != 0) return false;
                lastKinship = lastPress = DateTime.UtcNow;
                if (am->UseAction(ActionType.Action, borrow)) { Note($"Borrow: {KinshipStatus(want)} from {familiar.Name}."); return true; }
                return false;
            }
            // One with Nature used up (an earlier Borrow or Tempered Release): blow another horn, then this one again.
            if ((DateTime.UtcNow - lastRebound).TotalSeconds < 30 || wants.Length == 0) return false;
            for (var i = 0; i < HornNames.Length; i++)
                if (HornOk(i) && HornClass(i) != want && Use(am, HornNames[i], 0xE0000000))
                {
                    hornOut = i; lastSwap = lastKinship = lastRebound = DateTime.UtcNow;
                    Note($"Kinship: {familiar.Name} has no One with Nature left - {HornNames[i]} ({HornBeast(i)}) out, then back for {KinshipStatus(want)}.");
                    return true;
                }
            return false;
        }

        // Summon the horn whose beast gives it.
        for (var i = 0; i < HornNames.Length; i++)
        {
            if (!HornOk(i) || HornClass(i) != want) continue;
            // Blown in the last 15 s: it's out (or coming) - wait for it, don't blow it again.
            if (hornBlownAt.TryGetValue(i, out var blown) && (DateTime.UtcNow - blown).TotalSeconds < 15) { lastKinship = DateTime.UtcNow; return false; }
            if (Use(am, HornNames[i], 0xE0000000))
            {
                hornOut = i; lastSwap = DateTime.UtcNow; hornBlownAt[i] = DateTime.UtcNow;
                lastKinship = DateTime.UtcNow.AddSeconds(2); // the familiar takes a moment to appear
                Note($"Kinship: {HornNames[i]} ({HornBeast(i)}) out to Borrow {KinshipStatus(want)}.");
                return true;
            }
            // Refused because it's the one already out (it hasn't shown yet): wait for it. 0.14.0 counted that as
            // KO'd and went for Vile instead - Soul Crush wasn't up for the first Dreadwash (2026-12-14 08:11:58).
            var gauge = JobGaugeManager.Instance();
            if (gauge != null && gauge->Beastmaster.ActiveBattlehorn == i + 1) { lastKinship = DateTime.UtcNow; return false; }
            // Refused for a reason other than "already out": KO'd or not ready. The first wanted kinship is the
            // interrupt (Soul against Dreadwash) - only a horn refused three times running is given up on.
            hornFails[i] = hornFails.GetValueOrDefault(i) + 1;
            if (hornFails[i] >= 3) { hornRefused[i] = DateTime.UtcNow; hornFails[i] = 0; }
            lastKinship = DateTime.UtcNow;
            return false;
        }
        lastKinship = DateTime.UtcNow;
        return false;
    }

    private string positional = "";

    private static bool BusterAt(IBattleChara me, List<IBattleNpc> enemies) =>
        enemies.Any(e => e.IsCasting && e.CastTargetObjectId == me.GameObjectId && e.TotalCastTime - e.CurrentCastTime > 0.6f
                         && Busters.Contains(Plugin.DataManager.GetExcelSheet<Action>().GetRowOrDefault(e.CastActionId)?.Name.ExtractText() ?? ""));

    /// <summary>Single-target tank busters on the boards (the playbooks / BossMod scripts).</summary>
    private static readonly HashSet<string> Busters = new(StringComparer.OrdinalIgnoreCase)
        { "Song of Torment", "Salivous Snap", "Crushing Blade", "Tonze Slash", "100-tonze Slash",
          // Second Master's Board (BossMod's SingleTargetCast / tank-buster icons): Flauros' paralysing Erratic
          // Blaster, the Mindflayer's Void Thunder III, the Drake's Mangling Fang, Lauda's Thunderbolt.
          "Erratic Blaster", "Void Thunder III", "Mangling Fang", "Thunderbolt" };

    /// <summary>
    /// A familiar can't be told to move: it stays on its target. When it stands in two or more area attacks at once
    /// (2026-12-16, the owner: the Siren's Sweet Song Bursts - nine 9 y circles in three waves - "blow our beast up"),
    /// it's swapped out: a dismissed familiar takes nothing, and the healthiest other one comes out beside you.
    /// </summary>
    private bool Shelter(ActionManager* am, IBattleChara me, IBattleNpc? familiar, double famHp)
    {
        if (familiar == null || (DateTime.UtcNow - lastSwap).TotalSeconds < 6) return false;
        var at = new System.Numerics.Vector2(familiar.Position.X, familiar.Position.Z);
        var hits = Zones(me).Where(z => Inside(z, at)).ToList();
        // Healthy and in only two: it rides them out. 2026-12-17 the Gargoyle's Rippling Evisceration (two
        // overlapping zones) swapped out a 99% Coblyn twice, 10:58 and 11:16 - and both swaps cost the kinship
        // plan a horn. [Estimate] three zones, or two under 60%.
        if (hits.Count < 2 || (hits.Count == 2 && famHp >= 60)) return false;
        // Three zones at full HP are usually the Treant's Slugs' small Aqueous Discharges: 2026-12-18 18:07 that
        // swapped out Dullahan (57%) and then a 100% Salamander inside 11 s, right as the Sapling Piece came up -
        // the swaps cost the damage that has to kill it before it regrows. A healthy familiar rides those out, and
        // while a Sapling is up only a familiar under half HP is swapped.
        var sapling = Plugin.ObjectTable.OfType<IBattleNpc>().Any(n => n.Name.TextValue == "Sapling Piece" && !n.IsDead && n.CurrentHp > 0);
        if (famHp >= (sapling ? 50 : 90)) return false;
        var pets = am->BeastmasterPets.ToArray();
        var order = Enumerable.Range(0, HornNames.Length).Where(i => i != hornOut && i < pets.Length && pets[i] >= 1 && pets[i] <= Elements.ByNumber.Length)
            .Select(i => (I: i, Name: Elements.ByNumber[pets[i] - 1], Hp: FamiliarHp(Elements.ByNumber[pets[i] - 1])))
            .Where(c => c.Hp >= 40 && !string.Equals(c.Name, familiar.Name.TextValue, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(c => c.Hp).ToList();
        foreach (var c in order)
        {
            if (!Use(am, HornNames[c.I], 0xE0000000)) continue;
            swappedFrom = familiar.GameObjectId; hornOut = c.I; hornBlownAt[c.I] = DateTime.UtcNow; lastSwap = DateTime.UtcNow;
            Note($"{familiar.Name} ({famHp:0}%) stands in {hits.Count} area attacks at once: swapping to {c.Name} ({c.Hp:0}%) - it comes out beside you.");
            return true;
        }
        return false;
    }

    // ---- Familiar HP, for swaps ------------------------------------------------------------------------
    private readonly Dictionary<string, double> famSeen = new(StringComparer.OrdinalIgnoreCase);

    // ---- Familiar watch (the owner, 2026-12-17: "make it so the log can see this"): every familiar's arrival, each
    // quarter of its HP lost, and how it left - killed (last seen low) or sent away (last seen healthy: Parting
    // Blow, Final Sting, a swap). The hit-by-hit detail (who hit it, with what, for how much) is in Combat
    // Recorder's file for the fight (pluginConfigs/CombatRecorder/logs): 2026-12-17 it showed Combat Pilot's
    // Parting Blow sending every familiar off seconds after its summon on the First Master's Board.
    private ulong famWatchId;
    private string famWatchName = "";
    private double famWatchHp, famWatchStep;
    private DateTime famWatchSince;

    private void WatchFamiliar(IBattleNpc? familiar, double hp)
    {
        var id = familiar?.GameObjectId ?? 0;
        if (id != famWatchId)
        {
            if (famWatchId != 0)
            {
                var how = famWatchHp <= 15 ? "killed" : "sent away (not killed)";
                Plugin.Log.Information($"Beastmaster Helper Crucible: familiar watch: {famWatchName} left after {(DateTime.UtcNow - famWatchSince).TotalSeconds:0.0} s, last seen at {famWatchHp:0}% - {how}.");
            }
            famWatchId = id;
            if (familiar != null)
            {
                famWatchName = familiar.Name.TextValue; famWatchSince = DateTime.UtcNow; famWatchStep = Math.Floor(hp / 25) * 25;
                Plugin.Log.Information($"Beastmaster Helper Crucible: familiar watch: {famWatchName} out at {hp:0}% ({familiar.CurrentHp}/{familiar.MaxHp}).");
            }
        }
        if (familiar == null) return;
        famWatchHp = hp;
        if (hp < famWatchStep)
        {
            famWatchStep = Math.Floor(hp / 25) * 25;
            var tgt = Plugin.ObjectTable.OfType<IBattleNpc>().Where(n => n.TargetObjectId == familiar.GameObjectId && n.IsCasting)
                            .Select(n => $"{n.Name} casting {n.CastActionId}").FirstOrDefault() ?? "no cast at it";
            Plugin.Log.Information($"Beastmaster Helper Crucible: familiar watch: {famWatchName} down to {hp:0}% ({familiar.CurrentHp}/{familiar.MaxHp}) after {(DateTime.UtcNow - famWatchSince).TotalSeconds:0.0} s; {tgt}.");
        }
    }

    private double FamiliarHp(string beast) =>
        famSeen.TryGetValue(beast, out var p) ? p : BoardRunner.RosterHp.TryGetValue(beast, out var r) ? r : 100;

    // ---- Stuns for raidwides -----------------------------------------------------------------------------
    // Blanket Thunder (the Third Board's Ymir: raidwide, 4.7 s cast, every ~63 s) four times unmitigated cost
    // you ~600 HP each (2026-12-14 12:38-12:42). The guide: Buffalo's War Cry (its Tempered Release: 15 s stun on
    // everything within 15 y, FFXIV Wiki) stops it. On the cast: Buffalo out with One with Nature unused ->
    // Tempered Release; not out -> blow its horn (the summon gives One with Nature) and release next.
    private static readonly Dictionary<string, string> StunWith = new(StringComparer.OrdinalIgnoreCase) { ["Blanket Thunder"] = "Buffalo" };
    private DateTime lastStun = DateTime.MinValue;

    private bool StunCast(ActionManager* am, IBattleChara me, IBattleNpc? familiar, List<IBattleNpc> enemies)
    {
        if ((DateTime.UtcNow - lastStun).TotalSeconds < 1) return false;
        var sheet = Plugin.DataManager.GetExcelSheet<Action>();
        IBattleNpc? caster = null; string beast = "";
        foreach (var e in enemies)
        {
            if (!e.IsCasting || e.TotalCastTime - e.CurrentCastTime < 0.8f) continue;
            if (StunWith.TryGetValue(sheet.GetRowOrDefault(e.CastActionId)?.Name.ExtractText() ?? "", out var b)) { caster = e; beast = b; break; }
        }
        if (caster == null) return false;
        if (familiar != null && string.Equals(familiar.Name.TextValue, beast, StringComparison.OrdinalIgnoreCase))
        {
            if (!HasStatus(me, "One with Nature")) return false;
            lastStun = DateTime.UtcNow;
            if (Use(am, "Tempered Release", caster.GameObjectId) || Use(am, "Tempered Release", 0xE0000000))
            {
                Note($"{beast}'s Tempered Release stuns {caster.Name} out of its cast.");
                return true;
            }
            return false;
        }
        var pets = am->BeastmasterPets.ToArray();
        for (var i = 0; i < HornNames.Length && i < pets.Length; i++)
        {
            if (pets[i] < 1 || pets[i] > Elements.ByNumber.Length || !string.Equals(Elements.ByNumber[pets[i] - 1], beast, StringComparison.OrdinalIgnoreCase)) continue;
            if (FamiliarHp(beast) < 10) return false; // KO'd or nearly: leave it be
            if (hornBlownAt.TryGetValue(i, out var blown) && (DateTime.UtcNow - blown).TotalSeconds < 3) return false;
            lastStun = DateTime.UtcNow;
            if (!Use(am, HornNames[i], 0xE0000000)) return false;
            hornOut = i; hornBlownAt[i] = DateTime.UtcNow; lastSwap = DateTime.UtcNow;
            Note($"{caster.Name} casts {sheet.GetRowOrDefault(caster.CastActionId)?.Name.ExtractText()}: {beast} out to stun it ({HornNames[i]}).");
            return true;
        }
        return false;
    }
    private bool interruptRunning;
    private DateTime interruptWalk = DateTime.MinValue;

    /// <summary>
    /// Soul Crush is a melee hit, and the Sahagin casts Dreadwash from across the arena while you break the
    /// Ymir's shell: 2026-12-14 09:59-10:45, 10 Dreadwashes, you 5-23 y away, none interrupted (each one
    /// Hysteria). With Soul Crush up and an interruptible cast going, the helper holds BossMod and Combat Pilot,
    /// walks to the caster and interrupts, then lets go.
    /// </summary>
    private bool InterruptRun(ActionManager* am, IBattleChara me, List<IBattleNpc> enemies)
    {
        var bm = ActionId("Beast Mode");
        var caster = enemies.Where(e => e.IsCasting && e.IsCastInterruptible && e.TotalCastTime - e.CurrentCastTime > 0.5f)
                            .OrderBy(e => System.Numerics.Vector3.Distance(e.Position, me.Position)).FirstOrDefault();
        var name = bm == 0 ? "" : Plugin.DataManager.GetExcelSheet<Action>().GetRowOrDefault(am->GetAdjustedActionId(bm))?.Name.ExtractText() ?? "";
        if (caster == null || name != "Soul Crush")
        {
            if (interruptRunning) EndInterruptRun();
            return false;
        }
        // Not ready before the cast ends (recast): no point running.
        var recast = am->GetRecastTime(ActionType.Action, bm) - am->GetRecastTimeElapsed(ActionType.Action, bm);
        if (recast > caster.TotalCastTime - caster.CurrentCastTime) { if (interruptRunning) EndInterruptRun(); return false; }
        if (Plugin.TargetManager.Target?.GameObjectId != caster.GameObjectId) Plugin.TargetManager.Target = caster;
        if (am->GetActionStatus(ActionType.Action, bm, caster.GameObjectId) == 0)
        {
            travel.Stop();
            lastPress = DateTime.UtcNow;
            if (am->UseAction(ActionType.Action, bm, caster.GameObjectId))
            {
                lastBeastMode["Soul Crush"] = DateTime.UtcNow;
                Note($"Soul Crush interrupts {caster.Name}.");
                EndInterruptRun();
                return true;
            }
            return true;
        }
        if (!interruptRunning)
        {
            interruptRunning = true;
            pilot.Pause();
            try { Plugin.CommandManager.ProcessCommand("/bmrai forbidmovement on"); } catch (Exception) { }
            Note($"{caster.Name} is casting something interruptible {System.Numerics.Vector3.Distance(caster.Position, me.Position):0} y away: running in to Soul Crush it.");
        }
        Status = $"Running to interrupt {caster.Name}";
        if ((DateTime.UtcNow - interruptWalk).TotalSeconds > 0.4) { interruptWalk = DateTime.UtcNow; travel.Walk(EdgePoint(caster, me, 1.5f)); }
        return true;
    }

    private void EndInterruptRun()
    {
        if (!interruptRunning) return;
        interruptRunning = false;
        travel.Stop();
        pilot.Resume();
        try { Plugin.CommandManager.ProcessCommand("/bmrai forbidmovement off"); } catch (Exception) { }
    }
    private DateTime kiteUntil = DateTime.MinValue, farSince = DateTime.MinValue;
    private static readonly HashSet<string> KiteFights = new(StringComparer.OrdinalIgnoreCase) { "Catoblepas Piece" };

    private bool Kite(ActionManager* am, IBattleChara me, double myHp, IBattleNpc? familiar, List<IBattleNpc> enemies)
    {
        var boss = enemies.FirstOrDefault(e => KiteFights.Contains(e.Name.TextValue));
        if (boss == null || familiar == null || boss.TargetObjectId == me.GameObjectId) { farSince = DateTime.MinValue; return false; }
        var reach = System.Numerics.Vector3.Distance(boss.Position, me.Position) - boss.HitboxRadius - me.HitboxRadius;
        if (reach < 6) { farSince = DateTime.MinValue; return false; }
        if (farSince == DateTime.MinValue) { farSince = DateTime.UtcNow; return false; }
        if ((DateTime.UtcNow - farSince).TotalSeconds < 3 || myHp < 50 || DateTime.UtcNow < kiteUntil) return false;
        if (!Use(am, "Challenge", boss.GameObjectId)) return false;
        kiteUntil = DateTime.UtcNow.AddSeconds(15);
        farSince = DateTime.MinValue;
        Note($"{boss.Name} is {reach:0} y away and the mechanics keep you there: Challenge - it follows you for ~15 s (you {myHp:0}%).");
        return true;
    }
    private DateTime noSwapAt = DateTime.MinValue;

    /// <summary>BossMod Reborn's AI positional: rear while the familiar tanks, any otherwise.</summary>
    private void Positional(string p)
    {
        if (!config.CrucibleUseBossMod || !bmrOn || p == positional) return;
        positional = p;
        try { Plugin.CommandManager.ProcessCommand($"/bmrai positional {p}"); } catch (Exception) { }
    }

    private readonly HashSet<string> seenStatuses = new();

    /// <summary>Every status the enemies show (once each), to name the boss's parry for a rule of its own.</summary>
    private readonly HashSet<(ulong, uint)> casts = new();

    /// <summary>
    /// Every enemy cast, once: who, what, how long, at whom, and where everyone stands. BossMod Reborn has no
    /// modules for the Crucible, so these are what the fights' own responses (dodges, interrupts, defensives)
    /// get built from.
    /// </summary>
    private void LogCasts(IBattleChara me)
    {
        var now = new HashSet<(ulong, uint)>();
        foreach (var (n, id, loc, rot) in Casters())
        {
            now.Add((n.GameObjectId, id));
            if (casts.Contains((n.GameObjectId, id))) continue;
            if (id == EndlessSwingCast) swingAt = DateTime.UtcNow;
            var row = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(id);
            var plain = row?.Name.ExtractText() ?? "";
            var name = row == null ? "" : $"{plain} [shape {row.Value.CastType}, range {row.Value.EffectRange}, width {row.Value.XAxisModifier}, omen {row.Value.Omen.ValueNullable?.Path.ExtractText()}]";
            var target = Plugin.ObjectTable.SearchById(n.CastTargetObjectId)?.Name.TextValue ?? $"{n.CastTargetObjectId:X}";
            var fam = Plugin.ObjectTable.OfType<IBattleNpc>().FirstOrDefault(f => f.OwnerId == me.EntityId && (byte)f.BattleNpcKind == 2);
            if ((byte)n.BattleNpcKind == 5 && Tips.TryGetValue(plain, out var tip)) Callout($"{n.Name}: {plain} - {tip}");
            else if ((byte)n.BattleNpcKind == 5 && IdTips.TryGetValue(id, out var idTip)) Callout($"{n.Name}: {idTip}");
            Plugin.Log.Information($"Beastmaster Helper Crucible cast: {((byte)n.BattleNpcKind == 11 ? "(hidden) " : "")}{n.Name} ({n.CurrentHp}/{n.MaxHp}) casts {id} {name} {n.TotalCastTime:0.0}s at {target}, aimed at ({loc.X:0.0},{loc.Y:0.0}) rot {rot:0.00}; " +
                                   $"it at ({n.Position.X:0.0},{n.Position.Z:0.0}) facing {n.Rotation:0.00}, you ({me.Position.X:0.0},{me.Position.Z:0.0}) {me.CurrentHp}/{me.MaxHp}" +
                                   (fam != null ? $", {fam.Name} ({fam.Position.X:0.0},{fam.Position.Z:0.0}) {fam.CurrentHp}/{fam.MaxHp}" : ""));
        }
        // Casts still going stay known; a finished one logs again next time it's cast.
        casts.Clear(); casts.UnionWith(now);
    }

    private string lastCall = "";

    /// <summary>What to do, in chat and on screen, when a fight's known cast starts (from the Third Board playbook).</summary>
    private static void Callout(string text)
    {
        Plugin.ChatGui.Print($"[Beastmaster Helper] {text}");
        try { Plugin.ToastGui.ShowQuest(text); } catch (Exception) { }
        Plugin.Log.Information($"Beastmaster Helper callout: {text}");
    }

    /// <summary>
    /// The Third Board's casts and what to do (Icy Veins / community ability table, see claude/third-board-playbook.md).
    /// </summary>
    private static readonly Dictionary<string, string> Tips = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Steelripper"] = "130-degree frontal cone: get behind or beside the Cavalier.",
        ["Crushing Blade"] = "tank buster + knockback on you: stand with your back to the arena centre, not the edge.",
        ["Doubling"] = "copies are coming: head for a safe corner.",
        ["Menace"] = "huge circle on each copy: get out of every circle.",
        ["Valfodr"] = "lines across the arena from the copies: step out of their lanes.",
        ["Soul Douse"] = "a Bishop is about to self-destruct: kill it now.",
        ["Paralyzing Spikes"] = "don't hit the Sahagin while it has spikes: break the Ymir's shell (the Ymir itself takes little while shelled).",
        ["Tsunami"] = "knockback from a wall across ~90% of the arena: stand against the wall it comes from.",
        ["Dreadwash"] = "interrupt it (Soul Crush) or you get Hysteria.",
        ["Blanket Thunder"] = "raidwide: interruptible with Buffalo's War Cry.",
        ["Water II"] = "baited circles: keep moving out of them.",
        ["Song of Torment"] = "tank buster: defensive up.",
        ["Unmooring Melody"] = "run to the Siren's side.",
        ["Inviting Verse"] = "forced march: run back toward the centre the way the debuff shows.",
        ["Molten Metal"] = "drop it in a far cubby, then go to the opposite side.",
        ["Thunderbolt"] = "paralysis: use a paralysis cure / soul serum.",
        // Second Master's Board (BossMod Reborn's hints, 05SecondMasterBoard, read 2026-12-20).
        ["Erratic Blaster"] = "tank buster that paralyses: cleanse it (Scouring Ash) or swap the familiar.",
        ["Atomic Ray"] = "heavy raidwide that your familiar's cover doesn't stop: get HP up first.",
        ["Petrifying Regard"] = "baited petrify cone: petrified means dead - point it at the Cyclops, never stand in it.",
        ["Raise"] = "a Lamia is reviving another: interrupt it (Soul Crush).",
        ["Camaraderie"] = "interrupt it (Soul Crush) or the Gigantis heals 5%.",
        ["Infernal Pain"] = "kill the Thanatos Piece before this cast ends.",
        ["Mortal Gaze"] = "gaze: face away from the Dirty Eye.",
        ["Oogle"] = "gaze: face away from the Deepeye.",
        ["Self-destruct"] = "a Bomb is about to blow: kill it now.",
        ["Curtains for Rank 5"] = "raidwide: HP up.",
        ["Mnemonic Riddle"] = "memory riddle: the Sphinx names a kin; the helper interacts with the marker by that beast.",
        ["Numeric Riddle"] = "number riddle: stand on the squares your debuff allows (evens, odds, primes, threes) - BossMod walks you.",
        ["Riddle Solved"] = "the riddle went right.",
        ["Riddle Failed"] = "the riddle went wrong: the log has the markers, BossMod's pick and the helper's interacts.",
    };

    /// <summary>Tips by action id where the in-game name isn't certain (the Tablitaurs' ids from BossMod Reborn's script).</summary>
    private static readonly Dictionary<uint, string> IdTips = new()
    {
        [48208] = "Endless Swipes: 13 cones of 60 degrees, turning 30 degrees every 1.5 s - get behind the sweep and follow it round.",
        [48209] = "Endless Swipes: 13 cones of 60 degrees, turning 30 degrees every 1.5 s - get behind the sweep and follow it round.",
        [48205] = "Endless Swing: it spins after you (8 y around it) - stay well away while it lasts.",
        [48189] = "Tonze Swipe: half the arena - get to its back half.",
        [48191] = "Tonze Swipe: half the arena - get to its back half.",
        [48193] = "Tonze Swing: 23 y circle around it - get far away.",
        [48195] = "Tonze Swing: 23 y circle around it - get far away.",
        [48197] = "Tonze Stomp: knockback from where it lands - stand close to it with your back to the centre.",
        [48200] = "Tonze Stomp: knockback from where it lands - stand close to it with your back to the centre.",
        [48203] = "Rallying Cheer: interrupt it (Soul Crush) or the Elder gets a Damage Up.",
        [48204] = "Tonze Slash: line tank buster at you - point it away from your familiar.",
    };

    private void LogTargetStatuses()
    {
        foreach (var e in Plugin.ObjectTable.OfType<IBattleNpc>().Where(n => (byte)n.BattleNpcKind == 5 && !n.IsDead))
            foreach (var st in e.StatusList)
            {
                if (st.StatusId == 0) continue;
                var key = $"{e.Name.TextValue}:{st.StatusId}";
                if (!seenStatuses.Add(key)) continue;
                var name = st.GameData.ValueNullable?.Name.ExtractText() ?? "?";
                Plugin.Log.Information($"Beastmaster Helper Crucible: {e.Name} has status {st.StatusId} {name}");
            }
    }

    // ---- Crucible items (usable in fights only) ------------------------------------------------------
    // The items sit in the Crucible HUD's item bar (XBMContentsMainHUD): a click there is callback [6, slot, 0]
    // (slot 0-9: recorded clicks put the bar's 4th and 6th items at 3 and 5), which opens a menu whose first
    // entry, Use, is ContextMenu [0, 0, 0, 0, 0]. Which item sits in which slot is read off the bar's icons
    // against the XBMItem sheet (name, icon). The target is set first and put back on the enemy after.
    // From the item descriptions (the owner's screenshots, 2026-12-10):
    //  - G1-G3 Beast Potion: HP to self or familiar (G2 23%, G3 36%): you < 45%, familiar < 35%.
    //  - Crucible Ash (G1 10%): HP to self and nearby allies: you and the familiar both < 60%, before a potion.
    //  - Fang of Water / Ice / ...: 2,000 potency on the target and all enemies within 12 y: when 3+ enemies
    //    are bunched (the owner: "it blew them all up"), on the enemy with the most others around it.
    //  - Crucible Tannin: Tough Skin (-20% damage taken, 60 s) to self or familiar: on the familiar (the tank)
    //    once at the start of a big fight (an enemy with 5,000+ HP).
    //  - Soul Serum (antipoison): poison resistance for self and nearby allies: when you or it are poisoned.

    private DateTime lastItem = DateTime.MinValue;
    private int itemStep;                             // 0 idle, 1 menu asked for
    private ulong itemTargetBack;
    private readonly HashSet<string> usedThisFight = new();

    /// <summary>
    /// The item bar's items: (slot 0-9, name). 0.4.2-0.4.3 sorted the big icons into rows by rounding and took
    /// the first 10: an extra icon (a buff or the cast bar) shifted the whole bar by one, so the potion read as
    /// slot 4, 5, 7 or 8 in one board while your own clicks used 2 and 3 - and the menu of an empty slot has no
    /// Use. Now: the slots are the bar's same-size icons laid out as a grid (rows by gaps, not rounding), and
    /// once you've clicked an item yourself, each slot's place on the bar is learned from that click and wins.
    /// </summary>
    private List<(int Slot, string Name)> ItemSlots()
    {
        var hud = UiAddon("XBMContentsMainHUD");
        var result = new List<(int, string)>();
        if (hud == null) return result;
        var icons = new List<(uint Icon, float X, float Y, float W)>();
        Images(&hud->UldManager, icons, 0);
        var big = icons.Where(i => i.W >= 30).ToList();
        if (big.Count == 0) return result;
        // The slots: the commonest icon size among the big ones.
        var size = big.GroupBy(i => MathF.Round(i.W / 3f)).OrderByDescending(g => g.Count()).First().Key;
        var slots = big.Where(i => MathF.Round(i.W / 3f) == size).OrderBy(i => i.Y).ToList();
        var w = slots.Average(i => i.W);
        var rows = new List<List<(uint Icon, float X, float Y, float W)>>();
        foreach (var i in slots)
            if (rows.Count > 0 && i.Y - rows[^1].Average(r => r.Y) < w * 0.5f) rows[^1].Add(i); else rows.Add(new() { i });
        var ordered = rows.SelectMany(r => r.OrderBy(i => i.X)).ToList();

        var seen = ordered.Select(i => i.Icon).Where(i => i != uint.MaxValue).ToHashSet();
        for (var k = 0; k < ordered.Count; k++)
        {
            var i = ordered[k];
            // Only Crucible items are used from the bar: the beast gear on the HUD (Ring of Sacrifice, ...) shares it.
            if (i.Icon == uint.MaxValue || CrucibleItems.ByIcon(i.Icon, seen) is not { } it || it.Type != "Crucible Item") continue;
            var slot = k;
            // A slot learned from your own click, nearest this icon (within half an icon), wins.
            var best = float.MaxValue;
            foreach (var (s, off) in config.CrucibleItemSlots)
            {
                var d = MathF.Abs(hud->X + off[0] - (i.X + i.W / 2)) + MathF.Abs(hud->Y + off[1] - (i.Y + i.W / 2));
                if (d < w * 0.5f && d < best) { best = d; slot = s; }
            }
            result.Add((slot, it.Name));
        }
        var key = string.Join(",", ordered.Select(i => i.Icon));
        if (key != loggedBar)
        {
            loggedBar = key;
            Plugin.Log.Information($"Beastmaster Helper Crucible: item bar {string.Join(", ", result.Select(r => $"{r.Item1}:{r.Item2}"))} ({ordered.Count} slots in {rows.Count} rows; " +
                                   $"icons {string.Join(" ", big.Select(i => $"{(i.Icon == uint.MaxValue ? "-" : i.Icon.ToString())}@{i.X:0},{i.Y:0}/{i.W:0}"))}; learned slots {config.CrucibleItemSlots.Count})");
        }
        return result;
    }

    private DateTime lastHudFire;

    /// <summary>Your click on the item bar: the mouse is on slot <paramref name="slot"/>; remember where that is.</summary>
    private void LearnSlot(AtkUnitBase* hud, int slot)
    {
        var m = ImGui.GetMousePos();
        var off = new[] { m.X - hud->X, m.Y - hud->Y };
        if (config.CrucibleItemSlots.TryGetValue(slot, out var old) && MathF.Abs(old[0] - off[0]) < 3 && MathF.Abs(old[1] - off[1]) < 3) return;
        config.CrucibleItemSlots[slot] = off;
        config.Save();
        Plugin.Log.Information($"Beastmaster Helper Crucible: learned item slot {slot} at {off[0]:0},{off[1]:0} on the bar (from your click).");
    }

    private string loggedBar = "";

    internal static void Images(AtkUldManager* uld, List<(uint, float, float, float)> list, int depth)
    {
        if (uld == null || depth > 8) return;
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var n = uld->NodeList[i];
            if (n == null || !n->IsVisible()) continue;
            if (n->Type == NodeType.Image)
            {
                var img = (AtkImageNode*)n;
                if (img->PartsList != null && img->PartId < img->PartsList->PartCount)
                {
                    var asset = img->PartsList->Parts[img->PartId].UldAsset;
                    var res = asset == null ? null : asset->AtkTexture.Resource;
                    if (res != null && res->IconId != 0) list.Add((res->IconId, n->ScreenX, n->ScreenY, n->Width * n->ScaleX));
                }
            }
            else if ((int)n->Type >= 1000)
            {
                var comp = ((AtkComponentNode*)n)->Component;
                if (comp != null) Images(&comp->UldManager, list, depth + 1);
            }
        }
    }

    private bool Potion(IBattleChara me, IBattleNpc? familiar, double myHp, double famHp, List<IBattleNpc> enemies)
    {
        if (!config.CruciblePotions) return false;
        // Second half: the menu is open, choose Use, then put the target back.
        if (itemStep == 2)
        {
            // The target was set last tick: give the game a moment to take it before opening the menu (the menu
            // only offers Use for a target it accepts).
            if ((DateTime.UtcNow - lastItem).TotalSeconds < 0.3) return true;
            var hud = UiAddon("XBMContentsMainHUD");
            if (hud == null) { itemStep = 0; return false; }
            lastHudFire = DateTime.UtcNow;
            FireInts(hud, 6, itemSlot, 0);
            itemStep = 1; lastItem = DateTime.UtcNow; menuAt = DateTime.MinValue;
            return true;
        }
        if (itemStep == 1)
        {
            var menu = UiAddon("ContextMenu");
            if (menu != null && menuAt == DateTime.MinValue) { menuAt = DateTime.UtcNow; return true; }
            if (menu != null && (DateTime.UtcNow - menuAt).TotalSeconds < 0.2) return true; // let it fill in
            if (menu != null)
            {
                // Pick "Use" by its place in the menu. When the item can't be used on that target the menu has
                // no "Use", and its first entry put the item on the hotbar palette (the owner, 0.4.1) - so close it.
                var entries = MenuEntries(menu);
                var use = entries.FindIndex(e => e.Equals("Use", StringComparison.OrdinalIgnoreCase));
                if (use < 0)
                {
                    FireInts(menu, 0, -1, 0, 0, 0);
                    blockedItem[itemPending] = DateTime.UtcNow;
                    Note($"{itemPending}: can't be used on that target now (menu: {string.Join(", ", entries)}); not trying it for 30 s.");
                }
                else
                {
                    FireInts(menu, 0, use, 0, 0, 0);
                    // The same item twice in 15 s means the first didn't go off: rest it.
                    if (lastItemName == itemPending && (DateTime.UtcNow - lastItemUsed).TotalSeconds < 15)
                    { blockedItem[itemPending] = DateTime.UtcNow; Note($"{itemPending}: used twice in a row, resting it 30 s."); }
                    lastItemName = itemPending; lastItemUsed = DateTime.UtcNow;
                }
                itemStep = 0;
                lastItem = DateTime.UtcNow;
                var back = enemies.FirstOrDefault(e => e.GameObjectId == itemTargetBack) ?? enemies.FirstOrDefault();
                if (back != null) Plugin.TargetManager.Target = back;
                return true;
            }
            if ((DateTime.UtcNow - lastItem).TotalSeconds > 2) itemStep = 0; // the menu never came: give up this one
            return true;
        }
        if ((DateTime.UtcNow - lastItem).TotalSeconds < 4) return false;
        var slots = ItemSlots().Where(sl => !(blockedItem.TryGetValue(sl.Name, out var t) && (DateTime.UtcNow - t).TotalSeconds < 30)).ToList();
        if (slots.Count == 0) return false;
        (int Slot, string Name)? Find(Func<string, bool> f) => slots.Where(s => f(s.Name)).Select(s => ((int, string)?)s).FirstOrDefault();

        // Ash: you and the familiar both hurt.
        if (familiar != null && myHp < 60 && famHp < 60 && Find(n => n.Contains("Crucible Ash")) is { } ash)
            return UseItem(ash, me, $"you {myHp:0}%, familiar {famHp:0}%");

        // Beast Potion: you, then the familiar. Low: the strongest; just under the line: the weakest.
        IBattleChara? who = null; double pct = 100;
        // You start each fight with the HP you ended the last on (no regen between fights): heal up early in a
        // fight below 70%, not just below the 45% line.
        var early = (DateTime.UtcNow - fightStart).TotalSeconds < 20;
        // The board's boss is the last fight: nothing is worth keeping, so heal at 70%.
        var atBoss = IsBossFight(enemies);
        // A heavy raidwide on its way (the Second Master's Board's - BossMod's RaidwideCast list - and Durga's Atomic
        // Ray above all, which your familiar's cover doesn't stop): heal before it lands, below 70%.
        var bigHit = Plugin.ObjectTable.OfType<IBattleNpc>().Where(n => n.IsCasting && (byte)n.BattleNpcKind is 5 or 11)
            .Select(n => Plugin.DataManager.GetExcelSheet<Action>().GetRowOrDefault(n.CastActionId)?.Name.ExtractText() ?? "")
            .FirstOrDefault(c => HeavyRaidwides.Contains(c));
        if (myHp < config.CruciblePotionBelow || ((early || atBoss || bigHit != null) && myHp < 70))
        {
            who = me; pct = myHp;
            if (bigHit != null && myHp >= config.CruciblePotionBelow) Note($"{bigHit} is coming and you're at {myHp:0}%: healing first.");
        }
        // The familiar only from a spare: your HP carries over to the next fight and the familiars can be swapped
        // (2026-12-14 06:57 the run's one potion went on the Raptor at 33%; you ended the fight KO'd).
        else if (familiar != null && famHp < config.CruciblePotionBelow - 10
                 && slots.Count(s => System.Text.RegularExpressions.Regex.IsMatch(s.Name, @"^G\d Beast Potion")) > 1) { who = familiar; pct = famHp; }
        if (who != null)
        {
            // Beast Potions, and for you Crucible Ash too ("Restores HP to self and nearby allies": 2026-12-17 09:40
            // you started the Treant at 26% with a G1 Crucible Ash on the bar, unused).
            var potions = slots.Where(s => System.Text.RegularExpressions.Regex.IsMatch(s.Name, @"^G\d Beast Potion")
                                           || (who == me && System.Text.RegularExpressions.Regex.IsMatch(s.Name, @"^G\d Crucible Ash"))).ToList();
            if (potions.Count > 0)
            {
                var pick = pct < 25 ? potions.OrderByDescending(s => s.Name).First() : potions.OrderBy(s => s.Name).First();
                return UseItem(pick, who, $"{(who == me ? "you" : who.Name.TextValue)} at {pct:0}%");
            }
        }

        bool Has(IBattleChara c, string word) => c.StatusList.Any(st => st.StatusId != 0 && (st.GameData.ValueNullable?.Name.ExtractText() ?? "").Contains(word, StringComparison.OrdinalIgnoreCase));
        bool Either(string word) => Has(me, word) || (familiar != null && Has(familiar, word));
        IBattleChara Afflicted(string word) => familiar != null && Has(familiar, word) && !Has(me, word) ? familiar : me;

        // Cures: the item made for the ailment first, then the soul serum (which with a crimson ribbon heals).
        // Paralysis (Second Master's Board: Flauros, Mindflayer, Chimera, Lauda) has no item of its own: the
        // antiparalysis serum is both rows' answer.
        foreach (var (word, cure) in new[] { ("Poison", "Antidote"), ("Blind", "Eye Drops"), ("Petrif", "Needle"), ("Paralysis", "Antiparalysis") })
            if (Either(word) && (Find(n => n.Contains(cure)) ?? Find(n => n.Contains("Soul Serum") && n.Contains(word.StartsWith("Petrif") ? "Antipetrification" : "Anti" + word.ToLowerInvariant()))) is { } c)
                return UseItem(c, Afflicted(word), $"{Afflicted(word).Name} has {word.ToLowerInvariant()}");

        // A tank buster aimed at you (the Siren's Song of Torment lands on you before the familiar has it):
        // Tome of Reflection (reflects most magic attacks), else Potion of Tempered Evasion (+25% evasion).
        if (enemies.FirstOrDefault(e => e.IsCasting && e.CastTargetObjectId == me.GameObjectId && e.TotalCastTime - e.CurrentCastTime > 0.6f
                && Busters.Contains(Plugin.DataManager.GetExcelSheet<Action>().GetRowOrDefault(e.CastActionId)?.Name.ExtractText() ?? "")) is { } bc)
        {
            if (!HasStatus(me, "Reflect") && Find(n => n == "Tome of Reflection") is { } refl) return UseItem(refl, me, $"{bc.Name}'s tank buster at you: reflect");
            if (!HasStatus(me, "Liquid Evasion") && Find(n => n == "Potion of Tempered Evasion") is { } eva) return UseItem(eva, me, $"{bc.Name}'s tank buster at you: evasion");
        }
        // Bound by a Crawling Piece: damage items into it (it holds you until it dies).
        if (me.StatusList.Any(st => st.StatusId == 5710) && Plugin.TargetManager.Target is IBattleNpc hold && hold.Name.TextValue == "Crawling Piece"
            && Find(n => n.StartsWith("Fang of") || n == "Vampiric Fang") is { } fang)
            return UseItem(fang, hold, "bound: into the Crawling Piece holding you");

        // Reraise when you're low in any fight (a KO without it ends the run): not only at the boss.
        if (myHp < 40 && !HasStatus(me, "Reraise") && Find(n => n.Contains("Reraiser")) is { } rr0)
            return UseItem(rr0, me, $"you at {myHp:0}%: reraise");

        // The Treant's Sapling Piece: it regenerates and "scales very high, so kill it fast" (Icy Veins). 2026-12-17
        // 11:59 the helper had it at 55% and it grew back to 98%; its Stone did 2,100-4,700 a run. Damage items into it.
        if (Plugin.TargetManager.Target is IBattleNpc sap && sap.Name.TextValue == "Sapling Piece" && !sap.IsDead
            && Find(n => n.StartsWith("Fang of") || n == "Vampiric Fang" || n == "Celestial Sand") is { } burst)
            return UseItem(burst, sap, "Sapling Piece: burst it before it regrows");

        // Damage over an area: 3+ enemies bunched within 12 y of one of them (Celestial Sand: 18 y).
        // Only real targets: 09:07:50 a Fang of Water went at "10 enemies" that were the Gargoyle's Maladies -
        // untargetable casters.
        var real = enemies.Where(e => e.IsTargetable && e.MaxHp > 100).ToList();
        var bunch = real.Select(e => (E: e, N: real.Count(o => System.Numerics.Vector3.Distance(o.Position, e.Position) <= 12)))
                           .OrderByDescending(x => x.N).FirstOrDefault();
        bool IsDamage(string n) => n.StartsWith("Fang of") || n == "Vampiric Fang" || n == "Celestial Sand";
        // The First Master's Board: the damage items wait for the Treant's Sapling Piece (it regrows unless it dies
        // within ~10 s of spawning: 2026-12-18 it was alive at all 17 Treant KOs and dead in the clears). 12:13 a
        // Vampiric Fang went into the Treant's Slugs. Before the Treant fight they're held; after it (the boss,
        // Borgny) they're free again.
        // 2026-12-19 a Fang of Wind sat held through the Morbol while you were KO'd there (23 of 23 runs): only
        // the last damage item waits, and none while you're under 45%.
        var holdForSapling = Plugin.ClientState.TerritoryType == 1342 && !treantDone
                             && !enemies.Any(e => e.Name.TextValue == "Sapling Piece")
                             && slots.Count(sl => sl.Name.StartsWith("Fang of") || sl.Name == "Vampiric Fang" || sl.Name == "Celestial Sand") <= 1
                             && myHp >= 45;
        if (enemies.Any(e => e.Name.TextValue == "Strix Piece")) treantSeen = treantDone = false;   // move 1: a new run
        if (enemies.Any(e => e.Name.TextValue == "Treant Piece")) treantSeen = true;
        if (treantSeen && !enemies.Any(e => e.Name.TextValue == "Treant Piece")) treantDone = true;
        if (!holdForSapling && bunch.E != null && bunch.N >= 3 && Find(IsDamage) is { } aoe)
            return UseItem(aoe, bunch.E, $"{bunch.N} enemies bunched around {bunch.E.Name}");

        // Big fights (an enemy with 5000+ HP: the elite and the boss) get the buffs, once each per fight.
        var big = enemies.Where(e => e.MaxHp >= 5000).OrderByDescending(e => e.MaxHp).FirstOrDefault();
        if (big == null) return false;
        // With the board runner going, only the last space is the boss: 0.4.2 spent the Fangs on the elites
        // ("Ogre Piece", "Arch Demon Piece") as "leftovers" before the boss.
        var bossFight = atBoss || (enemies.All(e => e == big || e.MaxHp * 4 <= big.MaxHp) && big.MaxHp >= 10000
                        && (!BoardRunner.AnyRunning || BoardRunner.NextIsBoss));
        (int Slot, string Name)? Once(string part) => Find(n => n.Contains(part) && !usedThisFight.Contains(n));
        bool Buff((int Slot, string Name) it, IBattleChara on, string why) { usedThisFight.Add(it.Name); return UseItem(it, on, why); }
        var tank = familiar != null && famHp >= 35 ? (IBattleChara)familiar : me;
        if (bossFight && Once("Reraiser") is { } rr) return Buff(rr, me, "boss fight: reraise");
        if (Once("Tannin") is { } tannin) return Buff(tannin, tank, $"{tank.Name} tanks {big.Name}");
        if (Once("Tome of the Impervious") is { } blink) return Buff(blink, tank, $"{tank.Name} tanks {big.Name}");
        if (Once("Tempered Constitution") is { } con) return Buff(con, tank, $"{tank.Name} tanks {big.Name}");
        if (Once("Beast Potion Kit") is { } kit) return Buff(kit, me, $"auto-potion for {big.Name}");
        // [Assumption] you deal most of the damage, so the damage buffs go on you.
        if (Once("Crucible Stimulant") is { } stim) return Buff(stim, me, $"faster recasts for {big.Name}");
        if (Once("Potion of Tempered Strength") is { } str) return Buff(str, me, $"damage for {big.Name}");
        if (Once("Potion of Tempered Intensity") is { } crit) return Buff(crit, me, $"crits for {big.Name}");
        if (Once("Vampiric Essence") is { } vamp) return Buff(vamp, tank, $"life siphon for {big.Name}");
        // The boss is the last fight of the board: everything left goes into it (the owner, 2026-12-14: "make sure
        // we're using all of our items, especially at the boss" - the Guttler went down with a Reraiser and a
        // Merchant's Eye still on the bar, because the helper didn't know it was the boss).
        if (bossFight)
        {
            if (!holdForSapling && Find(IsDamage) is { } dmg) return UseItem(dmg, big, $"leftover damage item into {big.Name}");
            foreach (var part in new[] { "Potion of Tempered Magic", "Potion of Tempered Evasion", "Tome of Reflection" })
                if (Once(part) is { } extra) return Buff(extra, part.Contains("Reflection") ? tank : me, $"leftover for {big.Name}");
        }
        return false;
    }

    /// <summary>The board's boss is in this fight (by name - its HP doesn't always dwarf its adds').</summary>
    /// <summary>Raidwides on the Second Master's Board (BossMod Reborn's RaidwideCast components, 05SecondMasterBoard).</summary>
    private static readonly HashSet<string> HeavyRaidwides = new(StringComparer.OrdinalIgnoreCase)
        { "Atomic Ray", "Toxic Tantrum", "Void Paralyze III", "Ripples of Gloom", "Veil of Darkness", "Forsaken Fount",
          "Curtains for Rank 5", "Infernal Pain", "Numeric Riddle", "Mnemonic Riddle", "Flare" };

    private static bool IsBossFight(List<IBattleNpc> enemies) =>
        enemies.Any(e => Elements.Bosses.Contains(e.Name.TextValue))
        || Plugin.ObjectTable.OfType<IBattleNpc>().Any(n => (byte)n.BattleNpcKind == 5 && Elements.Bosses.Contains(n.Name.TextValue));

    private bool UseItem((int Slot, string Name) item, IGameObject target, string why)
    {
        var hud = UiAddon("XBMContentsMainHUD");
        if (hud == null) return false;
        itemTargetBack = Plugin.TargetManager.Target?.GameObjectId ?? 0;
        Plugin.TargetManager.Target = target;
        itemSlot = item.Slot;
        itemPending = item.Name;
        itemStep = 2;
        lastItem = DateTime.UtcNow;
        Note($"{item.Name} (slot {item.Slot}): {why}.");
        return true;
    }

    private int itemSlot;
    private DateTime sandAt = DateTime.MinValue;
    private DateTime menuAt;
    private string itemPending = "", lastItemName = "";
    private DateTime lastItemUsed;
    private readonly Dictionary<string, DateTime> blockedItem = new();

    /// <summary>
    /// The context menu's entries in the order its callback counts them. 0.4.2 read the list rows and got the
    /// whole pool of inventory menu rows (Desynthesis, Cast Glamour, other plugins' entries...) with stale text,
    /// so "Use" was found only 31 times in 252. The menu's own values hold the entries as strings from value 7
    /// on [Assumption: Dalamud's context-menu layout]; failing that, the visible rows top to bottom.
    /// </summary>
    private static List<string> MenuEntries(AtkUnitBase* menu)
    {
        var values = new List<string>();
        for (var i = 0; i < menu->AtkValuesCount && i < 64; i++)
        {
            var v = &menu->AtkValues[i];
            var t = v->Type.ToString();
            var ptr = *(nint*)((byte*)v + 8);
            values.Add(t.Contains("String") ? (ptr == 0 ? "" : MemoryHelper.ReadSeStringNullTerminated(ptr).TextValue)
                     : v->Type == AtkValueType.Int ? $"#{v->Int}" : v->Type == AtkValueType.UInt ? $"#{v->UInt}" : "#");
        }
        var fromValues = values.Skip(7).TakeWhile(t => !t.StartsWith('#')).Select(t => t.Trim()).ToList();
        List<string> entries;
        string how;
        if (fromValues.Count > 0) { entries = fromValues; how = "values"; }
        else
        {
            entries = new();
            for (var i = 0; i < menu->UldManager.NodeListCount; i++)
            {
                var n = menu->UldManager.NodeList[i];
                if (n == null || (int)n->Type < 1000) continue;
                var comp = ((AtkComponentNode*)n)->Component;
                if (comp == null || comp->GetComponentType() != ComponentType.List) continue;
                var list = (AtkComponentList*)comp;
                var rows = new List<(float Y, string Text)>();
                for (var r = 0; r < list->AllocatedItemRendererListLength; r++)
                {
                    var renderer = list->ItemRendererList[r].AtkComponentListItemRenderer;
                    if (renderer == null) continue;
                    var owner = ((AtkComponentBase*)renderer)->OwnerNode;
                    if (owner == null || !owner->AtkResNode.IsVisible()) continue;
                    var texts = new List<BoardRunner.UiText>();
                    BoardRunner.CollectTexts(&((AtkComponentBase*)renderer)->UldManager, texts);
                    if (texts.Count > 0) rows.Add((owner->AtkResNode.ScreenY, texts.OrderBy(t => t.X).First().Text));
                }
                entries.AddRange(rows.OrderBy(r => r.Y).Select(r => r.Text));
            }
            how = "visible rows";
        }
        Plugin.Log.Information($"Beastmaster Helper Crucible: item menu [{string.Join(" | ", entries)}] ({how}; values {string.Join(" ", values.Take(16))})");
        return entries;
    }

    private static AtkUnitBase* UiAddon(string name)
    {
        var mgr = FFXIVClientStructs.FFXIV.Client.UI.RaptureAtkUnitManager.Instance();
        if (mgr == null) return null;
        var a = mgr->GetAddonByName(name);
        return a != null && a->IsVisible ? a : null;
    }

    private static void FireInts(AtkUnitBase* a, params int[] args)
    {
        var values = stackalloc AtkValue[args.Length];
        for (var i = 0; i < args.Length; i++) { values[i] = default; values[i].Type = AtkValueType.Int; values[i].Int = args[i]; }
        a->FireCallback((uint)args.Length, values, true);
    }

    // ---- Directional Parry (status 680) ----------------------------------------------------------
    // The status's param is the parrying sides: front 1, back 2, left 4, right 8 (BossMod Reborn's
    // DirectionalParry component; e.g. 0x7 = front, back and left, so hit it from the right). Seen on the
    // First Board's Bone Knight. Standing on a parrying side: Combat Pilot is held and BossMod's movement is
    // paused while you walk round to an open side (back first), then both carry on.

    private const uint DirectionalParry = 680;
    // ---- Dodging ---------------------------------------------------------------------------------------
    // BossMod Reborn has no modules for the Crucible, so its AI never dodged anything there (the Third Board's
    // Cavalier Piece: Steelripper, a 120-degree frontal cone, 7 s cast; Feinted Cavalier copies: Menace, a very
    // large circle; Valfodr lines - guides, 2026-12-13). Every enemy cast's shape comes from the game's own action
    // data (CastType: 2 circle, 3/13 cone, 4/12 line, 10 donut; EffectRange; XAxisModifier = line width); when you
    // stand in one, walk to the nearest spot within 20 y that's outside all of them.

    // Shapes after BossMod Reborn's own guesswork for fights it has no module for (AIHintsBuilder.GuessShape,
    // read 2026-12-13): it watches the hidden helper actors (BattleNpc sub-kind 11 - the real casters of most
    // area attacks; 0.9.x only watched the visible enemies, whose casts carry no shape) as well as enemies;
    // shape from the action's CastType, size from EffectRange / XAxisModifier, a cone's angle from its omen's
    // file name ("...fan120..."), placed at the cast's target location with the cast's rotation.
    private readonly record struct Zone(int Shape, System.Numerics.Vector2 Origin, float Facing, float Range, float Width, float Angle, System.Numerics.Vector2 End, string What);

    /// <summary>
    /// The fight's arena, from BossMod Reborn's Crucible scripts (Modules/Global/CrucibleOfTheUnbroken, read
    /// 2026-12-13, all five boards re-read 2026-12-20). Most fights are a 40 y square centred on (120, 0) or a
    /// 20 y-radius circle centred on (120, -420). Before 0.17.27 every other arena counted as "unknown, don't
    /// guess", so a dodge or push-stand there could pick a spot past the edge. Those are, by BossMod's numbers:
    /// a 40 x 30 rectangle on (520, 0) (Arch Demon, Taurus, Wyvern, the First Master's Golem, the Second Master's
    /// Drake); the bosses' room on (520, -420), 20 x 40 plus small alcoves (Pas de Seul, Guttler, Lauda - the
    /// alcoves are left out, so it errs inside); a 22 y circle on (520, -420) for the Loosefrox (told apart from
    /// the boss room by the Loosefrox being there); and a 20 y circle on (920, -420) (Borgny). The edge is the arena's killing damage, so keep an inset.
    /// Circle: HalfX is the radius.
    /// </summary>
    private static (System.Numerics.Vector2 Centre, bool Square, float HalfX, float HalfZ) Arena(System.Numerics.Vector2 here)
    {
        (System.Numerics.Vector2 C, bool Sq, float Hx, float Hz)[] known =
        {
            (new System.Numerics.Vector2(120, 0), true, 20f, 20f),
            (new System.Numerics.Vector2(120, -420), false, 20f, 20f),
            (new System.Numerics.Vector2(520, 0), true, 19.5f, 14.8f),     // BossMod: 20 x 14.8 to 19.5 x 15 across the scripts; the smaller of each
            (new System.Numerics.Vector2(520, -420), true, 10f, 20f),
            (new System.Numerics.Vector2(920, -420), false, 20f, 20f),
        };
        var best = known.OrderBy(k => System.Numerics.Vector2.Distance(here, k.C)).First();
        // The Loosefrox shares the boss room's spot but is a 22 y circle: told apart by the Loosefrox being there.
        if (best.C.X == 520 && best.C.Y == -420 && LoosefroxHere()) return (best.C, false, 22f, 22f);
        return (best.C, best.Sq, best.Hx, best.Hz);
    }

    private static DateTime loosefroxAt = DateTime.MinValue;
    private static bool loosefrox;
    private static bool LoosefroxHere()
    {
        if ((DateTime.UtcNow - loosefroxAt).TotalSeconds < 2) return loosefrox;
        loosefroxAt = DateTime.UtcNow;
        loosefrox = Plugin.ObjectTable.OfType<IBattleNpc>().Any(n => n.Name.TextValue == "Loosefrox Inkyjots");
        return loosefrox;
    }

    private static bool InArena(System.Numerics.Vector2 p, System.Numerics.Vector2 here, float inset = 1.5f)
    {
        var (c, square, hx, hz) = Arena(here);
        if (System.Numerics.Vector2.Distance(here, c) > 40) return true; // not one of the known arenas: don't guess
        var d = p - c;
        return square ? MathF.Abs(d.X) <= hx - inset && MathF.Abs(d.Y) <= hz - inset : d.Length() <= hx - inset;
    }

    private bool dodging;
    private DateTime lastDodgeWalk;
    private string lastDodge = "";

    private static bool Inside(Zone z, System.Numerics.Vector2 p)
    {
        var d = p - z.Origin;
        var dist = d.Length();
        var f = new System.Numerics.Vector2(MathF.Sin(z.Facing), MathF.Cos(z.Facing));
        switch (z.Shape)
        {
            case 2: case 5: return dist <= z.Range;                                     // circle
            case 10: return dist <= z.Range && dist >= 3;                               // donut (inner 3, as BMR)
            case 3: case 13:                                                            // cone
                if (dist > z.Range) return false;
                if (dist < 0.5f) return true;
                return System.Numerics.Vector2.Dot(System.Numerics.Vector2.Normalize(d), f) >= MathF.Cos(z.Angle / 2);
            case 4: case 12:                                                            // rectangle ahead
            {
                var along = System.Numerics.Vector2.Dot(d, f);
                var across = MathF.Abs(d.X * f.Y - d.Y * f.X);
                return along >= 0 && along <= z.Range && across <= z.Width / 2;
            }
            case 11:                                                                    // cross
            {
                var along = System.Numerics.Vector2.Dot(d, f);
                var across = d.X * f.Y - d.Y * f.X;
                return (MathF.Abs(along) <= z.Range && MathF.Abs(across) <= z.Width / 2) || (MathF.Abs(across) <= z.Range && MathF.Abs(along) <= z.Width / 2);
            }
            case 8:                                                                     // charge: caster to target spot
            {
                var seg = z.End - z.Origin;
                var len = seg.Length();
                if (len < 0.1f) return dist <= z.Width / 2;
                var u = seg / len;
                var along = System.Numerics.Vector2.Dot(d, u);
                var across = MathF.Abs(d.X * u.Y - d.Y * u.X);
                return along >= 0 && along <= len && across <= z.Width / 2;
            }
            default: return false;
        }
    }

    /// <summary>The enemies and hidden helpers casting right now, with where and which way the cast points.</summary>
    private static List<(IBattleNpc Npc, uint Action, System.Numerics.Vector2 Loc, float Rot)> Casters()
    {
        var list = new List<(IBattleNpc, uint, System.Numerics.Vector2, float)>();
        foreach (var n in Plugin.ObjectTable.OfType<IBattleNpc>().Where(n => (byte)n.BattleNpcKind is 5 or 11 && n.IsCasting))
        {
            var bc = (FFXIVClientStructs.FFXIV.Client.Game.Character.BattleChara*)n.Address;
            var ci = bc->GetCastInfo();
            var loc = ci == null ? new System.Numerics.Vector2(n.Position.X, n.Position.Z) : new System.Numerics.Vector2(ci->TargetLocation.X, ci->TargetLocation.Z);
            if (loc == System.Numerics.Vector2.Zero) loc = new System.Numerics.Vector2(n.Position.X, n.Position.Z);
            list.Add((n, n.CastActionId, loc, bc->CastRotation));
        }
        return list;
    }

    private static float ConeAngle(Lumina.Excel.Sheets.Action a)
    {
        var path = a.Omen.ValueNullable?.Path.ExtractText() ?? "";
        var i = path.IndexOf("fan", StringComparison.Ordinal);
        return i >= 0 && i + 6 <= path.Length && int.TryParse(path.AsSpan(i + 3, 3), out var deg) ? deg * MathF.PI / 180 : MathF.PI; // unknown: 180
    }

    private List<Zone> Zones(IBattleChara me)
    {
        var zones = new List<Zone>();
        var sheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>();
        foreach (var (n, id, loc, rot) in Casters())
        {
            if (sheet.GetRowOrDefault(id) is not { } a) continue;
            int shape = a.CastType;
            var range = (float)a.EffectRange;
            var width = (float)a.XAxisModifier;
            if (shape == 1) continue;                                  // single target
            if (shape is 2 or 5 && range >= 30) continue;              // raidwide: nothing to dodge
            var hb = n.HitboxRadius;
            var me2 = new System.Numerics.Vector2(n.Position.X, n.Position.Z);
            var z = shape switch
            {
                2 => new Zone(2, loc, rot, range, 0, 0, default, ""),
                5 => new Zone(5, loc, rot, range + hb, 0, 0, default, ""),
                3 => new Zone(3, loc, rot, range + hb, 0, ConeAngle(a), default, ""),
                13 => new Zone(13, loc, rot, range, 0, ConeAngle(a), default, ""),
                4 => new Zone(4, loc, rot, range + hb, width, 0, default, ""),
                12 => new Zone(12, loc, rot, range, width, 0, default, ""),
                10 => new Zone(10, loc, rot, range, 0, 0, default, ""),
                11 => new Zone(11, loc, rot, range, width, 0, default, ""),
                8 => new Zone(8, me2, rot, 0, width, 0, loc, ""),
                _ => (Zone?)null,
            };
            if (z is not { } zz) continue;
            zones.Add(zz with { Range = zz.Range + 0.5f, Width = zz.Width + 1f,
                                What = $"{(n.MaxHp <= 100 ? "hidden " : "")}{n.Name}'s {a.Name.ExtractText()} (shape {shape}, {range:0} y{(width > 0 ? $" x {width:0}" : "")}{(shape is 3 or 13 ? $", {zz.Angle * 180 / MathF.PI:0} deg" : "")}, at {loc.X:0},{loc.Y:0})" });
        }
        return zones;
    }

    // ---- Tsunami (Third Board, Sahagin Piece) ----------------------------------------------------------
    // BossMod Reborn's Ymir script: the arena is a 40 y square on (120, 0), Tsunami is a hidden caster's 60 y wide
    // wall that pushes you 35 y straight across. So the only ground that survives it is the strip 15-20 y from the
    // centre on the wave's side; 0.12.0 stood at 15.5 y and would have landed 0.5 y from the far edge - the same
    // foot-in-the-edge BossMod gets, because its safe zone has no margin. Now: 18.5 y out (1.5 y from the near
    // edge), landing 3.5 y inside the far one. With Vileskin up (Vile kinship) you're not pushed at all: stay put.
    private const float TsunamiPush = 35f, TsunamiStand = 18.5f;
    private DateTime tsunamiUntil;
    private System.Numerics.Vector2 tsunamiSpot;

    private bool tsunamiHold, pushHold;

    private void EndTsunami()
    {
        // 0.12.0-0.13.0 only let go in the last 0.3 s of the cast; a tick that missed that window (a KO, the
        // Ring of Sacrifice revive) left BossMod forbidden to move and Combat Pilot paused for the rest of the
        // fight - 2026-12-14 07:00:45-07:01:34 you stood at one spot under every Water II.
        if (!tsunamiHold) return;
        tsunamiHold = false; pushHold = false;
        pilot.Resume();
        if (!lastBossHold) try { Plugin.CommandManager.ProcessCommand("/bmrai forbidmovement off"); } catch (Exception) { }
    }

    private static bool HasStatus(IBattleChara c, string name) =>
        c.StatusList.Any(st => st.StatusId != 0 && string.Equals(st.GameData.ValueNullable?.Name.ExtractText(), name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Knockbacks on the first three boards (BossMod Reborn's scripts) that Vileskin nullifies.</summary>
    private static readonly HashSet<string> Knockbacks = new(StringComparer.OrdinalIgnoreCase)
        { "Tsunami", "Shockwave", "Crushing Blade", "Landslip", "Typhoon", "Beastly Aura",
          // The Master's Boards (every [PreferredKinship(Vile)] in BossMod's Crucible scripts, read 2026-12-18).
          // 2026-12-17/18 the Strix Plume's Aero III (25 y) and the Morbol's Tremblor (10 y) put you into the arena
          // wall in all four runs: the wall's hit plus Bleeding, 1,500-2,500 HP a fight.
          "Aero III", "Tremblor", "Fivefold Fallout", "Obliterate", "Thermobaric Charge", "Touchdown", "Swing Round",
          "Water III", "Fiery Fury", "Meltdown", "Cauterize", "Guttler Glutter", "Unseen Force" };

    /// <summary>
    /// Knockbacks pushed straight away from their caster, and how far (BossMod's SimpleKnockbacks). Without
    /// Vileskin up, the helper stands where the push lands inside the arena.
    /// </summary>
    private static readonly Dictionary<string, float> PushFrom = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Tremblor"] = 10, ["Aero III"] = 25, ["Typhoon"] = 10, ["Guttler Glutter"] = 20, ["Thermobaric Charge"] = 40,
        ["Water III"] = 20, ["Swing Round"] = 20, ["Obliterate"] = 17, ["Fiery Fury"] = 15,
    };

    // ---- What each fight wants you to borrow (BossMod Reborn's [PreferredKinship] per script) ----------
    private static readonly Dictionary<string, string> Kinships = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Bone Bishop"] = "Soul (interrupt Bone Knight's Ossify), Wave (remove its Damage Up), Ash (cleanse Windburn)",
        ["Banemite Piece"] = "Ash (cleanse Poison)",
        ["Pas de Seul"] = "Soul (interrupt Fanaticism), Wave (remove its Damage Up), Ash (cleanse Poison)",
        ["Piscodemon Piece"] = "Wave (remove Clear Mind's Damage Up)",
        ["Aetheric Charge Piece"] = "Soul (interrupt Void Paralyze), Ash (cleanse Paralysis)",
        ["Loosefrox Inkyjots"] = "Wave (remove Popoto Skin), Ash (cleanse Blind)",
        ["Wyvern Piece"] = "Vile (ignore Typhoon's knockback)",
        ["Younger Tablitaur Piece"] = "Soul (interrupt Rallying Cheer), Wave (remove its Damage Up), Vile (ignore Shockwave). Kill both together: one dying early enrages the other",
        ["Cavalier Piece"] = "Vile (ignore Crushing Blade's knockback)",
        ["Guttler the Gutter"] = "Vile (ignore Beastly Aura's knockbacks), Ash (cleanse Poison)",
        ["Lakhamu Piece"] = "Vile (ignore Landslip's knockback)",
        ["Ymir Piece"] = "Soul (interrupt Dreadwash), Vile (ignore Tsunami's knockback). Break the Ymir's shell before hitting it",
        ["Zu Piece"] = "Soul (interrupt Pullet Piece's Caustic Vomit)",
        // Second Master's Board (BossMod Reborn's [PreferredKinship], 05SecondMasterBoard, read 2026-12-20).
        ["Flauros Piece"] = "Ash (cleanse Erratic Blaster's paralysis)",
        ["Mindflayer Piece"] = "Ash (cleanse Void Paralyze III's paralysis). Myconids die only inside the water puddles",
        ["Boogyman Piece"] = "Vile (ignore Swing Round's knockback), Ash (cleanse Ripples of Gloom's blind)",
        ["Atomos Piece"] = "Vile (ignore Shockwave and Water III)",
        ["Drake Piece"] = "Wave (remove Blaze Spikes). Don't hit it while Blaze Spikes is up",
        ["Durga Piece"] = "Vile (ignore Thermobaric Charge). Atomic Ray goes past your familiar's cover",
        ["Medusa Piece"] = "Soul (interrupt the Lamias' Raise). Never get petrified by its baited cone",
        ["Chimera Piece"] = "Ash (cleanse poison, frostbite and Ball Lightning's paralysis)",
        ["Gigantis Piece"] = "Soul (interrupt Camaraderie and the slimes' Rupture)",
        ["Lauda the Spellcleaver"] = "Vile (ignore Beastly Aura, Unseen Force and Guttler Glutter). Kill Thanatos before Infernal Pain ends",
    };

    private readonly HashSet<string> kinshipSaid = new();

    private void KinshipCallout()
    {
        foreach (var n in Plugin.ObjectTable.OfType<IBattleNpc>().Where(n => (byte)n.BattleNpcKind == 5 && !n.IsDead))
            if (Kinships.TryGetValue(n.Name.TextValue, out var k) && kinshipSaid.Add(n.Name.TextValue))
                Callout($"{n.Name}: borrow {k}.");
    }

    private bool Tsunami(IBattleChara me)
    {
        var here = new System.Numerics.Vector2(me.Position.X, me.Position.Z);
        var centre = Arena(here).Centre;
        if (tsunamiHold && DateTime.UtcNow > tsunamiUntil) EndTsunami();
        // Vileskin up: Tsunami isn't walked for. The other pushes are (below): 2026-12-18 09:36 and 10:00 Vileskin
        // was up when the Strix Plume's Aero III landed and you were pushed into the wall anyway.
        if (HasStatus(me, "Vileskin") && !pushHold) { tsunamiUntil = DateTime.MinValue; EndTsunami(); return PushStand(me, here); }
        if (DateTime.UtcNow > tsunamiUntil)
        {
            var cast = Plugin.ObjectTable.OfType<IBattleNpc>().FirstOrDefault(n => n.IsCasting && (byte)n.BattleNpcKind is 5 or 11
                && (Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(n.CastActionId)?.Name.ExtractText() ?? "") == "Tsunami");
            if (cast == null) return PushStand(me, here);
            // The wall: the hidden helper farthest from the centre (it sits on the edge the wave comes from).
            var wall = Plugin.ObjectTable.OfType<IBattleNpc>().Where(n => (byte)n.BattleNpcKind == 11)
                .Select(n => new System.Numerics.Vector2(n.Position.X, n.Position.Z))
                .OrderByDescending(p => System.Numerics.Vector2.Distance(p, centre)).FirstOrDefault();
            if (System.Numerics.Vector2.Distance(wall, centre) < 15) { Callout("Tsunami: couldn't tell which wall - stand against the wall it comes from."); tsunamiUntil = DateTime.UtcNow.AddSeconds(9); tsunamiSpot = here; return false; }
            var dir = System.Numerics.Vector2.Normalize(wall - centre);
            var side = new System.Numerics.Vector2(dir.Y, -dir.X);
            var lateral = Math.Clamp(System.Numerics.Vector2.Dot(here - centre, side), -15f, 15f);
            tsunamiSpot = centre + dir * TsunamiStand + side * lateral; // lands at TsunamiStand - TsunamiPush (-16.5 y)
            tsunamiUntil = DateTime.UtcNow.AddSeconds(cast.TotalCastTime - cast.CurrentCastTime + 1);
            Callout($"Tsunami from the {(MathF.Abs(dir.X) > MathF.Abs(dir.Y) ? (dir.X > 0 ? "east" : "west") : (dir.Y > 0 ? "south" : "north"))} wall: going to stand against it.");
            tsunamiHold = true;
            pilot.Pause();
            try { Plugin.CommandManager.ProcessCommand("/bmrai forbidmovement on"); } catch (Exception) { }
        }
        if (DateTime.UtcNow > tsunamiUntil.AddSeconds(-0.3) || System.Numerics.Vector2.Distance(here, tsunamiSpot) < 1)
        {
            if (DateTime.UtcNow > tsunamiUntil) { EndTsunami(); return false; }
            travel.Stop();
            return true; // stay put for the push
        }
        Status = "Tsunami: moving to the wall";
        if ((DateTime.UtcNow - lastDodgeWalk).TotalSeconds > 0.4) { lastDodgeWalk = DateTime.UtcNow; travel.Walk(new System.Numerics.Vector3(tsunamiSpot.X, me.Position.Y, tsunamiSpot.Y)); }
        return true;
    }

    /// <summary>
    /// A knockback straight away from its caster (Tremblor, Aero III...) with no Vileskin up: stand where the push
    /// lands at least 2.5 y inside the arena - the nearest such spot, on a line out from the caster. Uses the
    /// Tsunami hold (Combat Pilot and BossMod's movement paused until the cast lands).
    /// </summary>
    private bool PushStand(IBattleChara me, System.Numerics.Vector2 here)
    {
        var cast = Plugin.ObjectTable.OfType<IBattleNpc>().Where(n => n.IsCasting && (byte)n.BattleNpcKind is 5 or 11)
            .Select(n => (N: n, Name: Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(n.CastActionId)?.Name.ExtractText() ?? ""))
            .Where(c => PushFrom.ContainsKey(c.Name) && c.N.TotalCastTime - c.N.CurrentCastTime > 0.8f)
            .OrderBy(c => c.N.TotalCastTime - c.N.CurrentCastTime).FirstOrDefault();
        if (cast.N == null) return false;
        var push = PushFrom[cast.Name];
        var src = new System.Numerics.Vector2(cast.N.Position.X, cast.N.Position.Z);
        bool Lands(System.Numerics.Vector2 p)
        {
            var away = p - src;
            var u = away.LengthSquared() < 0.01f ? System.Numerics.Vector2.UnitY : System.Numerics.Vector2.Normalize(away);
            return InArena(p, here) && InArena(p + u * push, here, 2.5f);
        }
        if (Lands(here)) return false;
        System.Numerics.Vector2? best = null;
        for (var r = 1.5f; r <= 20f; r += 1.5f)
            for (var k = 0; k < 36; k++)
            {
                var a = k * MathF.PI * 2 / 36;
                var p = src + new System.Numerics.Vector2(MathF.Sin(a), MathF.Cos(a)) * r;
                if (Lands(p) && (best == null || System.Numerics.Vector2.Distance(p, here) < System.Numerics.Vector2.Distance(best.Value, here))) best = p;
            }
        if (best == null) { Callout($"{cast.Name}: no spot where its {push:0} y push stays inside - Vileskin would have been the answer."); tsunamiUntil = DateTime.UtcNow.AddSeconds(cast.N.TotalCastTime - cast.N.CurrentCastTime + 0.5); tsunamiSpot = here; return false; }
        tsunamiSpot = best.Value;
        tsunamiUntil = DateTime.UtcNow.AddSeconds(cast.N.TotalCastTime - cast.N.CurrentCastTime + 0.6);
        Note($"{cast.N.Name}'s {cast.Name} pushes {push:0} y: moving {System.Numerics.Vector2.Distance(here, best.Value):0} y so it lands inside the arena .");
        tsunamiHold = true; pushHold = true;
        pilot.Pause();
        try { Plugin.CommandManager.ProcessCommand("/bmrai forbidmovement on"); } catch (Exception) { }
        if ((DateTime.UtcNow - lastDodgeWalk).TotalSeconds > 0.4) { lastDodgeWalk = DateTime.UtcNow; travel.Walk(new System.Numerics.Vector3(best.Value.X, me.Position.Y, best.Value.Y)); }
        return true;
    }

    private bool Dodge(IBattleChara me)
    {
        var zones = Zones(me);
        var here = new System.Numerics.Vector2(me.Position.X, me.Position.Z);
        var hits = zones.Where(z => Inside(z, here)).ToList();
        if (hits.Count == 0) { EndDodge(); return false; }

        // The nearest safe spot inside the arena: rings 2-20 y around you, 24 directions each. The Crucible's
        // arenas are centred on (120, 0) (every Third Board cast centre and copy sat within ~22 y of it); 0.9.1
        // walked 16 y out of a Dreadwash at the centre and over the edge into the arena's killing damage.
        System.Numerics.Vector2? safe = null;
        for (var r = 2f; r <= 20f && safe == null; r += 2f)
            for (var k = 0; k < 24 && safe == null; k++)
            {
                var ang = k * MathF.PI * 2 / 24;
                var p = here + new System.Numerics.Vector2(MathF.Sin(ang), MathF.Cos(ang)) * r;
                if (InArena(p, here) && !zones.Any(z => Inside(z, p))) safe = p;
            }
        if (safe == null) { Status = $"Dodge: no safe spot from {string.Join(", ", hits.Select(h => h.What))}"; return false; }

        if (!dodging)
        {
            dodging = true;
            pilot.Pause();
            try { Plugin.CommandManager.ProcessCommand("/bmrai forbidmovement on"); } catch (Exception) { }
        }
        var what = string.Join(", ", hits.Select(h => h.What));
        if (what != lastDodge) { lastDodge = what; Note($"Dodging {what}: moving {System.Numerics.Vector2.Distance(here, safe.Value):0} y."); }
        Status = $"Dodging {what}";
        if ((DateTime.UtcNow - lastDodgeWalk).TotalSeconds > 0.4)
        {
            lastDodgeWalk = DateTime.UtcNow;
            travel.Walk(new System.Numerics.Vector3(safe.Value.X, me.Position.Y, safe.Value.Y));
        }
        return true;
    }

    private void EndDodge()
    {
        if (!dodging) return;
        dodging = false; lastDodge = "";
        travel.Stop();
        if (!lastBossHold) try { Plugin.CommandManager.ProcessCommand("/bmrai forbidmovement off"); } catch (Exception) { }
        pilot.Resume();
    }

    private bool parryHold;
    private DateTime lastParryWalk;

    private bool Parry(IBattleChara me)
    {
        var target = Plugin.TargetManager.Target as IBattleNpc;
        var st = target?.StatusList.FirstOrDefault(x => x.StatusId == DirectionalParry);
        var blocked = st == null ? 0 : st.Param & 0xF;
        if (target == null || blocked == 0 || blocked == 0xF) { EndParryHold(); return false; }

        var facing = new System.Numerics.Vector2(MathF.Sin(target.Rotation), MathF.Cos(target.Rotation));
        var left = new System.Numerics.Vector2(facing.Y, -facing.X);
        var dirs = new (int Side, string Name, System.Numerics.Vector2 Dir)[] { (2, "back", -facing), (4, "left", left), (8, "right", -left), (1, "front", facing) };
        var to = new System.Numerics.Vector2(me.Position.X - target.Position.X, me.Position.Z - target.Position.Z);
        var toN = to.Length() < 0.01f ? -facing : System.Numerics.Vector2.Normalize(to);
        var fwd = System.Numerics.Vector2.Dot(toN, facing);
        var mySide = fwd > 0.7071f ? 1 : fwd < -0.7071f ? 2 : System.Numerics.Vector2.Dot(toN, left) > 0 ? 4 : 8;
        if ((blocked & mySide) == 0) { EndParryHold(); return false; }

        var open = dirs.FirstOrDefault(d => (blocked & d.Side) == 0);
        var r = target.HitboxRadius + 1.5f;
        var spot = new System.Numerics.Vector3(target.Position.X + open.Dir.X * r, me.Position.Y, target.Position.Z + open.Dir.Y * r);
        if (!parryHold)
        {
            parryHold = true;
            pilot.Pause();
            try { Plugin.CommandManager.ProcessCommand("/bmrai forbidmovement on"); } catch (Exception) { }
            Note($"{target.Name} is parrying from the {string.Join("/", dirs.Where(d => (blocked & d.Side) != 0).Select(d => d.Name))}: moving to its {open.Name}.");
        }
        Status = $"Parry: moving to {target.Name}'s {open.Name}";
        if ((DateTime.UtcNow - lastParryWalk).TotalSeconds > 0.4) { lastParryWalk = DateTime.UtcNow; travel.Walk(spot); }
        return true;
    }

    private void EndParryHold()
    {
        if (!parryHold) return;
        parryHold = false;
        travel.Stop();
        try { Plugin.CommandManager.ProcessCommand("/bmrai forbidmovement off"); } catch (Exception) { }
        pilot.Resume();
    }

    // Not Cloud Skim: it's a 10 y dash the way you face (FFXIV Wiki: "Move quickly in the selected direction"),
    // not a defence - 2026-12-14 12:43:42 it took you to the Catoblepas arena's wall at 17% HP.
    private static readonly HashSet<string> Defensive = new() { "Beastskin", "Vileskin", "Scaleskin", "Scouring Ash" };

    private readonly Dictionary<string, DateTime> lastBeastMode = new();

    private bool BeastMode(ActionManager* am, IBattleChara me, double myHp, double famHp, List<IBattleNpc> enemies)
    {
        var bm = ActionId("Beast Mode");
        if (bm == 0) return false;
        var now = am->GetAdjustedActionId(bm);
        if (now == bm) return false;
        var name = Plugin.DataManager.GetExcelSheet<Action>().GetRowOrDefault(now)?.Name.ExtractText() ?? "";
        ulong target;
        // Once per 20 s each: Cloud Skim went off every 3 s in 0.4.0 (the game takes it again straight away).
        if (lastBeastMode.TryGetValue(name, out var at) && (DateTime.UtcNow - at).TotalSeconds < 20) return false;
        // Soul Crush interrupts (FFXIV Wiki): saved for an interruptible cast - the Third Board's Sahagin Piece
        // casts Dreadwash (8 s, everyone gets Hysteria and runs about - 2026-12-13 that ran you off the arena).
        if (name == "Soul Crush")
        {
            var caster = enemies.FirstOrDefault(e => e.IsCasting && e.IsCastInterruptible);
            // A fight with nothing to interrupt: it's 300 potency (Combat Pilot leaves it to the helper in the Crucible).
            if (caster == null && !FightKinships(enemies).Contains("Soulkin") && Plugin.TargetManager.Target is IBattleNpc t && enemies.Contains(t)) caster = t;
            if (caster == null) return false;
            target = caster.GameObjectId;
        }
        // Vileskin nullifies knockbacks for 15 s (90 s recast): save it for a knockback cast about to land.
        else if (name == "Vileskin")
        {
            var kb = Plugin.ObjectTable.OfType<IBattleNpc>().FirstOrDefault(n => n.IsCasting && (byte)n.BattleNpcKind is 5 or 11 && n.TotalCastTime - n.CurrentCastTime < 4
                && Plugin.DataManager.GetExcelSheet<Action>().GetRowOrDefault(n.CastActionId)?.Name.ExtractText() is { } c && Knockbacks.Contains(c) && !VileskinUseless.Contains(c) && !(c == "Shockwave" && n.Name.TextValue == "Medusa Piece"));
            // The low-HP fallback only where the fight has no knockback to save it for (2026-12-18 09:14:35 it went
            // at 38% between Tremblors, and the next Tremblor put you in the wall).
            if (kb == null && !(myHp < 40 && !FightKinships(enemies).Contains("Vilekin"))) return false;
            target = 0xE0000000;
        }
        // Scouring Ash (Ash Kinship: "removes a detrimental effect"): the Morbol's Seedlings poison you - 2026-12-19
        // the poison ticked ~1,800 a Morbol fight, the fight's biggest damage. Cleanse it whenever it's on you.
        else if (name == "Scouring Ash" && Cleansable(me)) target = 0xE0000000;
        else if (Defensive.Contains(name) && (myHp < 70 || famHp < 50 || BusterAt(me, enemies))) target = 0xE0000000;
        else if (name == "Seedsower" && enemies.Any(e => System.Numerics.Vector3.Distance(e.Position, me.Position) < 6)) target = 0xE0000000;
        else return false;
        if (am->GetActionStatus(ActionType.Action, now, target) != 0) return false;
        lastPress = DateTime.UtcNow;
        if (!am->UseAction(ActionType.Action, bm, target)) return false;
        lastBeastMode[name] = DateTime.UtcNow;
        if (name == "Vileskin") vileskinAt = DateTime.UtcNow;
        Note(name == "Soul Crush" ? $"Beast Mode: Soul Crush interrupts {Plugin.ObjectTable.SearchById(target)?.Name}." : $"Beast Mode: {name} (you {myHp:0}%, familiar {famHp:0}%).");
        return true;
    }

    // Blind and Frostbite: the Second Master's Boogyman (Ripples of Gloom) and Chimera (its Ash kinship in BossMod).
    private static readonly string[] CleanseWords = { "Poison", "Toxicosis", "Paralysis", "Bleeding", "Blind", "Frostbite" };
    private static bool Cleansable(IBattleChara c) => c.StatusList.Any(st => st.StatusId != 0
        && CleanseWords.Any(w => (st.GameData.ValueNullable?.Name.ExtractText() ?? "").Contains(w, StringComparison.OrdinalIgnoreCase)));

    private DateTime lastPriority = DateTime.MinValue;
    private DateTime eyeAt = DateTime.MinValue;
    private readonly HashSet<ulong> exposed = new(); // enemies whose shell the helper has been breaking

    /// <summary>
    /// Who to hit first: enemies on the priority list (the First Board's Bone Bishop, the boss's Succubus Mage /
    /// Knight / Pheromone, in that order), then - when one enemy has 4x+ the HP of every other one (a boss) -
    /// its adds before it (the owner: kill adds first on the last boss), nearest first.
    /// </summary>
    private void Prioritise(IBattleChara me, List<IBattleNpc> enemies)
    {
        if ((DateTime.UtcNow - lastPriority).TotalSeconds < 1) return;
        lastPriority = DateTime.UtcNow;
        // 0.17.30: 70 y, not 50 - the Crucible arenas are 40 y squares, so a corner add can be 56 y from you. 2026-12-23
        // (Durga): the last Spinner-rook sat in a corner at (105, 15); with it outside 50 y only Durga counted, the
        // "fewer than two" return below left you with no target for 24 s while it charged Durga's Atomic Ray.
        var alive = Plugin.ObjectTable.OfType<IBattleNpc>()
            .Where(n => (byte)n.BattleNpcKind == 5 && !n.IsDead && n.CurrentHp > 0 && n.IsTargetable && System.Numerics.Vector3.Distance(n.Position, me.Position) < 70).ToList();
        // No target (the last one just died) and something to hit: never stand idle - take one now, by the list.
        var held = Plugin.TargetManager.Target as IBattleNpc;
        var noTarget = held == null || held.IsDead || held.CurrentHp == 0 || !held.IsTargetable;
        if (noTarget && alive.Count > 0)
        {
            var order0 = config.CruciblePriority;
            int Rank0(IBattleNpc n) { var i = order0.FindIndex(o => string.Equals(o, n.Name.TextValue, StringComparison.OrdinalIgnoreCase)); return i < 0 ? order0.Count : i; }
            var big = alive.OrderByDescending(n => n.MaxHp).First();
            var pick = alive.OrderBy(n => n == big && alive.Count > 1 ? 1 : 0).ThenBy(Rank0).ThenBy(n => System.Numerics.Vector3.Distance(n.Position, me.Position)).First();
            Plugin.TargetManager.Target = pick;
            Note($"No target: taking {pick.Name} ({pick.CurrentHp}/{pick.MaxHp}, {System.Numerics.Vector3.Distance(pick.Position, me.Position):0} y; {alive.Count} up).");
            if (alive.Count < 2) return;
        }
        // Bound by the Siren's Crawling Piece (Bind, 5710): it holds you until it dies - BossMod's hint "Kill the
        // crawler holding you!". 2026-12-16 09:32:51-09:33:45 you stood bound under every Wallop and Burst to a KO.
        if (me.StatusList.Any(st => st.StatusId == 5710)
            && alive.Where(n => n.Name.TextValue == "Crawling Piece").OrderBy(n => System.Numerics.Vector3.Distance(n.Position, me.Position)).FirstOrDefault() is { } holder)
        {
            if (Plugin.TargetManager.Target?.GameObjectId != holder.GameObjectId)
            {
                Plugin.TargetManager.Target = holder;
                Note($"Bound by the {holder.Name}: everything on it until it dies.");
            }
            return;
        }
        // (One enemy left can still be in its shell: the shell's a target of its own, below.)
        if (alive.Count < 2 && !(alive.Count == 1 && alive[0].StatusList.Any(st => st.StatusId == 2198)) && exposed.Count == 0) return;
        // Spikes (the Third Board's Sahagin Piece: Paralyzing Spikes) punish whoever hits it: hit something else
        // while they're up (2026-12-13: the Sahagin lost 1% while the team wore itself down).
        // The Second Master's Drake (Blaze Spikes) and its Barbmole (Needles Out): BossMod forbids hitting either then.
        // [Assumption] the Barbmole's status reads "Needles Out" in game (BossMod's SID name).
        static bool Spiked(IBattleNpc n) => n.StatusList.Any(st => st.StatusId != 0 && (st.GameData.ValueNullable?.Name.ExtractText() ?? "") is var sn
                                                            && (sn.Contains("Spikes", StringComparison.OrdinalIgnoreCase) || sn.Contains("Needles", StringComparison.OrdinalIgnoreCase)));
        if (Plugin.TargetManager.Target is IBattleNpc cur && Spiked(cur) && alive.Where(n => !Spiked(n)).OrderBy(n => System.Numerics.Vector3.Distance(n.Position, me.Position)).FirstOrDefault() is { } clean)
        {
            Plugin.TargetManager.Target = clean;
            Note($"{cur.Name} has spikes up: hitting {clean.Name} instead.");
            return;
        }
        alive = alive.Where(n => !Spiked(n)).ToList();
        // The Second Master's Mindflayer: a Myconid dies only inside a water puddle (BossMod's script forbids it
        // anywhere else - its Spore Spill lands where it dies). Out of a puddle it's left alone.
        if (alive.Any(n => n.Name.TextValue == "Myconid Piece"))
        {
            var pools = WaterPuddles();
            bool InPool(IBattleNpc n) => pools.Any(c => System.Numerics.Vector2.Distance(c, new System.Numerics.Vector2(n.Position.X, n.Position.Z)) < 6f);
            var dry = alive.Where(n => n.Name.TextValue == "Myconid Piece" && !InPool(n)).ToList();
            if (dry.Count > 0)
            {
                if (Plugin.TargetManager.Target is IBattleNpc tm && dry.Contains(tm) && alive.Except(dry).OrderBy(n => System.Numerics.Vector3.Distance(n.Position, me.Position)).FirstOrDefault() is { } wet)
                {
                    Plugin.TargetManager.Target = wet;
                    Note($"{tm.Name} is out of the water puddles ({pools.Count} up): hitting {wet.Name} instead - it dies only in a puddle.");
                    return;
                }
                alive = alive.Except(dry).ToList();
            }
        }
        if (alive.Count == 0) return;
        // Petrified (Stone Curse, 437): the Second Master's Medusa petrifies its Cyclops Pieces with its own cone,
        // and a petrified Cyclops dies to any hit (BossMod: priority 6, above everything). Take it at once.
        if (alive.FirstOrDefault(n => n.StatusList.Any(st => st.StatusId == 437)) is { } stone)
        {
            if (Plugin.TargetManager.Target?.GameObjectId != stone.GameObjectId)
            {
                Plugin.TargetManager.Target = stone;
                Note($"{stone.Name} is petrified: one hit kills it.");
            }
            return;
        }
        // Vulnerability Down (status 2198): the Ymir inside its shell takes almost nothing (BossMod's script marks
        // it forbidden) - break the shell instead. Only when something else is there to hit.
        static bool Shielded(IBattleNpc n) => n.StatusList.Any(st => st.StatusId == 2198);
        // The shell is its own target: "Ymir Shell", a body part (BattleNpc sub-kind 1), not a combatant, so the
        // lists above never had it. The owner, 2026-12-14 08:14: the shell (10,485 HP) broke in 9 s once targeted, the
        // Vulnerability Down went with it, and the Ymir fell from 10,166 to 163 HP in 14 s - against ~8,000 in the
        // three and a half minutes before. A shielded enemy with a part up: the part first, before anything else.
        var parts = Plugin.ObjectTable.OfType<IBattleNpc>()
            .Where(n => (byte)n.BattleNpcKind == 1 && n.IsTargetable && !n.IsDead && n.CurrentHp > 0 && System.Numerics.Vector3.Distance(n.Position, me.Position) < 50).ToList();
        if (alive.Any(Shielded) && parts.OrderBy(n => System.Numerics.Vector3.Distance(n.Position, me.Position)).FirstOrDefault() is { } shell)
        {
            if (Plugin.TargetManager.Target?.GameObjectId != shell.GameObjectId)
            {
                Plugin.TargetManager.Target = shell;
                Note($"Breaking {shell.Name} ({shell.CurrentHp}/{shell.MaxHp}): {string.Join(", ", alive.Where(Shielded).Select(n => n.Name))} takes almost nothing until it's gone.");
            }
            exposed.UnionWith(alive.Where(Shielded).Select(n => n.GameObjectId));
            return;
        }
        // Shell just broken: the enemy it covered is open - all in on it (until it's shielded again).
        if (alive.FirstOrDefault(n => exposed.Contains(n.GameObjectId) && !Shielded(n)) is { } open2)
        {
            if (Plugin.TargetManager.Target?.GameObjectId != open2.GameObjectId)
            {
                Plugin.TargetManager.Target = open2;
                Note($"{open2.Name}'s shell is down: all in on it.");
            }
            return;
        }
        if (alive.Any(n => !Shielded(n)))
        {
            if (Plugin.TargetManager.Target is IBattleNpc sh && Shielded(sh) && alive.Where(n => !Shielded(n)).OrderBy(n => System.Numerics.Vector3.Distance(n.Position, me.Position)).FirstOrDefault() is { } open)
            {
                Plugin.TargetManager.Target = open;
                Note($"{sh.Name} is shielded (Vulnerability Down): hitting {open.Name} instead.");
                return;
            }
            alive = alive.Where(n => !Shielded(n)).ToList();
        }
        // The Second Board's Tablitaurs: one dying long before the other enrages the survivor (Endless Slashes,
        // 8 raidwides). Keep their HP within ~20%: hit whichever is healthier.
        var young = alive.FirstOrDefault(n => n.Name.TextValue == "Younger Tablitaur Piece");
        var elder = alive.FirstOrDefault(n => n.Name.TextValue == "Elder Tablitaur Piece");
        if (young != null && elder != null)
        {
            var gap = Pct(young) - Pct(elder);
            var want = gap > 20 ? young : gap < -20 ? elder : null;
            if (want != null && Plugin.TargetManager.Target?.GameObjectId != want.GameObjectId)
            {
                Plugin.TargetManager.Target = want;
                Note($"Tablitaurs {Pct(young):0}% / {Pct(elder):0}%: evening them out on {want.Name} (kill both together).");
            }
            if (want != null) return;
        }
        var order = config.CruciblePriority.ToList();
        // The list's names as the game spells them, whatever the case (BossMod's actor names are the source).
        foreach (var n in alive) { var hit = order.FindIndex(o => string.Equals(o, n.Name.TextValue, StringComparison.OrdinalIgnoreCase)); if (hit >= 0) order[hit] = n.Name.TextValue; }
        // Why a listed add isn't being hit (2026-12-17: the Sapling Piece never targeted, cause unknown): once
        // per enemy, what kept it off the list - untargetable, too far, out of combat.
        foreach (var n in Plugin.ObjectTable.OfType<IBattleNpc>().Where(n => (byte)n.BattleNpcKind == 5 && !n.IsDead && n.CurrentHp > 0 && order.Contains(n.Name.TextValue)))
            if (!alive.Contains(n) && whyNot.Add(n.GameObjectId))
                Note($"{n.Name} ({n.CurrentHp}/{n.MaxHp}) is up but can't be taken first: targetable {n.IsTargetable}, {System.Numerics.Vector3.Distance(n.Position, me.Position):0} y away, in combat {(n.StatusFlags & StatusFlags.InCombat) != 0}.");
        int Rank(IBattleNpc n) { var i = order.IndexOf(n.Name.TextValue); return i < 0 ? order.Count : i; }
        var biggest = alive.OrderByDescending(n => n.MaxHp).First();
        var boss = alive.Where(n => n != biggest).All(n => n.MaxHp * 4 <= biggest.MaxHp) ? biggest : null;
        // Adds that keep coming back: the Third Board's Cavalier Piece (46602 HP) summons Bone Bishops without
        // end; 2026-12-13 20:16-20:19 the helper killed six of them (Bone Bishop first, from the First Board)
        // while the Cavalier lost 4% and the team was worn down. A name that has died twice in this fight while
        // a boss is up is no longer an add to clear first: the boss is.
        foreach (var n in alive.Concat(Plugin.ObjectTable.OfType<IBattleNpc>().Where(n => (byte)n.BattleNpcKind == 5 && (n.IsDead || n.CurrentHp == 0))))
            if ((n.IsDead || n.CurrentHp == 0) && killed.Add(n.GameObjectId)) kills[n.Name.TextValue] = kills.GetValueOrDefault(n.Name.TextValue) + 1;
        // Not for adds on the priority list: the Cavalier's Bone Bishops self-destruct (Soul Douse) if left alive,
        // so the guides kill them every time (each leaves an orb the Cavalier copies itself with - dodged above).
        // Fights the guides burn the boss in, ignoring the adds (Icy Veins, First Master's Board: Morbol - "burn
        // the boss down and ignore most mechanics"; its Seedlings and Ochus keep coming). Only listed adds first.
        if (boss != null && BossFirst.Contains(boss.Name.TextValue))
        {
            var want = alive.Where(n => n != boss && order.Contains(n.Name.TextValue)).OrderBy(Rank).FirstOrDefault() ?? boss;
            if (Plugin.TargetManager.Target?.GameObjectId != want.GameObjectId)
            {
                Plugin.TargetManager.Target = want;
                Note($"Targeting {want.Name}{(want == boss ? ": boss first, the adds keep coming (the guide's way)" : "")}.");
            }
            return;
        }
        bool Respawning(IBattleNpc n) => boss != null && kills.GetValueOrDefault(n.Name.TextValue) >= 2 && !order.Contains(n.Name.TextValue);
        var first = alive.Where(n => n != boss && !Respawning(n))
            .OrderBy(Rank).ThenBy(n => System.Numerics.Vector3.Distance(n.Position, me.Position)).FirstOrDefault();
        if (first == null && boss != null && alive.Any(Respawning))
        {
            if (Plugin.TargetManager.Target?.GameObjectId != boss.GameObjectId)
            {
                Plugin.TargetManager.Target = boss;
                Note($"Targeting {boss.Name}: its adds keep coming back ({string.Join(", ", kills.Where(k => k.Value >= 2).Select(k => $"{k.Key} x{k.Value}"))}).");
            }
            return;
        }
        if (first == null)
        {
            // Only the boss left: it, rather than nothing.
            if (boss != null && (Plugin.TargetManager.Target as IBattleNpc) is not { IsDead: false } && Plugin.TargetManager.Target?.GameObjectId != boss.GameObjectId)
            { Plugin.TargetManager.Target = boss; Note($"Targeting {boss.Name}: nothing else up."); }
            return;
        }
        // Only switch when the current target is worse: off the list and not an add while a boss is up.
        var current = Plugin.TargetManager.Target as IBattleNpc;
        if (current != null && !current.IsDead && current.CurrentHp > 0 && current != boss && Rank(current) <= Rank(first)) return;
        if (first.GameObjectId == current?.GameObjectId) return;
        Plugin.TargetManager.Target = first;
        Note($"Targeting {first.Name} first{(boss != null ? $" (adds before {boss.Name})" : "")}.");
    }

    // ---- The Second Board's Tablitaurs: the last one standing ------------------------------------------
    // The owner, 2026-12-20: with one Tablitaur left it jumps to the end of the arena and spams a raidwide (Endless
    // Slashes, the enrage: 8 hits), and the helper kept you away from it, eating hit after hit. Cause (BossMod
    // Reborn's YoungerTablitaurPiece script, read 2026-12-20): its Endless Swing zone - an 8 y capsule around the
    // caster, pointed at you - stays up until it has counted 23 swings or its caster dies. The enrage cuts the swing
    // short, the count never reaches 23, and the zone stays on the survivor for the rest of the fight, so BossMod's
    // AI holds you outside it. (Its rotating Endless Swipes zone has the same gap if the swiping boss lives.)
    // Fix: once both Tablitaurs have been seen and one is dead, the fight is a race. The helper stops BossMod's
    // movement (its zones there are stale) and walks you into melee on the survivor, dodging real casts with its
    // own dodge (shapes from the game's action data). A swing that's really going - its cast seen in the last
    // 32 s (6 s cast + 23 swings x 1.1 s) - is still respected. Everything is logged.
    private const uint EndlessSwingCast = 48205;   // BossMod: EndlessSwingVisual
    private DateTime swingAt = DateTime.MinValue;
    private readonly HashSet<string> tablitaursSeen = new();
    private bool lastBossHold, lastBossNoted;
    private DateTime lastBossWalk;

    private bool LastTablitaur(IBattleChara me)
    {
        var both = Plugin.ObjectTable.OfType<IBattleNpc>().Where(n => n.Name.TextValue is "Younger Tablitaur Piece" or "Elder Tablitaur Piece").ToList();
        foreach (var n in both.Where(n => !n.IsDead && n.CurrentHp > 0)) tablitaursSeen.Add(n.Name.TextValue);
        var alive = both.Where(n => !n.IsDead && n.CurrentHp > 0).ToList();
        if (tablitaursSeen.Count < 2 || alive.Count != 1) { EndLastBoss(alive.Count == 0 ? "both down" : "both up"); return false; }
        var boss = alive[0];
        var dist = System.Numerics.Vector3.Distance(me.Position, boss.Position) - boss.HitboxRadius;
        if (!lastBossNoted)
        {
            lastBossNoted = true;
            Note($"{boss.Name} is the last Tablitaur ({boss.CurrentHp}/{boss.MaxHp}, {dist:0.0} y away): its raidwides can't be dodged, so it's a race - closing in.");
        }
        // A real Endless Swing: stay out of its 8 y (BossMod's zone is right then).
        if ((DateTime.UtcNow - swingAt).TotalSeconds < 32)
        {
            if (lastBossHold) { lastBossHold = false; try { Plugin.CommandManager.ProcessCommand("/bmrai forbidmovement off"); } catch (Exception) { } Note($"{boss.Name} is swinging (Endless Swing): BossMod keeps you out of its 8 y for now."); }
            Status = $"Last Tablitaur: Endless Swing going, staying out";
            return false;
        }
        if (!lastBossHold)
        {
            lastBossHold = true;
            try { Plugin.CommandManager.ProcessCommand("/bmrai forbidmovement on"); } catch (Exception) { }
            Note($"Last Tablitaur: BossMod's movement held (its Endless Swing / Swipes zones can outlive the enrage) - the helper walks you in and dodges real casts itself.");
        }
        if (Plugin.TargetManager.Target?.GameObjectId != boss.GameObjectId) Plugin.TargetManager.Target = boss;
        // Real casts first: walk out of any shape you stand in.
        if (Dodge(me)) return true;
        if (dist > 2.5f)
        {
            Status = $"Last Tablitaur: walking in ({dist:0.0} y)";
            if ((DateTime.UtcNow - lastBossWalk).TotalSeconds > 0.4) { lastBossWalk = DateTime.UtcNow; travel.Walk(EdgePoint(boss, me, 1.5f)); }
            return true;
        }
        travel.Stop();
        Status = $"Last Tablitaur: in melee ({boss.CurrentHp}/{boss.MaxHp})";
        return false;
    }

    private void EndLastBoss(string why)
    {
        if (lastBossNoted && why != "both up") Note($"Last Tablitaur over ({why}).");
        lastBossNoted = false;
        if (!lastBossHold) return;
        lastBossHold = false;
        travel.Stop();
        try { Plugin.CommandManager.ProcessCommand("/bmrai forbidmovement off"); } catch (Exception) { }
    }

    // ---- The Second Master's Sphinx: its memory riddle (Mnemonic Riddle) -------------------------------
    // The Sphinx names a kin (cloud, scales, beast, water) in a message the game sends to the duty (a "director
    // update"), then puts up markers (EventObj 0x1EC0E3, "ThisBeast" in BossMod's script) by its Dodo, Puk,
    // Opo-opo and Pugil Pieces: you interact with the marker by the named one.
    // The helper's own solver (the owner, 2026-12-20: "Can we make a solver in our helper?"): it reads that message
    // itself - director update 0x80000027, first parameter 3 cloud (Dodo), 4 scales (Puk), 5 beast (Opo-opo),
    // 6 water (Pugil), 32 = pick now, 7 solved, 8 failed (as BossMod Reborn's SphinxPiece script decodes it,
    // read 2026-12-20; the four kins match those beasts' classes in the Master's Bestiary) - and takes the marker
    // nearest the named beast. BossMod's own pick (IPC Hints.InteractWithTargetOID) is the cross-check, and the
    // fallback when the message wasn't seen. Then: no retargeting, Combat Pilot paused, walk there if BossMod's
    // AI isn't getting you closer, interact within 3 y, and log every step. The owner, 2026-12-20: route through the
    // Sphinx (Icy Veins).
    private readonly Dalamud.Hooking.Hook<FFXIVClientStructs.FFXIV.Client.Network.PacketDispatcher.Delegates.HandleActorControlPacket>? actorControlHook;
    private const uint DirectorUpdateCategory = 109;
    private const uint SphinxRiddleUpdate = 0x80000027;
    private string riddleKinBeast = "";    // the beast the Sphinx named this riddle ("" = not heard)
    private bool riddlePickNow;            // the duty said "pick now" (32) and hasn't said solved/failed yet
    private string riddleOwnSaid = "";

    private void OnActorControl(uint entityId, uint category, uint arg1, uint arg2, uint arg3, uint arg4,
        uint arg5, uint arg6, uint arg7, uint arg8, FFXIVClientStructs.FFXIV.Client.Game.Object.GameObjectId targetId, bool isRecorded)
    {
        actorControlHook!.Original(entityId, category, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, targetId, isRecorded);
        try
        {
            if (category != DirectorUpdateCategory || !InCrucible) return;
            // Every duty message on the boards goes to the log (what they mean is mostly unknown; this is how the
            // riddle's codes were found).
            Plugin.Log.Information($"Beastmaster Helper Crucible: director update {arg2:X8} ({arg3}, {arg4}, {arg5}, {arg6}) director {arg1:X}");
            if (arg2 != SphinxRiddleUpdate) return;
            switch (arg3)
            {
                case 3: riddleKinBeast = "Dodo Piece"; Note("Sphinx riddle: it named the cloud kin - the Dodo Piece."); break;
                case 4: riddleKinBeast = "Puk Piece"; Note("Sphinx riddle: it named the scaled kin - the Puk Piece."); break;
                case 5: riddleKinBeast = "Opo-opo Piece"; Note("Sphinx riddle: it named the beast kin - the Opo-opo Piece."); break;
                case 6: riddleKinBeast = "Pugil Piece"; Note("Sphinx riddle: it named the water kin - the Pugil Piece."); break;
                case 32: riddlePickNow = true; Note($"Sphinx riddle: pick now ({(riddleKinBeast.Length > 0 ? $"the marker by the {riddleKinBeast}" : "no kin heard yet")})."); break;
                case 7: riddlePickNow = false; Note($"Sphinx riddle solved ({riddleKinBeast})."); riddleKinBeast = ""; break;
                case 8: riddlePickNow = false; Note($"Sphinx riddle FAILED (the helper had {(riddleKinBeast.Length > 0 ? riddleKinBeast : "no kin")}; marker {riddlePick:X})."); riddleKinBeast = ""; break;
                default: Note($"Sphinx riddle: a message the solver doesn't know ({arg3}, {arg4}, {arg5}, {arg6}) - in the log."); break;
            }
        }
        catch (Exception ex) { Plugin.Log.Warning(ex, "Beastmaster Helper: director update"); }
    }
    private readonly Dalamud.Plugin.Ipc.ICallGateSubscriber<ulong> interactHint =
        Plugin.PluginInterface.GetIpcSubscriber<ulong>("BossMod.Hints.InteractWithTargetOID");
    private const uint RiddleMarker = 0x1EC0E3;
    private static readonly string[] RiddleBeasts = { "Dodo Piece", "Puk Piece", "Opo-opo Piece", "Pugil Piece" };
    private ulong riddlePick;
    private bool riddleSeen, riddleNoPickSaid, riddleIpcSaid, riddleWalking;
    private DateTime riddleSince, riddleInteractAt, riddleProgressAt;
    private float riddleBest = float.MaxValue;
    private int riddleInteracts;

    private unsafe bool SphinxRiddle(IBattleChara me)
    {
        var sphinx = Plugin.ObjectTable.OfType<IBattleNpc>().FirstOrDefault(n => n.Name.TextValue == "Sphinx Piece" && !n.IsDead);
        var marks = sphinx == null ? new List<Dalamud.Game.ClientState.Objects.Types.IGameObject>()
            : Plugin.ObjectTable.Where(o => o.ObjectKind == ObjectKind.EventObj && o.BaseId == RiddleMarker && o.IsTargetable).ToList();
        if (marks.Count == 0) { EndRiddle(sphinx == null ? "the Sphinx fight is over" : "the markers are gone"); return false; }

        string Beside(Dalamud.Game.ClientState.Objects.Types.IGameObject m)
        {
            var b = Plugin.ObjectTable.OfType<IBattleNpc>().Where(n => RiddleBeasts.Contains(n.Name.TextValue))
                .OrderBy(n => System.Numerics.Vector3.Distance(n.Position, m.Position)).FirstOrDefault();
            return b == null ? "no beast near" : $"{b.Name} {System.Numerics.Vector3.Distance(b.Position, m.Position):0.0} y";
        }
        if (!riddleSeen)
        {
            riddleSeen = true; riddleSince = DateTime.UtcNow; riddleInteracts = 0; riddleBest = float.MaxValue; riddleProgressAt = DateTime.UtcNow;
            Note($"Sphinx riddle: {marks.Count} markers up - {string.Join("; ", marks.Select(m => $"{m.GameObjectId:X} at ({m.Position.X:0.0}, {m.Position.Z:0.0}) by {Beside(m)}"))}.");
        }

        // BossMod's pick: the cross-check, and the fallback.
        ulong bmrPick = 0;
        try { bmrPick = interactHint.InvokeFunc(); }
        catch (Exception ex)
        {
            if (!riddleIpcSaid) { riddleIpcSaid = true; Note($"Sphinx riddle: can't ask BossMod Reborn for its pick ({ex.GetType().Name}); the helper's own solver decides alone."); }
        }
        // The helper's own pick: the marker nearest the beast the Sphinx named (once the duty says pick now).
        Dalamud.Game.ClientState.Objects.Types.IGameObject? own = null;
        if (riddlePickNow && riddleKinBeast.Length > 0)
        {
            var beast = Plugin.ObjectTable.OfType<IBattleNpc>().Where(n => n.Name.TextValue == riddleKinBeast)
                .OrderBy(n => marks.Min(m => System.Numerics.Vector3.Distance(m.Position, n.Position))).FirstOrDefault();
            if (beast != null) own = marks.OrderBy(m => System.Numerics.Vector3.Distance(m.Position, beast.Position)).First();
            else if (riddleOwnSaid != "nobeast") { riddleOwnSaid = "nobeast"; Note($"Sphinx riddle: the solver wants the {riddleKinBeast}, but none is in sight - falling back to BossMod's pick."); }
        }
        var bmr = marks.FirstOrDefault(m => m.GameObjectId == bmrPick);
        if (own != null && bmr != null && own.GameObjectId != bmr.GameObjectId && riddleOwnSaid != $"x{own.GameObjectId}")
        {
            riddleOwnSaid = $"x{own.GameObjectId}";
            Note($"Sphinx riddle: the solver and BossMod disagree - solver {own.GameObjectId:X} (by {Beside(own)}), BossMod {bmr.GameObjectId:X} (by {Beside(bmr)}). Going with the solver.");
        }
        var target = own ?? bmr;
        var pick = target?.GameObjectId ?? 0;
        if (target == null)
        {
            // Markers up but no pick yet: BossMod gets the kin a moment after they appear. Fight on meanwhile.
            if (!riddleNoPickSaid && (DateTime.UtcNow - riddleSince).TotalSeconds > 4)
            {
                riddleNoPickSaid = true;
                Note($"Sphinx riddle: no pick after 4 s - the solver {(riddleKinBeast.Length == 0 ? "heard no kin" : riddlePickNow ? $"has the {riddleKinBeast}" : $"has the {riddleKinBeast} but no pick-now message")}, BossMod's hint {(bmrPick == 0 ? "is empty" : $"{bmrPick:X} isn't a marker")}. Interact with the marker by the beast the Sphinx named.");
            }
            Status = "Sphinx riddle: waiting for the pick";
            return false;
        }
        if (pick != riddlePick)
        {
            riddlePick = pick;
            pilot.Pause();
            Note($"Sphinx riddle: going to marker {pick:X} (by {Beside(target)}) - {(own != null ? $"the solver's pick ({riddleKinBeast}){(bmr == null ? ", BossMod has none" : bmr.GameObjectId == pick ? ", BossMod agrees" : "")}" : "BossMod's pick (the solver heard no kin)")}.");
        }

        var dist = System.Numerics.Vector3.Distance(me.Position, target.Position);
        Status = $"Sphinx riddle: marker by {Beside(target)}, {dist:0.0} y";
        if (dist < riddleBest - 0.5f) { riddleBest = dist; riddleProgressAt = DateTime.UtcNow; }
        // Close enough: interact (BossMod does too; one more press every 1.5 s does no harm, and a moving player
        // cancels an interaction, so stop walking first).
        if (dist <= 3f)
        {
            if (riddleWalking) travel.Stop();
            if (!me.IsCasting && (DateTime.UtcNow - riddleInteractAt).TotalSeconds > 1.5)
            {
                riddleInteractAt = DateTime.UtcNow; riddleInteracts++;
                FFXIVClientStructs.FFXIV.Client.Game.Control.TargetSystem.Instance()->InteractWithObject((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)target.Address, false);
                Note($"Sphinx riddle: interact {riddleInteracts} with marker {pick:X} at {dist:0.0} y.");
            }
            return true;
        }
        // BossMod's AI walks you there (its goal zone). No closer for 3 s: walk there yourself.
        if (!riddleWalking && (DateTime.UtcNow - riddleProgressAt).TotalSeconds > 3)
        {
            riddleWalking = true;
            try { Plugin.CommandManager.ProcessCommand("/bmrai forbidmovement on"); } catch (Exception) { }
            Note($"Sphinx riddle: BossMod's AI hasn't got you closer in 3 s ({dist:0.0} y): walking there.");
        }
        if (riddleWalking && (DateTime.UtcNow - lastDodgeWalk).TotalSeconds > 0.4) { lastDodgeWalk = DateTime.UtcNow; travel.Walk(target.Position); }
        return true;
    }

    private void EndRiddle(string why)
    {
        if (!riddleSeen) return;
        riddleSeen = false; riddleNoPickSaid = false; riddleOwnSaid = "";
        if (riddlePick != 0) pilot.Resume();
        if (riddleWalking) { travel.Stop(); try { Plugin.CommandManager.ProcessCommand("/bmrai forbidmovement off"); } catch (Exception) { } }
        Note($"Sphinx riddle over ({why}): {(riddlePick == 0 ? "no marker was picked" : $"marker {riddlePick:X}, {riddleInteracts} interact(s) by the helper")}, {(DateTime.UtcNow - riddleSince).TotalSeconds:0} s.");
        riddlePick = 0; riddleWalking = false;
    }

    private DateTime fightStart = DateTime.MinValue;   // reset out of combat, so "now" while in combat counts from the pull
    private readonly HashSet<ulong> killed = new();
    private readonly HashSet<ulong> whyNot = new();
    private bool treantSeen, treantDone;   // this board run (reset when a run starts)
    private static readonly HashSet<string> BossFirst = new(StringComparer.OrdinalIgnoreCase) { "Morbol Piece" };
    private readonly Dictionary<string, int> kills = new();

    private DateTime lastEngageWalk = DateTime.MinValue;
    private int summonTries;

    /// <summary>
    /// The arena starts with the enemies standing apart and nobody fighting: target the nearest one and walk
    /// in, so Combat Pilot (Engage: Any) has a target in reach and opens the fight.
    /// </summary>
    private void Engage(IBattleChara me)
    {
        var foe = Plugin.ObjectTable.OfType<IBattleNpc>()
            .Where(n => (byte)n.BattleNpcKind == 5 && !n.IsDead && n.CurrentHp > 0 && n.IsTargetable
                        && System.Numerics.Vector3.Distance(n.Position, me.Position) < 60)
            .OrderByDescending(n => config.CruciblePriority.Contains(n.Name.TextValue))
            .ThenBy(n => System.Numerics.Vector3.Distance(n.Position, me.Position)).FirstOrDefault();
        if (foe == null) { Status = "Crucible: waiting for a fight"; summonTries = 0; return; }

        // Familiar first (the owner: summon before running in), so it's out to take the enemies from the start.
        var famOut = Plugin.ObjectTable.OfType<IBattleNpc>().Any(n => n.OwnerId == me.EntityId && n.BattleNpcKind == BattleNpcSubKind.Pet && !n.IsDead);
        if (!famOut && summonTries < 6)
        {
            Status = "Crucible: summoning a familiar first";
            travel.Stop();
            var am = ActionManager.Instance();
            if (am == null || am->AnimationLock > 0 || Plugin.Condition[ConditionFlag.Casting] || (DateTime.UtcNow - lastSwap).TotalSeconds < 2) return;
            summonTries++;
            // The horn whose beast gives the kinship this fight wants goes first: it can Borrow at once, with no
            // swap in the fight (2026-12-17 10:58: Coblyn out first, two swaps and 18 s to get Diremite's Vile).
            var pets = am->BeastmasterPets.ToArray();
            var wants = FightKinships(new List<IBattleNpc> { foe });
            int Pref(int i) { var c = i < pets.Length ? Elements.ClassOfNumber(pets[i]) : null; var k = c == null ? -1 : Array.IndexOf(wants, c); return k < 0 ? 99 : k; }
            foreach (var i in Enumerable.Range(0, HornNames.Length).OrderBy(Pref))
                if (Use(am, HornNames[i], 0xE0000000)) { hornOut = i; lastSwap = DateTime.UtcNow; hornBlownAt[i] = DateTime.UtcNow; Note($"Summoning {HornNames[i]} before going in{(Pref(i) < 99 ? $" (for {KinshipStatus(wants[Pref(i)])})" : "")}."); return; }
            lastSwap = DateTime.UtcNow;
            return;
        }
        // Temporal Sand before the boss (outside combat only): Sandstill sends you back to the start of the fight
        // if you're KO'd. With the board runner going, the last space is the boss; on your own, a 10000+ HP foe.
        var bossNext = BoardRunner.AnyRunning ? BoardRunner.NextIsBoss || Elements.Bosses.Contains(foe.Name.TextValue) : foe.MaxHp >= 10000;
        // Thief's Eye (3x loot) and Merchant's Eye (2x tokens) work on the next enemy space cleared: use them
        // before a fight, not hold them to the end (09:13 you clicked the Merchant's Eye after the boss).
        if ((DateTime.UtcNow - eyeAt).TotalSeconds > 20
            && ItemSlots().FirstOrDefault(sl => sl.Name is "Thief's Eye" or "Merchant's Eye") is { Name: not null } eye)
        {
            travel.Stop();
            eyeAt = DateTime.UtcNow;
            UseItem(eye, me, $"{eye.Name} before {foe.Name}");
            return;
        }
        if (bossNext && config.CruciblePotions && (DateTime.UtcNow - sandAt).TotalMinutes > 3
            && ItemSlots().FirstOrDefault(sl => sl.Name == "Temporal Sand") is { Name: not null } sand)
        {
            travel.Stop();
            sandAt = DateTime.UtcNow;
            UseItem(sand, me, $"Sandstill before the boss ({foe.Name})");
            return;
        }
        if (Plugin.TargetManager.Target?.GameObjectId != foe.GameObjectId) Plugin.TargetManager.Target = foe;
        var reach = System.Numerics.Vector3.Distance(foe.Position, me.Position) - foe.HitboxRadius - me.HitboxRadius;
        Status = $"Crucible: engaging {foe.Name} ({reach:0.0} y)";
        if (reach > 2.5f && (DateTime.UtcNow - lastEngageWalk).TotalSeconds > 0.5)
        {
            lastEngageWalk = DateTime.UtcNow;
            // The near edge of its hitbox, not its centre: 2026-12-18 every Treant pull walked to (120,-433), the
            // Treant's centre - inside its 10 y sludge puddle (Sludge, 750-2,200 HP a fight).
            travel.Walk(EdgePoint(foe, me, 1.5f));
        }
        else if (reach <= 2.5f) travel.Stop();
    }

    /// <summary>The point <paramref name="gap"/> y outside <paramref name="foe"/>'s hitbox on your side of it,
    /// pushed out of any known puddle.</summary>
    private static System.Numerics.Vector3 EdgePoint(IGameObject foe, IGameObject me, float gap)
    {
        var away = new System.Numerics.Vector2(me.Position.X - foe.Position.X, me.Position.Z - foe.Position.Z);
        var u = away.LengthSquared() < 0.01f ? System.Numerics.Vector2.UnitY : System.Numerics.Vector2.Normalize(away);
        var p = new System.Numerics.Vector2(foe.Position.X, foe.Position.Z) + u * (foe.HitboxRadius + gap);
        foreach (var (c, r) in ActivePuddles())
            if (System.Numerics.Vector2.Distance(p, c) < r + 1f)
            {
                var v = p - c;
                var w = v.LengthSquared() < 0.01f ? u : System.Numerics.Vector2.Normalize(v);
                p = c + w * (r + 1.5f);
            }
        return new System.Numerics.Vector3(p.X, me.Position.Y, p.Y);
    }

    /// <summary>
    /// Standing puddles (EventObjs) that hurt, and their radius - BossMod's Crucible voidzones. Active while the
    /// object's event state isn't 7 (as BossMod reads it).
    /// </summary>
    private static readonly Dictionary<uint, float> Puddles = new()
    {
        [2010106] = 10f, // the Treant's sludge (Sludge DoT), centred on the Treant
    };

    private static unsafe List<(System.Numerics.Vector2 C, float R)> ActivePuddles()
    {
        var list = new List<(System.Numerics.Vector2, float)>();
        foreach (var o in Plugin.ObjectTable)
            if (o.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventObj && Puddles.TryGetValue(o.BaseId, out var r)
                && ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)o.Address)->EventState != 7)
                list.Add((new System.Numerics.Vector2(o.Position.X, o.Position.Z), r));
        return list;
    }

    /// <summary>The Second Master's Mindflayer's water puddles (EventObj 0x1E9998 in BossMod's script), while active.</summary>
    private static unsafe List<System.Numerics.Vector2> WaterPuddles()
    {
        var list = new List<System.Numerics.Vector2>();
        foreach (var o in Plugin.ObjectTable)
            if (o.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventObj && o.BaseId == 0x1E9998
                && ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)o.Address)->EventState != 7)
                list.Add(new System.Numerics.Vector2(o.Position.X, o.Position.Z));
        return list;
    }

    private DateTime lastPuddleWalk;

    /// <summary>Inside a known puddle: walk straight out (1.5 y past its edge), holding the other movers for a
    /// moment (the Tsunami hold), and say so.</summary>
    private bool LeavePuddle(IBattleChara me)
    {
        var here = new System.Numerics.Vector2(me.Position.X, me.Position.Z);
        foreach (var (c, r) in ActivePuddles())
        {
            var d = System.Numerics.Vector2.Distance(here, c);
            if (d >= r + 0.3f) continue;
            var v = here - c;
            var u = v.LengthSquared() < 0.01f ? -System.Numerics.Vector2.UnitY : System.Numerics.Vector2.Normalize(v);
            var spot = c + u * (r + 1.5f);
            if (!InArena(spot, here, 1f)) spot = c - u * (r + 1.5f);
            tsunamiSpot = spot;
            tsunamiUntil = DateTime.UtcNow.AddSeconds(Math.Max(1.2, (r + 1.5f - d) / 6f + 0.5));
            if (!tsunamiHold)
            {
                tsunamiHold = true; pushHold = true;
                pilot.Pause();
                try { Plugin.CommandManager.ProcessCommand("/bmrai forbidmovement on"); } catch (Exception) { }
                Note($"In a puddle ({d:0.0} y from its centre, radius {r:0}): walking out.");
            }
            if ((DateTime.UtcNow - lastPuddleWalk).TotalSeconds > 0.4) { lastPuddleWalk = DateTime.UtcNow; travel.Walk(new System.Numerics.Vector3(spot.X, me.Position.Y, spot.Y)); }
            return true;
        }
        return false;
    }

    private static double Pct(IBattleChara c) => c.MaxHp == 0 ? 100 : c.CurrentHp * 100.0 / c.MaxHp;

    private readonly HashSet<string> refusals = new();

    private bool Use(ActionManager* am, string name, ulong target)
    {
        var id = ActionId(name);
        if (id == 0) return false;
        var code = am->GetActionStatus(ActionType.Action, id, target);
        if (code != 0)
        {
            if (code != 582 && refusals.Add($"{name}:{code}")) Plugin.Log.Information($"Beastmaster Helper Crucible: {name} refused (game code {code}, target {target:X}).");
            return false;
        }
        lastPress = DateTime.UtcNow;
        return am->UseAction(ActionType.Action, id, target);
    }

    private static readonly Dictionary<string, uint> Ids = new();

    private static uint ActionId(string name)
    {
        if (Ids.TryGetValue(name, out var id)) return id;
        var rows = Plugin.DataManager.GetExcelSheet<Action>().Where(r => !r.IsPvP && r.Name.ExtractText() == name).ToList();
        id = rows.OrderByDescending(r => r.ClassJob.RowId == CaptureRunner.BeastmasterJob).Select(r => r.RowId).FirstOrDefault();
        Ids[name] = id;
        Plugin.Log.Information($"Beastmaster Helper: {name} is action {id} (of {rows.Count} with that name).");
        return id;
    }

    private bool? bmrScript;
    private readonly Dalamud.Plugin.Ipc.ICallGateSubscriber<List<string>, List<string>> setTransient =
        Plugin.PluginInterface.GetIpcSubscriber<List<string>, List<string>>("BossMod.Configuration.SetTransient");
    private readonly Dalamud.Plugin.Ipc.ICallGateSubscriber<int> clearTransient =
        Plugin.PluginInterface.GetIpcSubscriber<int>("BossMod.Configuration.ClearTransient");
    private readonly Dalamud.Plugin.Ipc.ICallGateSubscriber<bool> hasActiveModule =
        Plugin.PluginInterface.GetIpcSubscriber<bool>("BossMod.HasActiveModule");
    private readonly Dalamud.Plugin.Ipc.ICallGateSubscriber<string?> activeModuleName =
        Plugin.PluginInterface.GetIpcSubscriber<string?>("BossMod.ActiveModuleName");

    /// <summary>An AIConfig setting for this session only; false when BossMod can't (older version) or refused.</summary>
    private bool Transient(string field, string value) => Transient("AIConfig", field, value);

    private bool Transient(string node, string field, string value)
    {
        try
        {
            var errors = setTransient.InvokeFunc(new List<string> { node, field, value });
            if (errors is { Count: > 0 }) { Plugin.Log.Warning($"Beastmaster Helper: BossMod {field}={value}: {string.Join("; ", errors)}"); return false; }
            return true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>Whether BossMod Reborn is running a script for the current fight; null when it can't say.</summary>
    private bool? BmrScripted()
    {
        try { return hasActiveModule.InvokeFunc(); } catch (Exception) { return null; }
    }

    private string BmrModuleName()
    {
        try { return activeModuleName.InvokeFunc() ?? "?"; } catch (Exception) { return "?"; }
    }

    /// <summary>BossMod Reborn's AI: on for Crucible fights (movement only), off when you leave.</summary>
    private void BossMod(bool on)
    {
        if (!config.CrucibleUseBossMod || on == bmrOn) return;
        bmrOn = on;
        try
        {
            if (on)
            {
                Plugin.CommandManager.ProcessCommand("/bmrai on");
                // Its settings for the Crucible, for this session only: BossMod's SetTransient never saves them and
                // ClearTransient puts your own back (BossMod Reborn 2026-12-13+). Older versions: the commands,
                // which do save - put back the way 0.11 left them.
                if (!Transient("AllowActions", "false") || !Transient("FollowTarget", "true"))
                {
                    Plugin.CommandManager.ProcessCommand("/bmrai forbidactions on");
                    Plugin.CommandManager.ProcessCommand("/bmrai followtarget on");
                }
                // A margin from every danger zone: its knockback safe zones have none, so Tsunami left you with a foot
                // in the arena's edge. [Estimate] 1.5 y.
                var margin = Transient("PreferredDistance", "1.5");
                // The Third Board's Catoblepas: Nearburst (25 y circle) and Farburst (a ring with a 5 y hole at a
                // point on the far wall) together leave only a sliver against the arena edge - 2026-12-14 10:08 two
                // KOs there. BossMod's script can pop the ring's orb early by running into it instead.
                Transient("CatoblepasPieceConfig", "PopDonut", "true");
                Note($"BossMod Reborn AI on (dodging; it doesn't press actions){(margin ? ", 1.5 y from danger zones" : "")}.");
            }
            else
            {
                Plugin.CommandManager.ProcessCommand("/bmrai positional any");
                positional = "";
                Plugin.CommandManager.ProcessCommand("/bmrai off");
                try { clearTransient.InvokeFunc(); } catch (Exception) { }
                Note("BossMod Reborn AI off; its own settings back.");
            }
        }
        catch (Exception ex) { Plugin.Log.Warning(ex, "Beastmaster Helper: /bmrai"); }
    }

    private void Note(string what)
    {
        Plugin.Log.Information($"Beastmaster Helper Crucible: {what}");
        if (config.ChatFeedback) Plugin.ChatGui.Print($"[Beastmaster Helper] {what}");
    }

    // ---- Recorder -------------------------------------------------------------------------------

    private string lastObjects = "";
    private DateTime lastObjectCheck;
    private System.Numerics.Vector3 lastMe;

    /// <summary>
    /// The board is walked on (WASD) and each space is an object in the world: every 2 s, when the set of
    /// non-player objects changes (or you moved 3 y+), write them (kind, name, ids, position, targetable) and
    /// where you stand, so the board runner knows where each space is and what it is.
    /// </summary>
    private void RecordObjects()
    {
        if ((DateTime.UtcNow - lastObjectCheck).TotalSeconds < 2) return;
        lastObjectCheck = DateTime.UtcNow;
        var me = Plugin.ObjectTable.LocalPlayer;
        if (me == null) return;
        var lines = Plugin.ObjectTable
            .Where(o => o is not Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter && o.GameObjectId != me.GameObjectId)
            .Select(o => $"  {o.ObjectKind,-12} {o.Name.TextValue,-28} base {o.BaseId,-7} ent {o.EntityId:X8} at ({o.Position.X:0.0}, {o.Position.Y:0.0}, {o.Position.Z:0.0}) r {o.HitboxRadius:0.0}{(o.IsTargetable ? " targetable" : "")}{(o is IBattleNpc b ? $" npc {b.BattleNpcKind} lv {b.Level} hp {b.CurrentHp}/{b.MaxHp}" : "")}")
            .OrderBy(l => l).ToList();
        var set = string.Join("\n", lines);
        var moved = System.Numerics.Vector3.Distance(me.Position, lastMe) > 3;
        if (set == lastObjects && !moved) return;
        lastObjects = set;
        lastMe = me.Position;
        var text = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} OBJECTS (territory {Plugin.ClientState.TerritoryType}) you at ({me.Position.X:0.0}, {me.Position.Y:0.0}, {me.Position.Z:0.0}), in combat {Plugin.Condition[ConditionFlag.InCombat]}, {lines.Count} objects\n{set}\n";
        try
        {
            var dir = System.IO.Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "crucible-ui");
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.AppendAllText(System.IO.Path.Combine(dir, $"{DateTime.Now:yyyyMMdd}-objects.txt"), text + "\n");
        }
        catch (Exception ex) { Plugin.Log.Warning(ex, "Beastmaster Helper: object recorder"); }
    }

    private void OnSetup(AddonEvent type, AddonArgs args)
    {
        try
        {
            var name = args.AddonName;
            if (!config.RecordCrucibleUi) return;
            if (!InCrucible && !Keywords.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase))) return;
            if (name is "_NaviMap" or "_ParameterWidget" or "_TargetInfo" or "_ActionBar" or "ChatLog" or "_DTR") return;
            Record((AtkUnitBase*)args.Addon.Address, name);
        }
        catch (Exception ex) { Plugin.Log.Warning(ex, "Beastmaster Helper: recorder"); }
    }

    /// <summary>Values and texts of a window, to a file (first few times per window name).</summary>
    private void Record(AtkUnitBase* a, string name)
    {
        if (a == null) return;
        recorded.TryGetValue(name, out var n);
        if (n >= 20) return; // the first openings of each window are enough
        recorded[name] = n + 1;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {name} (territory {Plugin.ClientState.TerritoryType}, Crucible {InCrucible}): {a->AtkValuesCount} values");
        for (var i = 0; i < a->AtkValuesCount && i < 400; i++)
        {
            var v = &a->AtkValues[i];
            var text = v->Type.ToString().Contains("String") ? Str(a, i) : $"{v->Int} (u {v->UInt})";
            sb.AppendLine($"  {i,3} {v->Type,-14} {text}");
        }
        sb.AppendLine("text nodes:");
        for (var i = 0; i < a->UldManager.NodeListCount; i++)
        {
            var node = a->UldManager.NodeList[i];
            if (node == null || node->Type != NodeType.Text) continue;
            var ptr = *(nint*)&((AtkTextNode*)node)->NodeText;
            if (ptr == 0) continue;
            var s = MemoryHelper.ReadSeStringNullTerminated(ptr).TextValue;
            if (s.Length > 0) sb.AppendLine($"  node {node->NodeId}: {s}");
        }
        try
        {
            var dir = System.IO.Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "crucible-ui");
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.AppendAllText(System.IO.Path.Combine(dir, $"{DateTime.Now:yyyyMMdd}.txt"), sb + "\n");
        }
        catch (Exception ex) { Plugin.Log.Warning(ex, "Beastmaster Helper: recorder file"); }
    }

    private static string Str(AtkUnitBase* addon, int index)
    {
        var v = &addon->AtkValues[index];
        var ptr = *(nint*)((byte*)v + 8);
        return ptr == 0 ? "" : MemoryHelper.ReadSeStringNullTerminated(ptr).TextValue;
    }
}
