using System;
using System.Collections.Generic;

namespace CooldownGrid.HealBoard;

/// <summary>Where a ground-placed heal (Asylum, Sacred Soil, Earthly Star, Liturgy of the Bell) goes.</summary>
public enum GroundPlacement
{
    Self = 0,
    Tank = 1,
    ArenaCentre = 2,
}

/// <summary>One heal button on the board.</summary>
[Serializable]
public class HealButton
{
    public uint ActionId { get; set; }

    /// <summary>Only used by ground-placed heals.</summary>
    public GroundPlacement Placement { get; set; } = GroundPlacement.Self;
}

/// <summary>A healer job's Heal Board layout.</summary>
[Serializable]
public class HealBoardJob
{
    /// <summary>Plain left-click on a party bar casts this on that member.</summary>
    public uint LeftClick { get; set; }

    /// <summary>Plain right-click on a party bar casts this on that member.</summary>
    public uint RightClick { get; set; }

    /// <summary>The heal buttons under the bars, in display order.</summary>
    public List<HealButton> Buttons { get; set; } = new();
}
