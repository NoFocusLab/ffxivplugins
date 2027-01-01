using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.Chat;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;

namespace RaiseCallouts;

/// <summary>
/// Hard-cast raises are announced from your cast bar (a short delay in, so an instant cancel says
/// nothing). Instant raises (Swiftcast, Dualcast) have no cast bar, so they're announced the moment
/// the press is accepted; one that wasn't seen being pressed is announced when it lands.
/// One message per target until they're up again, so a cast you stop and restart isn't repeated.
/// </summary>
public sealed unsafe class Announcer : IDisposable
{
    // Every single-target raise: the jobs' own, then the field-content ones (ids from the game's Action sheet).
    private static readonly Dictionary<uint, string> Raises = new()
    {
        [125] = "Raise", [173] = "Resurrection", [3603] = "Ascend", [7523] = "Verraise", [24287] = "Egeiro", [18317] = "Angel Whisper",
        [12996] = "Raise L", [20730] = "Lost Arise", [22345] = "Lost Sacrifice", [20735] = "Resistance Phoenix",
        [29731] = "Variant Raise", [29734] = "Variant Raise II", [41634] = "Revive", [49070] = "Occult Raise",
    };

    // Status 148 = "Raise" (resurrection pending) on the dead player.
    private const uint RaisePendingStatus = 148;

    // Say it again for the same target after this long, even if they never got up.
    private const double RepeatSeconds = 60;

    private readonly Configuration config;
    private readonly Hook<ActionEffectHandler.Delegates.Receive>? hook;
    private readonly Hook<ActionManager.Delegates.UseAction>? useHook;
    private readonly Dictionary<ulong, DateTime> announced = new();   // target -> when
    private DateTime castSeenAt = DateTime.MinValue;
    private (uint Action, ulong Target) castKey;
    private bool castAnnounced;
    private (string Text, long At) sent;   // last party line, until it shows in chat

    public Announcer(Configuration config)
    {
        this.config = config;
        Plugin.Framework.Update += OnUpdate;
        Plugin.ChatGui.ChatMessage += OnChat;
        try
        {
            hook = Plugin.GameInterop.HookFromAddress<ActionEffectHandler.Delegates.Receive>(
                ActionEffectHandler.MemberFunctionPointers.Receive, OnActionEffect);
            hook.Enable();
        }
        catch (Exception ex) { Plugin.Log.Error(ex, "RaiseCallouts: couldn't hook action effects"); }
        try
        {
            useHook = Plugin.GameInterop.HookFromAddress<ActionManager.Delegates.UseAction>(
                ActionManager.MemberFunctionPointers.UseAction, OnUseAction);
            useHook.Enable();
        }
        catch (Exception ex) { Plugin.Log.Error(ex, "RaiseCallouts: couldn't hook presses (instant raises are announced when they land)"); }
    }

    public void Dispose()
    {
        Plugin.Framework.Update -= OnUpdate;
        Plugin.ChatGui.ChatMessage -= OnChat;
        useHook?.Dispose();
        hook?.Dispose();
    }

    public static string Format(string template, string target, string spell, bool instant) =>
        template.Replace("{target}", target).Replace("{spell}", spell).Replace("{how}", instant ? " (instant)" : "");

    // ---- hard casts
    private void OnUpdate(IFramework framework)
    {
        try
        {
            ForgetRaised();
            var me = Plugin.ObjectTable.LocalPlayer;
            if (me == null || !me.IsCasting || !Raises.TryGetValue(me.CastActionId, out var spell))
            {
                castKey = default; castAnnounced = false;
                return;
            }
            var key = (me.CastActionId, me.CastTargetObjectId);
            if (key != castKey) { castKey = key; castSeenAt = DateTime.UtcNow; castAnnounced = false; }
            if (castAnnounced || (DateTime.UtcNow - castSeenAt).TotalMilliseconds < config.CastDelayMs) return;
            castAnnounced = true;
            if (Plugin.ObjectTable.SearchById(me.CastTargetObjectId) is not { } target) return;
            Announce(target, spell, instant: false, $"cast seen {(DateTime.UtcNow - castSeenAt).TotalMilliseconds:0} ms ago");
        }
        catch (Exception ex) { Plugin.Log.Warning(ex, "RaiseCallouts: update failed"); }
    }

