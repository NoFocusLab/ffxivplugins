using FFXIVClientStructs.FFXIV.Client.Game;

namespace BeastmasterHelper;

/// <summary>
/// The Master's Bestiary as the game keeps it (FFXIVClientStructs' XBMManager: one unlock bit per beast).
/// [Assumption] IsPetUnlocked takes the XBMPet row id; the window shows Cu Sith (row 1, the starting beast)
/// as a check. NumUnlockedPets going up is the capture signal either way.
/// </summary>
public static unsafe class Bestiary
{
    /// <summary>The game has sent the list (it's requested when the job loads).</summary>
    public static bool Ready
    {
        get { var m = XBMManager.Instance(); return m != null && m->State == XBMManager.DataState.Received; }
    }

    public static int Count
    {
        get { var m = XBMManager.Instance(); return m == null ? -1 : m->NumUnlockedPets; }
    }

    /// <summary>Null when the list isn't loaded yet.</summary>
    public static bool? IsCaught(uint pet)
    {
        var m = XBMManager.Instance();
        if (m == null || m->State != XBMManager.DataState.Received) return null;
        return m->IsPetUnlocked(pet);
    }
}
