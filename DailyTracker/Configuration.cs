using System;
using System.Collections.Generic;
using Dalamud.Configuration;

namespace DailyTracker;

public enum ResetKind { Daily, Weekly }

/// <summary>A checklist line the user added (Fashion Report, hunts...): ticked by hand, clears itself at the reset.</summary>
[Serializable]
public class ManualItem
{
    public string Name { get; set; } = "";
    public ResetKind Reset { get; set; } = ResetKind.Daily;
    /// <summary>When it was ticked (UTC). Counts as done while this is after the last reset.</summary>
    public DateTime DoneAt { get; set; } = DateTime.MinValue;
}

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    // ---- Tracker window
    public bool ShowTracker { get; set; } = true;
    public bool Locked { get; set; } = false;
    /// <summary>Hide lines that are done for this reset.</summary>
    public bool HideDone { get; set; } = false;
    public bool ShowInCombat { get; set; } = false;
    public bool ShowInDuties { get; set; } = false;
    /// <summary>Built-in lines switched off (by <see cref="Checklist"/> key). Everything else is shown.</summary>
    public HashSet<string> HiddenItems { get; set; } = new();
    // Replace, don't append: otherwise every load adds the saved items to the default Fashion Report.
    [Newtonsoft.Json.JsonProperty(ObjectCreationHandling = Newtonsoft.Json.ObjectCreationHandling.Replace)]
    public List<ManualItem> ManualItems { get; set; } = new()
    {
        new ManualItem { Name = "Fashion Report", Reset = ResetKind.Weekly },
    };

    // ---- Allied societies
    /// <summary>BeastTribe row ids ticked for "Queue dailies".</summary>
    public HashSet<uint> SelectedSocieties { get; set; } = new();
    /// <summary>Dailies to set up per ticked society (the game allows 3 per society a day).</summary>
    public int PerSociety { get; set; } = 3;
    /// <summary>Empty Questionable's priority list before adding the dailies.</summary>
    public bool ClearQuestionablePriority { get; set; } = false;
    /// <summary>Change class (by gearset) for each daily while Questionable runs them; it doesn't do this itself.</summary>
    public bool SwitchClass { get; set; } = true;
    /// <summary>Run queued dailies with BossMod instead of BossMod Reborn, and swap back after.</summary>
    public bool SwapBossMod { get; set; } = true;
    /// <summary>BossMod Reborn is off because of a run; put it back when the dailies are done.</summary>
    public bool BossModSwapped { get; set; }
    /// <summary>Queued dailies not yet seen complete while swapped.</summary>
    public System.Collections.Generic.List<uint> BossModQuests { get; set; } = new();
    /// <summary>Gearset (0-based) to use for combat society dailies; -1 = the highest-level combat gearset.</summary>
    public int CombatGearset { get; set; } = -1;
    /// <summary>At the tomestone cap, say Yes to "you will not be able to receive all the following" during society dailies.</summary>
    public bool AcceptOverCapTomestones { get; set; } = true;
    /// <summary>Hide societies at max rank in the Allied Societies window.</summary>
    public bool HideMaxed { get; set; } = false;

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}
