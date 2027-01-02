using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Shared;

namespace MitPlanner;

// Offline-visible projection seam. All input values describe native observations; policy remains here.
public readonly record struct ProjectionActor(ulong Id, uint Entity, uint Job, uint Hp, bool IsDead, Vector3 Position, string? Name = null, int Level = 100);
public readonly record struct ProjectionParty(uint Entity, uint Hp, ulong ObjectId);
public readonly record struct ProjectionAction(uint AdjustedId, bool Castable, bool PrereqCastable, bool OnCooldown, float Remaining, float CastSeconds, float? EffectRange, float Range, float PrereqSeconds=0, float GcdRoom=0);
/// <summary>GcdRoom: seconds of the press time that only wait for a rolling GCD. Cast and Prereq: from the press until it lands.
/// Ready: seconds until its cooldown (or the GCD) lets it go out.</summary>
public readonly record struct PressTiming(float GcdRoom,float Cast,float Prereq,float Ready=0);
public readonly record struct CastObservation(ulong Actor, uint Action, ulong Recipient, float Remaining, bool Casting);
public readonly record struct NativeGcdObservation(bool Active,uint ActionId,float Elapsed);
public readonly record struct NativePlanProgress(uint PlayerCastAction,float PlayerCastRemaining,uint AdjustedPressId,
    NativeGcdObservation LastGcd,DateTime? AcceptedAt,bool PrereqSeen,ulong PlayerCastTarget=0,float LateStart=0);
public readonly record struct PlanProbe(bool Running, bool Preview, bool Enabled, bool AutoUse, Func<bool> PilotLive, bool Moving,
    bool Done, bool Placed, bool MissingResource, bool Needed, TargetCheck? ConditionTarget, ulong SendTarget,
    PressTarget Placement, CatalogEntry? Ability, ProjectionActor? Me, Func<TargetCheck> HitTarget,
    Func<ulong, ProjectionActor?> Actor, Func<IEnumerable<ProjectionParty>> Party,
    Func<uint, ulong, ProjectionAction> NativeAction, Func<ulong, bool> IsTank,
    NativePlanProgress Progress = default, PlanPressState? State=null, DateTime ObservationAt=default,
    Func<ulong,IEnumerable<ProjectionStatus>>? Statuses=null);

public sealed record ProjectionHitRow(TimelineEvent Event, MechanicType Type, float In, int Kind, float Raw, float Targets, Dictionary<string,string> Effects);
public readonly record struct ProjectionStatus(string Name, float Left, uint Source);

public static class PlanProjection
{
    // Raw recast-group observations; production and fixtures use the same current completion predicate.
    public static bool GcdUsedWithin(NativeGcdObservation g,uint adjustedAction,float seconds) =>
        g.Active && g.ActionId==adjustedAction && g.Elapsed<=seconds;
    public static bool GcdStartedWithin(NativeGcdObservation g,float seconds) => g.Active && g.Elapsed<=seconds;
    public static void StartObservation(PlanPressState state,AbilityStatus status,DateTime now)
    {
        state.Started=true;state.StartedAt=now;state.CooldownAtStart=status.OnCooldown;state.ChargesAtStart=status.Charges;
    }

    public static void RecordAccepted(PlanPressState state,bool accepted,bool isGcd,DateTime now,uint mainAction=0,ulong explicitTarget=0)
    {
        if(!accepted)return;
        if(state.Interrupted)
        {
            state.MainPressedAt=null;state.ObservedCastTarget=0;state.AcceptedTarget=0;state.AcceptedTargetAmbiguous=false;
        }
        if(isGcd)state.MainPressedAt??=now;
        if(mainAction!=0)
        {
            state.AcceptedMainAction=mainAction;
            if(explicitTarget!=0)
            {
                if(state.AcceptedTarget!=0&&state.AcceptedTarget!=explicitTarget)state.AcceptedTargetAmbiguous=true;
                if(!state.AcceptedTargetAmbiguous)state.AcceptedTarget=explicitTarget;
            }
        }
        state.Interrupted=false;
    }

