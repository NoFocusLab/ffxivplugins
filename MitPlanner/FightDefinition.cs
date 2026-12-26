using System.Collections.Generic;

namespace MitPlanner;

/// <summary>A fight the plugin knows: which zone, which timeline, and default mechanic tags.</summary>
/// <param name="Category">"ShB Trial", "DT Raid", ... (from cactbot's folder layout).</param>
/// <param name="Path">Timeline path inside the bundle ("05-shb/trial/ruby_weapon").</param>
public sealed record FightDefinition(
    uint TerritoryId,
    string Name,
    string Category,
    string Path,
    Dictionary<string, MechanicType> DefaultTags,
    IReadOnlyDictionary<string, uint>? HeadMarkers = null,  // label -> head marker that marks the target
    IReadOnlyDictionary<MechanicType, uint[]>? TriggerIds = null,   // cactbot trigger ability ids by type
    IReadOnlyDictionary<uint, MechanicType>? MarkerKinds = null,    // head marker id -> type (cactbot triggers)
    int SyncLevel = 0)                                              // duty's level sync (0 = none)
{
    /// <summary>Labels tagged by the mechanics library: a head marker seen in game may still correct these.</summary>
    public HashSet<string> LibraryLabels { get; } = new(System.StringComparer.Ordinal);

    public string Display => $"{Name}  [{Category}]";
}
