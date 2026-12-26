using System;

namespace MitPlanner;

// Plan data types with no game or Dalamud dependency, so the offline checker (MitPlanner.Check) can
// use the same plan generator and cooldown check as the plugin. Moved here from Configuration.cs.

/// <summary>"Use this cooldown for that mechanic."</summary>
[Serializable]
public class PlanEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Which mechanic, as label + occurrence: "Stamp#2".</summary>
    public string EventKey { get; set; } = "";

    /// <summary>Base action ID (upgrades like Vengeance -> Damnation resolve automatically).</summary>
    public uint ActionId { get; set; }

    /// <summary>Press this many seconds before the mechanic lands. Negative: after it (a heal for its damage).</summary>
    public float LeadSeconds { get; set; } = 3f;

    /// <summary>A press for after the hit can still go out this long past its time (s).</summary>
    public const float AfterWindow = 4f;

    /// <summary>Seconds past the hit until which it's still worth pressing (0 for one that goes before it).</summary>
    public float OpenAfterHit() => LeadSeconds < 0 ? AfterWindow - LeadSeconds : 0;

    /// <summary>Let the plugin press it at the planned time (also needs the global switch).</summary>
    public bool AutoUse { get; set; } = false;

    /// <summary>Only call it out / press it depending on who the mechanic targets.</summary>
    public TargetCondition Condition { get; set; } = TargetCondition.Always;

    /// <summary>
    /// OT Sent Mits: cast this on whoever the mechanic targets (normally the MT) instead of
    /// on your current target. Pairs with "If I'm NOT targeted".
    /// </summary>
    public bool SendToTarget { get; set; } = false;

    /// <summary>
    /// Where it goes: on the tank, on you, on the boss, or (ground-targeted heals: Asylum, Sacred
    /// Soil, Earthly Star, Liturgy of the Bell) at the arena center. Default = the game's choice.
    /// </summary>
    public EntryPlacement Placement { get; set; } = EntryPlacement.Default;

    /// <summary>
    /// GCD spells (Adloquium, Eukrasian Diagnosis, ...) are callouts only unless this is on:
    /// auto-pressing a GCD can cut off a cast or delay your rotation.
    /// </summary>
    public bool AllowGcdAutoUse { get; set; } = false;
}

public enum EntryPlacement
{
    Default = 0,
    OnTank = 1,
    OnSelf = 2,
    OnBoss = 3,
    ArenaCenter = 4,
}

/// <summary>Which tank you are this pull; plans are kept separately for each.</summary>
public enum TankRole
{
    MainTank = 0,
    OffTank = 1,
}

public enum TargetCondition
{
    Always = 0,
    IfTargeted = 1,
    IfNotTargeted = 2,
    /// <summary>Healers: when the mechanic targets a tank (not a buster on someone else).</summary>
    IfTankTargeted = 3,
}