    public static void CheckDone(PlanEntry entry, PlanPressState st, AbilityStatus status, bool isGcd, bool matures, Func<DateTime> clock, Func<uint,uint> adjusted, Func<uint,float,bool> gcdUsedWithin, Func<float,bool> gcdStartedWithin,NativePlanProgress progress=default)
    {
        var done = false;
        if (matures)
        {
            // Star on the field: the button has turned into Stellar Detonation.
            var starOut = adjusted(entry.ActionId) != entry.ActionId;
            if (starOut) st.Placed = true;
            else if (st.Placed) done = true; // detonated (or it went off by itself)
        }
        else if (isGcd)
        {
            // [Assumption] the GCD's recast records the spell that went off (Eukrasian Diagnosis, not
            // the Diagnosis button). Two more ways to tell, so it's never cast twice if that's wrong:
            // Eukrasia was up and is now used up; or the GCD started after our accepted press.
            var now=clock();
            if (MatchingCast(entry,progress,adjusted(entry.ActionId)))
            {
                st.ExpectedCastEnd=now.AddSeconds(progress.PlayerCastRemaining);
                if(progress.PlayerCastTarget!=0)st.ObservedCastTarget=progress.PlayerCastTarget;
                st.Interrupted=false;
                return; // recast may already be rolling while the actual intended cast is still in flight
            }
            if (st.ExpectedCastEnd is { } end)
            {
                st.ExpectedCastEnd=null;
                if(now.AddSeconds(.15)<end) {st.Interrupted=true;st.ObservedCastTarget=0;return;}
            }
            done = !st.Interrupted && gcdUsedWithin(entry.ActionId,(float)(now-st.StartedAt).TotalSeconds);
            var pressId = HealerKits.PressId(entry.ActionId);
            if (HealerKits.Prereq(entry.ActionId) != 0)
            {
                var up = adjusted(pressId) != pressId;
                if (up) st.PrereqUp = true;
                // Losing Eukrasia alone does not prove the intended spell went out.
            }
            // Any unrelated GCD after an accepted press is not evidence of the intended action.
        }
        else
        {
            // Once it's been seen ready, any later cooldown start counts as "pressed".
            if (st.CooldownAtStart && !status.OnCooldown)
            {
                st.CooldownAtStart = false;
                st.ChargesAtStart = status.Charges;
            }
            done = (!st.CooldownAtStart && status.OnCooldown) ||
                   (status.MaxCharges > 1 && status.Charges < st.ChargesAtStart);
        }
        if (!done) return;
        st.Done = true;
        st.DoneAt = clock();
    }


    public static IEnumerable<ProjectionHitRow> Rows(IEnumerable<TimelineEvent> visibleEvents, FightDefinition fight, float now,
        Func<TimelineEvent,MechanicType> tag, Func<TimelineEvent,HitInfo?> hit, Func<TimelineEvent,MechanicType,float?> near,
        Func<TimelineEvent,MechanicType,Dictionary<string,string>> confirmed)
    {
        foreach (var e in visibleEvents.Where(e => !e.Hidden && e.Time >= now && e.Time <= now + 15).Take(40))
        {
            var t = tag(e);
            var kind = t.IsBuster() ? 1 : t.IsPartyHit() ? 2 : 0;
            if (kind == 0) continue;
            var sample = hit(e);
            yield return new(e,t,e.Time-now,kind,sample?.Raw ?? near(e,t) ?? HitWeights.Default(t,fight),sample?.Targets ?? 0,confirmed(e,t));
        }
    }

