using System;
using Dalamud.Plugin.Ipc;

namespace DailyTracker;

/// <summary>
/// Questionable's IPC (github.com/PunishXIV/Questionable, Questionable/External/QuestionableIpc.cs).
/// Quest ids are the Quest sheet row id's low 16 bits, as a decimal string. Every call is guarded:
/// if Questionable isn't loaded the calls return the fallback.
/// </summary>
public sealed class QuestionableIpc
{
    private readonly ICallGateSubscriber<bool> isRunning;
    private readonly ICallGateSubscriber<string?> currentQuestId;
    private readonly ICallGateSubscriber<string, bool> startQuest;
    private readonly ICallGateSubscriber<string, bool> stop;
    private readonly ICallGateSubscriber<string, bool> isReadyToAccept;
    private readonly ICallGateSubscriber<string, bool> addPriority;
    private readonly ICallGateSubscriber<bool> clearPriority;

    public QuestionableIpc()
    {
        var pi = Plugin.PluginInterface;
        isRunning = pi.GetIpcSubscriber<bool>("Questionable.IsRunning");
        currentQuestId = pi.GetIpcSubscriber<string?>("Questionable.GetCurrentQuestId");
        startQuest = pi.GetIpcSubscriber<string, bool>("Questionable.StartQuest");
        stop = pi.GetIpcSubscriber<string, bool>("Questionable.Stop");
        isReadyToAccept = pi.GetIpcSubscriber<string, bool>("Questionable.IsReadyToAcceptQuest");
        addPriority = pi.GetIpcSubscriber<string, bool>("Questionable.AddQuestPriority");
        clearPriority = pi.GetIpcSubscriber<bool>("Questionable.ClearQuestPriority");
    }

    public static string Id(uint questRowId) => (questRowId & 0xFFFF).ToString();

    /// <summary>True when Questionable answers at all.</summary>
    public bool Available => Try(() => { isRunning.InvokeFunc(); return true; }, false);
    public bool IsRunning => Try(() => isRunning.InvokeFunc(), false);
    public string? CurrentQuestId => Try(() => currentQuestId.InvokeFunc(), null);

    /// <summary>
    /// For a repeatable allied society quest Questionable answers true only if it's offered today,
    /// not yet done today and not already accepted.
    /// </summary>
    public bool IsReadyToAccept(uint questRowId) => Try(() => isReadyToAccept.InvokeFunc(Id(questRowId)), false);
    public bool AddPriority(uint questRowId) => Try(() => addPriority.InvokeFunc(Id(questRowId)), false);
    public bool ClearPriority() => Try(() => clearPriority.InvokeFunc(), false);
    public bool Start(uint questRowId) => Try(() => startQuest.InvokeFunc(Id(questRowId)), false);
    public bool Stop() => Try(() => stop.InvokeFunc("Daily Tracker"), false);

    private static T Try<T>(Func<T> call, T fallback)
    {
        try { return call(); }
        catch (Exception) { return fallback; }
    }
}
