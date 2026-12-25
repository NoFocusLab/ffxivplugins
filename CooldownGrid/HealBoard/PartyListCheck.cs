using FFXIVClientStructs.FFXIV.Client.UI;

namespace CooldownGrid.HealBoard;

/// <summary>
/// The Heal Board leaves the game's party list alone (the owner, Dec 20: he places windows over it).
/// Cooldown Grid 0.9.0 hid the list's drawing while the board was up and put it back on unload.
/// In case a 0.9.0 session ended without putting it back, this makes sure it's drawn again, once,
/// the first time the party list window is found after load. Nothing else is ever done to it.
/// </summary>
public static unsafe class PartyListCheck
{
    private static bool done;

    public static void Update()
    {
        if (done) return;
        var mgr = RaptureAtkUnitManager.Instance();
        var addon = mgr == null ? null : mgr->GetAddonByName("_PartyList");
        if (addon == null || addon->RootNode == null) return;
        done = true;
        if (!addon->RootNode->IsVisible())
        {
            addon->RootNode->ToggleVisibility(true);
            Plugin.Log.Information("[HealBoard] Game party list was left hidden by an older version; drawn again.");
        }
    }
}