    public static Dictionary<string,string> Confirmed(TimelineEvent ev, MechanicType type, float now, bool enabled, bool running, bool preview,
        IEnumerable<PlanEntry>? plan, ProjectionActor? me, Func<Guid,bool> done, Func<TargetCheck> hitTarget,
        Func<ulong,ProjectionActor?> actor, Func<IEnumerable<ProjectionParty>> party, Func<ulong,bool> isTank,
        Func<ulong,IEnumerable<ProjectionStatus>> statuses)
    {
        if (!enabled || !running || preview || plan == null || me is not { } self || HealerKits.For(self.Job) is not { } kit) return new();
        var seconds = ev.Time-now;
        if (seconds < 0) return new();
        var buster = type.IsBuster();
        var shared = type == MechanicType.SharedTankBuster;
        if (!buster && !type.IsPartyHit()) return new();
        var candidates = plan.Where(entry => entry.EventKey == ev.Key && entry.LeadSeconds >= 0 && done(entry.Id) &&
            kit.ById(entry.ActionId) is { } tool && (tool.Use == HealerUse.Party || buster && tool.Use == HealerUse.Tank)).ToList();
        if (candidates.Count == 0) return new();
        var recipients = new List<ProjectionActor>();
        if (shared) recipients.AddRange(Tanks(self,party,actor,isTank));
        else if (buster)
        {
            var target = hitTarget();
            if (target.Source is not (TargetSource.HeadMarker or TargetSource.CastTarget) ||
                actor(target.TargetObjectId) is not { Hp: > 0 } tank || !isTank(tank.Id)) return new();
            recipients.Add(tank);
        }
        else
        {
            recipients.Add(self);
            foreach (var p in party())
            {
                if (p.Entity == self.Entity || p.Hp == 0) continue;
                if (actor(p.ObjectId) is not { } member) return new();
                recipients.Add(member);
            }
        }
        foreach (var entry in candidates)
        {
            var effects = new Dictionary<string,string>();
            foreach (var c in recipients)
            {
                var effect = PlanCoverage.ObservedEffect(entry.ActionId,true,seconds,
                    statuses(c.Id).Where(s => s.Source == self.Entity).Select(s => (s.Name,s.Left)));
                if (effect == null) { if (shared) continue; break; } // shared: each tank on its own evidence
                effects[c.Id.ToString("X")] = effect;
            }
            if (shared ? effects.Count > 0 : effects.Count == recipients.Count) return effects;
        }
        return new();
    }
    private static IEnumerable<ProjectionActor> Tanks(ProjectionActor me,Func<IEnumerable<ProjectionParty>> party,Func<ulong,ProjectionActor?> actor,Func<ulong,bool> isTank) =>
        party().Where(p=>p.Entity!=me.Entity&&p.Hp>0).Select(p=>actor(p.ObjectId)).OfType<ProjectionActor>().Where(a=>a.Hp>0&&isTank(a.Id));

    /// <summary>How long after its press time a plan entry is still on time: the GCD room, or as long as a cast of yours blocks the press.
    /// Time the clock skipped doesn't count against it.</summary>
    private static float LateRoom(float gcdRoom,float due,NativePlanProgress p)
    {
        var room=gcdRoom+Math.Max(0,p.LateStart);
        return p.PlayerCastAction!=0&&p.PlayerCastRemaining>0?Math.Max(room,-due):room;
    }

    /// <summary>Call every frame with the signed time to the press. The timeline jumps to its next sync (a phase start, a
    /// boss's cast bar), which can put the press time seconds in the past at once: the press then gets its full grace from
    /// that moment, not from a time that never came. Alone (Combat Pilot isn't healing) nobody takes a late press over,
    /// so it stays on time for as long as it can still land.</summary>
    public static void ObserveDue(PlanPressState state,float due,DateTime now,bool alone)
    {
        if(due>0){state.DueAt=null;state.LateStart=0;return;}
        state.DueAt??=now;
        state.LateStart=alone?-due:Math.Max(0,-due-(float)(now-state.DueAt.Value).TotalSeconds);
    }

    public static bool Applies(PlanEntry entry, TargetCheck t, Func<ulong, bool> isTank) =>
        t.Source != TargetSource.Unknown && entry.Condition switch
        {
            TargetCondition.IfTargeted => t.IsMe,
            TargetCondition.IfNotTargeted => !t.IsMe,
            TargetCondition.IfTankTargeted => isTank(t.TargetObjectId),
            _ => true,
        };

