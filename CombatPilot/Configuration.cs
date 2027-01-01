using System;
using System.Collections.Generic;
using Dalamud.Configuration;
using Dalamud.Game.ClientState.Keys;

namespace CombatPilot;

/// <summary>Where to stand (auto-move), per job. Defaults depend on the job's role.</summary>
[Serializable]
public class MoveRules
{
    public bool Initialized { get; set; }
    /// <summary>Stay near a party member (by role or name), or just the target (tanks).</summary>
    public AnchorKind Anchor { get; set; } = AnchorKind.Role;
    public AnchorRole AnchorRole { get; set; } = AnchorRole.Tank;
    public string AnchorName { get; set; } = "";
    /// <summary>X: stay within this of the anchor (0 = no limit).</summary>
    public float AnchorRange { get; set; } = 20;
    /// <summary>Y: stay within this of the target's hitbox edge.</summary>
    public float TargetRange { get; set; } = 3;
    /// <summary>Z: for an AoE around you, within this of the pack's centre (0 = from the AoE's radius).</summary>
    public float PackRange { get; set; } = 0;
    /// <summary>Only move in for AoE if it's this much better (after time to live and the walk).</summary>
    public float AoeGain { get; set; } = 0.15f;
    /// <summary>Melee standing range: rest between these distances outside the target's ring (y).</summary>
    public float RestNear { get; set; } = 1.0f;
    public float RestFar { get; set; } = 2.5f;
    /// <summary>For a positional in time you may cut inside the ring, at most this share of the way to its centre.</summary>
    public float InnerShare { get; set; } = 0.5f;
}

