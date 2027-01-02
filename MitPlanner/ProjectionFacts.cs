using System;
using System.Numerics;

namespace MitPlanner;

/// <summary>Who a mechanic is going to hit, and how we know.</summary>
public enum TargetSource
{
    Unknown,
    HeadMarker,   // a marker cactbot associates with this mechanic is on the player
    CastTarget,   // the boss's cast bar for this ability names the player
    Aggro,        // nothing more specific yet: whoever the boss is attacking
}

public readonly record struct TargetCheck(bool IsMe, TargetSource Source, ulong TargetObjectId = 0)
{
    public string Describe() => Source switch
    {
        TargetSource.HeadMarker => "marker",
        TargetSource.CastTarget => "cast",
        TargetSource.Aggro => "aggro",
        _ => "unknown",
    };
}

/// <summary>Where a press goes: a party member to cast on, or a spot for a ground-targeted heal.</summary>
public readonly record struct PressTarget(ulong ObjectId, Vector3? Location, string? Label, bool Unresolved = false)
{
    public static readonly PressTarget Default = new(0, null, null);
}


/// <summary>Live cooldown/charge state for one ability.</summary>
public readonly record struct AbilityStatus(
    float Remaining,      // seconds until usable (next charge, for charge abilities)
    int Charges,          // current charges (0 if not a charge ability)
    int MaxCharges,       // 1 for normal abilities
    bool OnCooldown,      // no use available right now because of cooldown
    bool Usable);         // the game would accept a press right now


public sealed class PlanPressState
{
    public bool Started;
    public DateTime StartedAt;
    public DateTime? DueAt;      // since when its press time has passed
    public float LateStart;      // how late it already was then (the clock jumped): see PlanProjection.ObserveDue
    public bool Placed;          // Earthly Star is on the field
    public bool PrereqUp;        // Eukrasia was seen up (its spell then uses it up)
    public DateTime? MainPressedAt; // a GCD spell's auto-press was accepted at
    public DateTime? ExpectedCastEnd;
    public bool Interrupted;
    public uint AcceptedMainAction;
    public ulong AcceptedTarget;
    public bool AcceptedTargetAmbiguous;
    public ulong ObservedCastTarget;
    public System.Collections.Generic.HashSet<ulong> SeenEffect = new();
    public bool CooldownAtStart;
    public int ChargesAtStart;
    public bool Done;
    public DateTime DoneAt;
    public DateTime LastAutoPress = DateTime.MinValue;
    public int AutoPresses;
    public DateTime? ClaimedAt;     // since when it has kept GCD slots for itself
    public bool Logged;             // its outcome is in the log
    public string Waiting = "";     // why it wasn't pressed, last time it was due
}