    // Exact shared condition with PlanTracker's OnUpdate. The precondition remains on the live plan,
    // not inferred from a known status or fabricated by a test.
    public static bool ConditionAllows(PlanEntry e, TargetCheck? t, ulong send, ProjectionActor? me, CatalogEntry? ability, Func<ulong, bool> isTank) =>
        (e.Condition == TargetCondition.Always || (t is { } check && Applies(e, check, isTank))) &&
        (!(e.SendToTarget && ability?.CanTargetAlly == true) || (send != 0 && send != me?.Id));

    private static bool MatchingCast(PlanEntry entry,NativePlanProgress p,uint adjusted) =>
        p.PlayerCastAction!=0 && p.PlayerCastRemaining>0 && (p.PlayerCastAction==entry.ActionId||
            p.PlayerCastAction==adjusted||(p.PlayerCastAction==p.AdjustedPressId&&
            (HealerKits.Prereq(entry.ActionId)==0||p.AdjustedPressId!=HealerKits.PressId(entry.ActionId))));

    public static bool FreshPrerequisite(PlanEntry entry,NativePlanProgress p,uint pressId) =>
        HealerKits.Prereq(entry.ActionId) is var prereq && prereq!=0 && p.AdjustedPressId!=0 &&
        p.AdjustedPressId!=pressId && p.LastGcd.Active && p.LastGcd.ActionId==prereq && p.LastGcd.Elapsed<=1.25f;

