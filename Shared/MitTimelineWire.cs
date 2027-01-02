using System;
using System.Collections.Generic;
using System.Linq;

namespace Shared;

public enum IntentPhase { Scheduled, InFlight, Fulfilled }

/// <summary>Exact scheduled-hit duplicate-prevention obligation, not a claim that HP is safe.
/// Signed deadline is the scheduled press start; Room is how long after it the press may still have to wait for the
/// GCD or a running cast before it counts as late (0 from an older provider). Optional V3 phase distinguishes native
/// progress/completion. SingleTarget false on a buster: a shared one, and the recipients are the tanks it covers.</summary>
public sealed record PendingMitigation(string EventKey, uint ActionId, double DueIn, bool Auto, bool Eligible, bool SingleTarget, string[] Recipients,
    IntentPhase Phase = IntentPhase.Scheduled, double Room = 0)
{
    public const double GraceSeconds = 1;
    public static bool AssessWindow(double due, double hitIn, double headsUp, double afterHit) =>
        (due <= headsUp || (hitIn > 0 && hitIn <= 6)) && hitIn >= -1 - afterHit;
    public static bool DisplayWindow(double due, double headsUp) => due <= headsUp;
    public static bool InGrace(double dueIn, double hitIn, double room = 0) => double.IsFinite(dueIn) && double.IsFinite(hitIn) && hitIn > 0 && !Overdue(dueIn, room);
    /// <summary>The one deadline for the auto-press, the GCD claim, the reservation and the ownership of the hit.</summary>
    public static bool Overdue(double dueIn, double room) => !(dueIn >= -(GraceSeconds + Math.Max(0, room)));

    public static bool Owns(IntentPhase phase,double dueIn,double hitIn,double room=0) =>
        double.IsFinite(dueIn) && double.IsFinite(hitIn) && hitIn>0 && dueIn<hitIn &&
        (phase==IntentPhase.Scheduled ? InGrace(dueIn,hitIn,room) : phase is IntentPhase.InFlight or IntentPhase.Fulfilled);

    public static PendingMitigation? Create(string eventKey, uint actionId, double dueIn, double hitIn, bool auto, bool singleTarget,
        string[] recipients, bool plausible, double readyIn, IntentPhase phase=IntentPhase.Scheduled,double arrivalLead=0,double room=0)
    {
        if (string.IsNullOrWhiteSpace(eventKey) || actionId == 0 || !Owns(phase,dueIn,hitIn,room) ||
            (phase==IntentPhase.Scheduled && (!plausible || !double.IsFinite(readyIn) || readyIn<0 || readyIn>Math.Max(0,dueIn+GraceSeconds+Math.Max(0,room))+0.05 ||
                !double.IsFinite(arrivalLead)||arrivalLead<0||Math.Max(readyIn,Math.Max(0,dueIn))+arrivalLead>=hitIn)) ||
            recipients.Length==0 || recipients.Any(string.IsNullOrWhiteSpace) || (singleTarget&&recipients.Length!=1)) return null;
        return new(eventKey,actionId,dueIn,auto,true,singleTarget,recipients.Distinct().ToArray(),phase,Math.Max(0,room));
    }
}

/// <summary>Shared versioned wire contract. V1/V2 arrays are unchanged. V3 consists of a JSON row per
/// exact timeline event, with observed effects and eligible intent kept distinct.</summary>
public sealed record TimelineHitV3(string EventKey, double In, int Kind, double Weight, double Samples,
    Dictionary<string, string> ConfirmedEffects, PendingMitigation[] Pending, string[] Targets, string CastActor, uint CastAction);
