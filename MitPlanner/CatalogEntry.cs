namespace MitPlanner;

/// <summary>An ability the current job can use that has its own cooldown.</summary>
/// <param name="CanTargetAlly">The game lets this target another party member (OT Sent Mits).</param>
/// <param name="IsGcd">On the global cooldown (healer shields like Adloquium): callouts only unless allowed.</param>
/// <param name="CastSeconds">Base cast time from the sheet (the live, spell-speed-adjusted value comes from Timing).</param>
/// <param name="IsGround">Ground-targeted (Asylum, Sacred Soil, Earthly Star, Liturgy of the Bell).</param>
public sealed record CatalogEntry(uint ActionId, string Name, uint Icon, int Level, float RecastSeconds, bool CanTargetAlly,
    bool IsGcd = false, float CastSeconds = 0, bool IsGround = false);