    public static PendingMitigation? Assess(PlanEntry entry, TimelineEvent ev, MechanicType type, PlanProbe p, float due, float hitIn)
    {
        // Scheduled ownership is not proof of a status or safe projected HP. It coordinates duplicate prevention.
        if(!p.Running||p.Preview||!p.Enabled||!ConditionAllows(entry,p.ConditionTarget,p.SendTarget,p.Me,p.Ability,p.IsTank)||
            !p.Needed||p.MissingResource||p.Placed||entry.LeadSeconds<0||p.Ability==null||
            p.Me is not {IsDead:false} me||me.Level<p.Ability.Level||HealerKits.For(me.Job)?.ById(entry.ActionId) is not { } tool||
            tool.Duration<=entry.LeadSeconds||hitIn<=0)return null;
        var buster=type.IsBuster();
        var shared=type==MechanicType.SharedTankBuster;
        if((!buster&&!type.IsPartyHit())||!(tool.Use==HealerUse.Party||buster&&tool.Use==HealerUse.Tank))return null;
        var resolved=p.SendTarget!=0?p.SendTarget:p.Placement.ObjectId;
        if(p.Placement.Unresolved)return null;
        var pressId=HealerKits.PressId(entry.ActionId);
        var prereq=HealerKits.Prereq(entry.ActionId);
        var native=p.NativeAction(pressId,resolved);
        var adjustedIntent=prereq!=0&&native.AdjustedId==pressId?entry.ActionId:native.AdjustedId;
        var actualCast=MatchingCast(entry,p.Progress,adjustedIntent);
        var progress=actualCast||FreshPrerequisite(entry,p.Progress,pressId);
        var phase=progress?IntentPhase.InFlight:p.Done?IntentPhase.Fulfilled:IntentPhase.Scheduled;
        var room=LateRoom(native.GcdRoom,due,p.Progress);
        if(!PendingMitigation.Owns(phase,due,hitIn,room))return null;
        if(phase==IntentPhase.Scheduled&&p.State?.Interrupted==true)return null;
        var readyIn=native.OnCooldown?Math.Max(0,native.Remaining):0;
        var setup=prereq!=0&&native.AdjustedId==pressId?Math.Max(0,native.PrereqSeconds):0;
        var arrivalLead=Math.Max(0,native.CastSeconds)+setup;
        if(phase==IntentPhase.Scheduled)
        {
            // A transient native status refusal (including at due-now) is not a known hard invalidity.
            // Actual cooldown plus remaining cast/setup must plausibly arrive inside the hit window.
            var justAccepted=p.Progress.AcceptedAt is { } accepted&&p.ObservationAt!=default&&
                (p.ObservationAt-accepted).TotalSeconds is >=0 and <=1;
            if(justAccepted)readyIn=0;
            if(!actualCast&&p.Progress.PlayerCastAction!=0)readyIn=Math.Max(readyIn,p.Progress.PlayerCastRemaining);
            if(readyIn>Math.Max(0,due+PendingMitigation.GraceSeconds+room)+.05||
                Math.Max(readyIn,Math.Max(0,due))+arrivalLead>=hitIn)return null;
        }
        if(phase==IntentPhase.InFlight&&
            (p.Progress.PlayerCastRemaining>0?p.Progress.PlayerCastRemaining:arrivalLead)>=hitIn)return null;
        var recipients=new List<ProjectionActor>();
        if(shared)
        {
            // Both tanks take it, as the January 1 plan flag had it: one planned tool answers the whole hit.
            recipients.AddRange(Tanks(me,p.Party,p.Actor,p.IsTank));
            if(recipients.Count==0||tool.Use==HealerUse.Tank&&recipients.All(t=>t.Id!=resolved))return null;
        }
        else if(buster)
        {
            var check=p.ConditionTarget??p.HitTarget();
            if(check.Source==TargetSource.Unknown||check.TargetObjectId==0||p.Actor(check.TargetObjectId) is not{Hp:>0} tank||!p.IsTank(tank.Id))return null;
            if(tool.Use==HealerUse.Tank&&resolved!=tank.Id)return null;
            recipients.Add(tank);
        }
        else
        {
            recipients.Add(me);
            foreach(var member in p.Party())
            {
                if(member.Entity==me.Entity||member.Hp==0)continue;
                if(p.Actor(member.ObjectId) is { } actor)recipients.Add(actor);
            }
        }
        // A completed cast/charge is evidence for its actual explicit recipient, not the next
        // tank after a swap. A native cast target outranks the accepted explicit main-action target.
        var targeted=buster&&tool.Use==HealerUse.Tank;
        var actualTarget=actualCast&&p.Progress.PlayerCastTarget!=0?p.Progress.PlayerCastTarget:
            p.State?.ObservedCastTarget is >0 and var seenTarget?seenTarget:
            p.State is {AcceptedTargetAmbiguous:false,AcceptedMainAction:var action,AcceptedTarget:>0} st&&action==entry.ActionId?st.AcceptedTarget:0;
        var exactTarget=!targeted||recipients.Any(t=>t.Id==actualTarget);
        // Eukrasia has no recipient of its own: until the shield itself is cast, the plan's target stands.
        if(targeted&&!exactTarget&&(actualCast||phase!=IntentPhase.Fulfilled&&actualTarget!=0))return null;

        if(tool.Use==HealerUse.Party)
        {
            var centre=p.Placement.Location??(resolved!=0?p.Actor(resolved)?.Position:me.Position);
            if(p.Ability.IsGround&&(p.Placement.Location==null||centre==null||
                (native.Range>0&&Vector3.Distance(me.Position,centre.Value)>native.Range)))return null;
            // A meaningful direct native radius can identify an uncovered outlier. Zero/missing/placement-only
            // radius is not a veto on scheduled party intent (and never confirms an effect).
            // People still move before the press, so only a finished press is measured.
            if(phase==IntentPhase.Fulfilled&&!shared&&centre!=null&&native.EffectRange is >1 and var radius)
                recipients.RemoveAll(m=>Vector3.Distance(m.Position,centre.Value)>radius);
        }

        if(phase==IntentPhase.Fulfilled&&PlanCoverage.KnownProtection(entry.ActionId))
        {
            var state=p.State;
            var justDone=state!=null&&p.ObservationAt!=default&&(p.ObservationAt-state.DoneAt).TotalSeconds is >=0 and <=1;
            var covered=recipients.ToList();
            covered.RemoveAll(m=>
            {
                var effects=(p.Statuses?.Invoke(m.Id)??Array.Empty<ProjectionStatus>()).Where(s=>
                    s.Source==me.Entity&&PlanCoverage.MatchesEffect(entry.ActionId,s.Name)).ToList();
                if(effects.Count>0)
                {
                    state?.SeenEffect.Add(m.Id);
                    return !effects.Any(s=>s.Left>hitIn);
                }
                return state?.SeenEffect.Contains(m.Id)==true||!justDone||!exactTarget;
            });
            if(!shared||covered.Count==0)recipients=covered; // shared: one covered tank answers the hit
        }
        if(phase==IntentPhase.Fulfilled&&targeted&&!PlanCoverage.KnownProtection(entry.ActionId)&&!exactTarget)return null;
        var costsGcd=p.Ability.IsGcd||HealerKits.AlsoRollsGcd(entry.ActionId);
        var auto=p.AutoUse&&entry.AutoUse&&(!costsGcd||entry.AllowGcdAutoUse||p.PilotLive());
        return PendingMitigation.Create(ev.Key,entry.ActionId,due,hitIn,auto,buster&&!shared,recipients.Select(c=>c.Id.ToString("X")).ToArray(),true,readyIn,phase,arrivalLead,room);
    }

