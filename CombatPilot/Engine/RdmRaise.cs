namespace CombatPilot.Engine;

// Red Mage's Verraise. Pure code, no game access: the simulator's check runs the same rules.

public enum RaiseStep { None, Raise, Swiftcast, Cure, Wait }

/// <summary>
/// With someone to raise: Verraise only instant, with Dualcast or Swiftcast (never hard-cast, 10 s). With neither up,
/// Swiftcast is pressed; while it's down the rotation's next cast gives Dualcast.
/// </summary>
public static class RdmRaise
{
    /// <summary>After a cast ends (or Swiftcast is pressed) its status can take this long to show (s).</summary>
    public const double StatusLag = 0.4;

    /// <param name="forGcd">This slot is the GCD's (else a weave).</param>
    /// <param name="canHit">There's something for the rotation to cast at.</param>
    /// <param name="since">Seconds since your last cast bar ended or Swiftcast was pressed.</param>
    public static RaiseStep Next(bool dualcast, bool swiftcast, bool forGcd, double gcdLeft, bool swiftReady, bool moving, bool canHit, double since)
    {
        if (dualcast || swiftcast) return forGcd ? RaiseStep.Raise : RaiseStep.None;
        if (forGcd && since < StatusLag) return RaiseStep.Wait;
        // In a weave, or with the GCD standing idle. At the queue's edge the next cast goes first and gives Dualcast.
        if (swiftReady && (!forGcd || gcdLeft <= 0.05)) return RaiseStep.Swiftcast;
        // Nothing to cast at (between pulls, a boss away): Vercure on yourself for Dualcast.
        return forGcd && !canHit && !moving ? RaiseStep.Cure : RaiseStep.None;
    }
}
