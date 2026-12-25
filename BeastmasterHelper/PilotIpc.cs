using System;
using Dalamud.Plugin.Ipc;

namespace BeastmasterHelper;

/// <summary>
/// Combat Pilot over IPC (optional): whether it's Live on this job, and pausing it while a capture fight is
/// fought by hand (it would kill the beast before Capture). Every call is guarded.
/// </summary>
public sealed class PilotIpc
{
    private readonly ICallGateSubscriber<bool> live = Plugin.PluginInterface.GetIpcSubscriber<bool>("CombatPilot.Live");
    private readonly ICallGateSubscriber<bool, bool> setPaused = Plugin.PluginInterface.GetIpcSubscriber<bool, bool>("CombatPilot.SetPaused");
    private bool pausedByUs;

    /// <summary>Live and not paused (by anyone).</summary>
    public bool IsLive => Try(() => live.InvokeFunc(), false);

    /// <summary>Pause it for a capture fight; only if it's Live. Remembers that we did, to resume it after.</summary>
    public void Pause()
    {
        if (pausedByUs || !IsLive) return;
        if (Try(() => setPaused.InvokeFunc(true), false)) pausedByUs = true;
    }

    /// <summary>Resume it if we paused it.</summary>
    public void Resume()
    {
        if (!pausedByUs) return;
        Try(() => setPaused.InvokeFunc(false), false);
        pausedByUs = false;
    }

    public bool PausedByUs => pausedByUs;

    private static T Try<T>(Func<T> call, T fallback)
    {
        try { return call(); }
        catch (Exception) { return fallback; } // Combat Pilot not installed / older version
    }
}