    private static bool CoordinatedPrevention(PlanEntry entry,MechanicType type) =>
        entry.LeadSeconds>=0&&(type.IsBuster()||type.IsPartyHit())&&
        HealerKits.Jobs.Any(j=>HealerKits.For(j)?.ById(entry.ActionId) is { } tool&&
            (tool.Use==HealerUse.Party||type.IsBuster()&&tool.Use==HealerUse.Tank));

    private static bool Progressing(PlanEntry entry,NativePlanProgress progress)=>
        MatchingCast(entry,progress,entry.ActionId)||FreshPrerequisite(entry,progress,HealerKits.PressId(entry.ActionId));

    public static bool AutoPressWindow(PlanEntry entry,TimelineEvent ev,float now,float pressAt,MechanicType type,PlanPressState state,NativePlanProgress progress,PressTiming timing=default)
    {
        if(now<pressAt||now>ev.Time+entry.OpenAfterHit())return false;
        if(!CoordinatedPrevention(entry,type))return true; // old tank/DPS/after-hit actions retain their own windows
        if(state.Interrupted||MatchingCast(entry,progress,entry.ActionId))return false;
        var pressId=HealerKits.PressId(entry.ActionId);
        if(FreshPrerequisite(entry,progress,pressId))return true;
        // Same deadline as Assess, so Combat Pilot never answers a hit this would still press for.
        var prereqUp=progress.AdjustedPressId!=0&&progress.AdjustedPressId!=pressId;
        var wait=Math.Max(timing.Ready,progress.PlayerCastAction!=0?progress.PlayerCastRemaining:0);
        var arrival=timing.Cast+(prereqUp?0:timing.Prereq)+Math.Max(0,wait);
        return !PendingMitigation.Overdue(pressAt-now,LateRoom(timing.GcdRoom,pressAt-now,progress))&&now+arrival<ev.Time;
    }

    public static IEnumerable<(uint ActionId,float In)> StillToPress(float horizon, bool running, bool preview, bool enabled,
        IEnumerable<PlanEntry>? plan, float now, Func<string,TimelineEvent?> findEvent, Func<Guid,bool> doneOrPlaced,
        Func<Guid,bool> skipped, Func<uint,AbilityStatus> native, Func<PlanEntry,float> pressBefore,
        Func<TimelineEvent,MechanicType>? type=null,Func<PlanEntry,NativePlanProgress>? progress=null,Func<Guid,bool>? interrupted=null,Func<PlanEntry,float>? gcdRoom=null)
    {
        if (!running || preview || !enabled || plan == null) yield break;
        foreach (var entry in plan)
        {
            if (findEvent(entry.EventKey) is not { } ev || ev.Time + entry.OpenAfterHit() < now) continue;
            if (doneOrPlaced(entry.Id) || skipped(entry.Id)) continue;
            if (entry.ActionId == 7393 && native(entry.ActionId) is {OnCooldown:true} cd && cd.Remaining > ev.Time-now) continue;
            var signed=ev.Time-pressBefore(entry)-now;
            if(type!=null&&CoordinatedPrevention(entry,type(ev))&&
                ((interrupted?.Invoke(entry.Id)??false)||
                    PendingMitigation.Overdue(signed,LateRoom(gcdRoom?.Invoke(entry)??0,signed,progress?.Invoke(entry)??default))&&
                    !(progress!=null&&Progressing(entry,progress(entry)))))continue;
            var due=Math.Max(0,signed);
            if(due<=horizon)yield return (entry.ActionId,due);
        }
    }

