using Dalamud.Game.ClientState.Objects.Types;
using NativeBattleChara = FFXIVClientStructs.FFXIV.Client.Game.Character.BattleChara;

namespace Shared;

/// <summary>Reading cast bars off the object table without crashing on the enemies that have none.</summary>
internal static class CastBar
{
    /// <summary>
    /// Is it casting? Some fights spawn helper enemies with no cast data at all. Dalamud's own IsCasting (and
    /// CastActionId, CastTargetObjectId, TotalCastTime, CurrentCastTime) throws on those, every frame until they're
    /// gone. Ask this first when going through the object table; read the others only when it says yes.
    /// </summary>
    public static unsafe bool IsCastingSafe(this IBattleChara c) =>
        c.Address != 0 && ((NativeBattleChara*)c.Address)->GetCastInfo() != null && c.IsCasting;
}