/// <summary>Per-job toggles on the bar.</summary>
[Serializable]
public class JobToggles
{
    /// <summary>Hold burst cooldowns (the job file's Burst list).</summary>
    public bool HoldBurst { get; set; }
    public AoeMode Aoe { get; set; } = AoeMode.Auto;
    /// <summary>Keep the job file's travel charges in reserve (Warrior: 1 Onslaught).</summary>
    public bool KeepTravel { get; set; } = true;
    public bool Potions { get; set; } = false;
    /// <summary>Run the job's opener when a countdown is started (Live only).</summary>
    public bool OpenerOnCountdown { get; set; } = true;
    /// <summary>Never spend MP below what a raise costs (jobs with a raise).</summary>
    public bool KeepRaiseMp { get; set; } = true;
    /// <summary>Put single-target DoTs on the other enemies fighting you too (your target isn't changed).</summary>
    public bool SpreadDots { get; set; } = true;
    /// <summary>Which opener (name); empty = the job file's first.</summary>
    public string Opener { get; set; } = "";
    public MoveRules Move { get; set; } = new();
}

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    /// <summary>Per job abbreviation (WAR, ...).</summary>
    public Dictionary<string, PilotMode> Modes { get; set; } = new();

    // ---- when it acts
    /// <summary>When it may start a fight on its own (you're always covered once in combat).</summary>
    public EngageMode Engage { get; set; } = EngageMode.EngagedOnly;
    /// <summary>Seconds before the GCD comes back to press the next one (the game queues it).</summary>
    public float QueueWindow { get; set; } = 0.5f;

    public Dictionary<string, JobToggles> Toggles { get; set; } = new();
    public JobToggles TogglesFor(string job)
    {
        if (!Toggles.TryGetValue(job, out var t)) Toggles[job] = t = new JobToggles();
        return t;
    }

    /// <summary>Partner rules for ally-targeted actions, by action name (Closed Position, The Balance...).</summary>
    public Dictionary<string, CombatPilot.Engine.PartnerRule> Partners { get; set; } = new();

    public CombatPilot.Engine.PartnerRule PartnerFor(string action)
    {
        if (!Partners.TryGetValue(action, out var r)) Partners[action] = r = new CombatPilot.Engine.PartnerRule();
        return r;
    }

    // ---- potions
    public PotionChoice Potion { get; set; } = PotionChoice.Highest;
    /// <summary>For Specific: the item id (NQ id; HQ is used first if you have it).</summary>
    public uint PotionItemId { get; set; }

    // ---- bars
    public bool ShowBars { get; set; } = true;
    /// <summary>Job bar: switches stacked vertically (true) or in rows (false).</summary>
    public bool BarVertical { get; set; } = true;
    /// <summary>Queued "move to ally" dashes may go to the tank when no one else is safe and in range.</summary>
    public bool AllyDashTankFallback { get; set; } = false;
    public float BarIconSize { get; set; } = 40;
    /// <summary>A clicked action waits this long for its slot before it's dropped.</summary>
    public float QueueSeconds { get; set; } = 6;
    /// <summary>Auto-movement (positionals): off by default; bar toggle.</summary>
    public bool AutoMove { get; set; } = false;
    /// <summary>Follow a party member in duties (between packs): its own bar toggle, apart from AutoMove.</summary>
    public bool Follow { get; set; } = false;
    /// <summary>Use the job's dash to get back to the target when you're out of reach and heading in (<see cref="CombatPilot.Engine.ReturnDash"/>).</summary>
    public bool DashBack { get; set; } = false;
    /// <summary>Sprint when only Sprint gets you out of an AoE in time (<see cref="CombatPilot.Engine.SprintEscape"/>).</summary>
    public bool SprintOut { get; set; } = true;
    /// <summary>Who to follow (character name); empty = the tank.</summary>
    public string FollowName { get; set; } = "";
    /// <summary>Follow until within this of them (y).</summary>
    public float FollowRange { get; set; } = 3;
    /// <summary>Never use an AoE that would hit an enemy that isn't fighting yet (no accidental pulls).</summary>
    public bool NoPullWithAoe { get; set; } = true;
    /// <summary>Press the job's raidwide shield (Reaper's Arcane Crest) just before a raidwide.</summary>
    public bool RaidwideShields { get; set; } = true;
    /// <summary>Healers: write the healing log (Live heals either way).</summary>
    public bool HealShadow { get; set; } = true;

    // ---- RotationSolver Reborn
    public bool TurnOffRsr { get; set; } = true;
    public bool HandBackToRsr { get; set; } = true;
    /// <summary>Unload RotationSolver entirely while a job is Live (reloaded when you leave Live).</summary>
    public bool UnloadRsr { get; set; } = true;

    /// <summary>Pet jobs (Summoner): summon Carbuncle whenever it's missing (out of combat, or in combat when safe).</summary>
    public bool KeepPetOut { get; set; } = true;
    /// <summary>
    /// Fight back: once a pull has started, keep the enemy targeted that your next GCDs do the most damage on
    /// (TargetPick). Never picks a fight, and leaves a target you picked yourself alone.
    /// </summary>
    public bool FightBack { get; set; } = true;

    // ---- Dancer: dance partner (Closed Position)
    /// <summary>Pick and keep a dance partner: by the job order below, or by damage when someone clearly leads.</summary>
    public bool DancePartnerAuto { get; set; } = true;
    /// <summary>
    /// Partner whoever is doing at least DancePartnerMargin more damage than every other party DPS over the
    /// last DancePartnerWindow seconds (needs Combat Recorder's meter running).
    /// </summary>
    public bool DancePartnerFollowDamage { get; set; } = true;
    public float DancePartnerWindow { get; set; } = 45f;
    public float DancePartnerMargin { get; set; } = 0.05f;
    /// <summary>
    /// Job order for the partner, best first. [Assumption] Viper first (the owner), then the jobs FFLogs/tier
    /// lists put highest for personal damage in 7.5; tanks and healers last. Edit in the config file.
    /// </summary>
    public List<string> DancePartnerPriority { get; set; } = new()
    {
        "VPR", "SAM", "PCT", "BLM", "NIN", "DRG", "MNK", "RPR", "SMN", "RDM", "MCH", "BRD", "DNC",
        "DRK", "GNB", "WAR", "PLD", "SCH", "SGE", "WHM", "AST",
    };

    // ---- planner
    public int HorizonGcds { get; set; } = 6;
    public int BeamWidth { get; set; } = 48;
    /// <summary>[Estimate] guaranteed crit+DH vs an average hit (used when not computed from your stats).</summary>
    public float CritDhFactor { get; set; } = 1.65f;
    /// <summary>Work it out from your Critical Hit / Direct Hit stats instead.</summary>
    public bool CritDhFromStats { get; set; } = true;

    // ---- kill switch (pause/resume)
    public VirtualKey KillKey { get; set; } = VirtualKey.END;
    public bool KillCtrl { get; set; } = true;
    public bool KillShift { get; set; } = true;
    public bool KillAlt { get; set; } = false;

    // ---- display / logs
    public bool ShowOverlay { get; set; } = true;
    public int KeepFights { get; set; } = 100;

    public PilotMode ModeFor(string job) => Modes.TryGetValue(job, out var m) ? m : PilotMode.Off;

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}