    public static PendingMitigation[] Fresh(IEnumerable<(PlanEntry Entry, TimelineEvent Event, PendingMitigation Pending)> observations,
        TimelineEvent ev, bool running, bool preview, bool enabled, double assessmentAge, IEnumerable<PlanEntry>? plan, Func<Guid, bool> done, float now, Func<PlanEntry,float> pressBefore)
    {
        if (!running || preview || !enabled || assessmentAge > 0.3 || plan == null) return Array.Empty<PendingMitigation>();
        return observations.Where(p=>p.Event.Key==ev.Key&&plan.Any(e=>e.Id==p.Entry.Id)&&
                (!done(p.Entry.Id)||p.Pending.Phase is IntentPhase.Fulfilled or IntentPhase.InFlight))
            .Select(p=>p.Pending with{DueIn=ev.Time-pressBefore(p.Entry)-now})
            .Where(p=>PendingMitigation.Owns(p.Phase,p.DueIn,ev.Time-now,p.Room)).ToArray();
    }

    public static (string Actor, uint Action) MatchCast(TimelineEvent ev, float hitIn, string[] targets, IEnumerable<CastObservation> casts,
        IEnumerable<TimelineEvent> upcoming, float now, Func<TimelineEvent, MechanicType> tag)
    {
        if (ev.IdPattern == null || targets.Length != 1) return ("", 0);
        var matches = casts.Where(n => n.Casting && n.Recipient.ToString("X") == targets[0] &&
            ev.IdPattern.IsMatch(n.Action.ToString("X")) && Math.Abs(Math.Max(0,n.Remaining) - hitIn) <= 1).ToList();
        if (matches.Count != 1) return ("", 0);
        var cast = matches[0];
        var possible = upcoming.Where(e => !e.Hidden && e.IdPattern != null && e.IdPattern.IsMatch(cast.Action.ToString("X")) &&
            tag(e) == MechanicType.TankBuster && Math.Abs(e.Time - now - Math.Max(0,cast.Remaining)) <= 1).Take(40).ToList();
        return possible.Count == 1 && possible[0].Key == ev.Key ? (cast.Actor.ToString("X"), cast.Action) : ("", 0);
    }

    public static float[] EncodeV1(IEnumerable<ProjectionHitRow> rows,Func<TimelineEvent,PendingMitigation[]>? intent=null) =>
        rows.SelectMany(h=>new[]{h.In,h.Kind,h.Raw,h.Targets,h.Effects.Count>0||(intent?.Invoke(h.Event).Any(p=>p.Eligible&&PendingMitigation.Owns(p.Phase,p.DueIn,h.In,p.Room))??false)?1f:0f}).ToArray();
    public static string[] EncodeV2(IEnumerable<ProjectionHitRow> rows) => rows.SelectMany(h=>new[]{
        h.In.ToString("R",System.Globalization.CultureInfo.InvariantCulture),h.Kind.ToString(System.Globalization.CultureInfo.InvariantCulture),
        h.Raw.ToString("R",System.Globalization.CultureInfo.InvariantCulture),h.Targets.ToString("R",System.Globalization.CultureInfo.InvariantCulture),
        JsonSerializer.Serialize(h.Effects)}).ToArray();

    public static string Encode(TimelineEvent ev, MechanicType type, float hitIn, int kind, float raw, float samples,
        Dictionary<string,string> effects, PendingMitigation[] pending, Func<string[], (string Actor,uint Action)> match)
    {
        var targets = type == MechanicType.TankBuster ? effects.Keys.Concat(pending.SelectMany(p=>p.Recipients)).Distinct().ToArray() : Array.Empty<string>();
        if (targets.Length != 1) targets = Array.Empty<string>();
        var (actor, action) = match(targets);
        return JsonSerializer.Serialize(new TimelineHitV3(ev.Key, hitIn, kind, raw, samples, effects, pending, targets, actor, action));
    }
}