    // ---- instant raises
    private bool OnUseAction(ActionManager* manager, ActionType type, uint actionId, ulong targetId, uint extraParam,
        ActionManager.UseActionMode mode, uint comboRouteId, bool* outOptAreaTargeted)
    {
        // Asked before the press goes through: it spends Swiftcast/Dualcast.
        string? spell = null;
        try
        {
            if (type == ActionType.Action && Raises.TryGetValue(actionId, out var name) &&
                ActionManager.GetAdjustedCastTime(type, actionId) == 0) spell = name;
        }
        catch (Exception ex) { Plugin.Log.Warning(ex, "RaiseCallouts: press check failed"); }

        var used = useHook!.Original(manager, type, actionId, targetId, extraParam, mode, comboRouteId, outOptAreaTargeted);
        if (!used || spell == null) return used;
        try
        {
            var target = targetId is 0 or 0xE0000000 ? Plugin.TargetManager.Target : Plugin.ObjectTable.SearchById(targetId);
            // Only a dead target: otherwise the game picked someone else, and the landing names them.
            // Next frame, so the chat line isn't sent from inside the press.
            if (target is IBattleChara { CurrentHp: 0 }) {
                var pressed = Environment.TickCount64;
                Plugin.Framework.RunOnTick(() => Announce(target, spell, instant: true, $"pressed {Environment.TickCount64 - pressed} ms ago"));
            }
        }
        catch (Exception ex) { Plugin.Log.Warning(ex, "RaiseCallouts: press failed"); }
        return used;
    }

    private void OnActionEffect(uint casterEntityId, Character* casterPtr, Vector3* targetPos,
        ActionEffectHandler.Header* header, ActionEffectHandler.TargetEffects* effects, GameObjectId* targetEntityIds)
    {
        hook!.Original(casterEntityId, casterPtr, targetPos, header, effects, targetEntityIds);
        try
        {
            var me = Plugin.ObjectTable.LocalPlayer;
            if (me == null || header == null || casterEntityId != me.EntityId || header->NumTargets == 0) return;
            if (!Raises.TryGetValue(header->ActionId, out var spell)) return;
            var targetId = (uint)targetEntityIds[0].ObjectId;
            if (Plugin.ObjectTable.SearchByEntityId(targetId) is not { } target) return;
            Announce(target, spell, instant: true, "landed");
        }
        catch (Exception ex) { Plugin.Log.Warning(ex, "RaiseCallouts: action effect failed"); }
    }

    /// <summary>Someone who is up again (or was called long ago) can be announced anew.</summary>
    private void ForgetRaised()
    {
        if (announced.Count == 0) return;
        foreach (var (id, at) in announced.ToList())
            if ((DateTime.UtcNow - at).TotalSeconds > RepeatSeconds ||
                Plugin.ObjectTable.SearchById(id) is IBattleChara { CurrentHp: > 0 })
                announced.Remove(id);
    }

    private void Announce(IGameObject target, string spell, bool instant, string why)
    {
        if (!config.Enabled || announced.ContainsKey(target.GameObjectId)) return;
        if (config.DutiesOnly && !Plugin.Condition[ConditionFlag.BoundByDuty] && !Plugin.Condition[ConditionFlag.BoundByDuty56]) return;
        var inParty = Plugin.PartyList.Length > 1;
        if (config.OnlyInParty && !inParty) return;

        // Someone else's raise already on them. Ours isn't yet, even as it lands: the status follows the effect.
        if (config.SkipIfAlreadyRaised && target is IBattleChara bc &&
            bc.StatusList.Any(s => s.StatusId == RaisePendingStatus))
            return;

        announced[target.GameObjectId] = DateTime.UtcNow;
        var text = Format(config.Template, target.Name.TextValue, spell, instant).Replace("\n", " ").Trim();
        if (text.Length == 0) return;
        if (config.Channel == Channel.Echo || !inParty) Plugin.ChatGui.Print(text);
        else
        {
            // Timing for late-callout reports: what triggered it, then how long the server took to show it.
            Plugin.Log.Information($"RaiseCallouts: sending {spell} callout ({why})");
            sent = (text, Environment.TickCount64);
            Send("/p " + text);
        }
    }

    private void OnChat(IHandleableChatMessage message)
    {
        if (sent.Text == null || !message.Message.TextValue.Contains(sent.Text)) return;
        Plugin.Log.Information($"RaiseCallouts: callout showed in chat {Environment.TickCount64 - sent.At} ms after sending");
        sent = default;
    }

    /// <summary>Send a line through the chat box, like typing it (same as the game's own macro path).</summary>
    private static void Send(string line)
    {
        if (line.Length > 400) line = line[..400];
        var ui = UIModule.Instance();
        if (ui == null) return;
        var str = Utf8String.FromString(line);
        try { ui->ProcessChatBoxEntry(str); }
        finally { str->Dtor(true); }
    }
}
