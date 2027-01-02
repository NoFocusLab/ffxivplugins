using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using CombatPilot.Engine.Healing;
using CombatPilot.Jobs;
using MitPlanner;
using Shared;

namespace CombatPilot.Sim;

public static class PairedCandidateCases
{
    private sealed record Result(HealDecision? Direct,HealSlot? Slot,int Pending,float[] V1,string Fingerprint,string Summary)
    {
        public bool Wait => Direct==null&&Slot==null;
        public string? Action=>Slot?.Do.Action;
        public string? Target=>Slot?.Do.Target?.Key;
    }
    private static Result Probe(PairedCase c,int version=3,float[]? importedLegacy=null)
    {
        var catalog=PairedNativeFixture.Catalog(c);var tool=HealerKits.For(c.Job)!.ById(c.PlannedTool)!;
        var tl=PairedNativeFixture.Timeline(c);var ev=tl.Events[0];var fight=PairedNativeFixture.Fight(c);var weights=PairedNativeFixture.Weights(c,tl);
        var tag=new Func<TimelineEvent,MechanicType>(e=>fight.DefaultTags.GetValueOrDefault(e.Label));
        var now=ev.Time-c.HitIn;var due=ev.Time-PairedNativeFixture.PressBefore(c,PairedNativeFixture.Entry(c,ev,catalog),catalog)-now;
        var entry=HealerKits.Template(catalog,ev,c.Lead,tool.Use==HealerUse.Tank&&c.Buster,tag(ev));entry.AutoUse=c.Auto;
        var nativeEntry=PairedNativeFixture.Entry(c,ev,catalog);
        if(entry.EventKey!=nativeEntry.EventKey||entry.ActionId!=nativeEntry.ActionId||entry.LeadSeconds!=nativeEntry.LeadSeconds||
            entry.Condition!=nativeEntry.Condition||entry.Placement!=nativeEntry.Placement||entry.AutoUse!=nativeEntry.AutoUse)
            throw new InvalidOperationException("Production plan template differs from paired snapshot");
        var plan=c.HasPlan?new List<PlanEntry>{entry}:new List<PlanEntry>();
        var job=PairedNativeFixture.Abbr(c);var binding=Data.Bind(Data.Job(job),PairedNativeFixture.Level,out _);var kit=binding.Def.Heals!;
        var rows=Data.Actions(job); ActionData? Row(uint id)=>rows.Values.FirstOrDefault(r=>r.Id==id);
        uint Adjusted(uint id)=>PairedNativeFixture.Adjusted(rows,id);
        uint? Id(string n)=>binding.ByName.TryGetValue(n,out var a)?a.Id:null;
        uint ReadyId(string n)=>rows.TryGetValue(n,out var row)?Adjusted(row.Id):n==catalog.Name?catalog.ActionId:Id(n) is { } a?Adjusted(a):0;
        var ready=c.ReadyNames.Select(ReadyId).ToHashSet();
        var party=PairedNativeFixture.Actors(c).Select(a=>new ProjectionActor(a.Id,(uint)a.Id,a.Job,(uint)a.Hp,a.Hp<=0,a.Position,a.JobName)).ToList();
        ProjectionActor? Actor(ulong id)=>party.Where(a=>a.Id==id).Select(a=>(ProjectionActor?)a).FirstOrDefault();
        bool IsTank(ulong id)=>Actor(id) is {Job:19 or 21 or 32 or 37};
        TargetCheck Target()=>new(false,TargetSource.HeadMarker,PairedNativeFixture.Tank);
        IEnumerable<ProjectionParty> Party()=>party.Select(a=>new ProjectionParty(a.Entity,a.Hp,a.Id));
        var me=party[0];var t=entry.Condition!=TargetCondition.Always||entry.Placement==EntryPlacement.OnTank?Target():(TargetCheck?)null;
        var placement=PlacementProjection.Resolve(entry,catalog,me,()=>Actor(PairedNativeFixture.Tank),()=>null,()=>System.Numerics.Vector3.Zero,()=>"paired");
        var probe=new PlanProbe(true,false,c.Enabled,true,()=>true,false,false,false,false,entry.LeadSeconds>=0,t,0,placement,catalog,me,
            Target,Actor,Party,(press,resolved)=>new(Adjusted(press),ready.Contains(Adjusted(c.PlannedTool)),true,false,0,
                catalog.CastSeconds,c.NativeRadius,Row(c.PlannedTool)?.Range??30,GcdRoom:PairedNativeFixture.GcdRoom(entry,catalog)),IsTank);
        var pending=new List<(PlanEntry Entry,TimelineEvent Event,PendingMitigation Pending)>();
        if(plan.Count>0&&PendingMitigation.AssessWindow(due,c.HitIn,10,entry.OpenAfterHit())&&
            PlanProjection.Assess(entry,ev,tag(ev),probe,due,c.HitIn) is { } p)pending.Add((entry,ev,p));
        PendingMitigation[] Fresh(TimelineEvent e)=>PlanProjection.Fresh(pending,e,true,false,c.Enabled,0,plan,_=>false,now,
            e=>PairedNativeFixture.PressBefore(c,e,catalog));
        var casts=c.CastAction==0?Array.Empty<CastObservation>():new[]{new CastObservation(PairedNativeFixture.Enemy,c.CastAction,c.CastTarget,c.HitIn+c.CastOffset,true)};
        var hitRows=PlanProjection.Rows(tl.Events,fight,now,tag,e=>weights.For(fight.TerritoryId,tl,e),
            (e,m)=>weights.Near(fight.TerritoryId,e,m),(e,m)=>PlanProjection.Confirmed(e,m,now,c.Enabled,true,false,plan,me,_=>false,Target,Actor,Party,IsTank,_=>Array.Empty<ProjectionStatus>())).ToList();
        var newV1=PlanProjection.EncodeV1(hitRows,Fresh);
        var wire3=hitRows.Select(h=>PlanProjection.Encode(h.Event,h.Type,h.In,h.Kind,h.Raw,h.Targets,h.Effects,Fresh(h.Event),
            targets=>PlanProjection.MatchCast(h.Event,h.In,targets,casts,tl.Events,now,tag))).ToArray();
        var incoming=version switch{1=>TimelineHitWire.Legacy(importedLegacy??newV1),2=>TimelineHitWire.Versioned(PlanProjection.EncodeV2(hitRows)),_=>TimelineHitWire.Version3(wire3)};
        var s=PairedNativeFixture.State(c);s.Incoming=incoming;
        double Cast(string n)=>Id(n) is { } id?Row(Adjusted(Adjusted(id)))?.Cast??0:0;
        s.PreventionLead=(n,via,gcd)=>HealArbiter.PreventionLead(c.GcdLeft,via,gcd,Cast(n));
        s.HealHp=n=>Id(n) is { } id?(Row(Adjusted(id))?.CurePotency??0)*34:0;
        s.ReadyIn=n=>Id(n) is { } id&&ready.Contains(Adjusted(id))?0:999;
        var gcdIds=binding.Actions.Where(a=>a.IsGcd).Select(a=>Adjusted(a.Id)).ToHashSet();
        s.Ready=LiveHealReadiness.Bind(binding,kit,s,PairedNativeFixture.Level,id=>Row(id)?.Level??PairedNativeFixture.Level,
            Adjusted,a=>Adjusted(Adjusted(a.PressId)),(id,who)=>who is{Dead:true}||who?.Distance>30?null:who?.ObjectId??PairedNativeFixture.Self,
            _=>0,(id,target,recast)=>!ready.Contains(id)?1u:recast&&gcdIds.Contains(id)&&c.GcdLeft>.05?582u:0u);
        var status=new AbilityStatus(0,1,1,false,true);
        var still=PlanProjection.StillToPress(185,true,false,c.Enabled,plan,now,tl.Find,_=>false,_=>false,_=>status,
            e=>PairedNativeFixture.PressBefore(c,e,catalog),tag,gcdRoom:e=>PairedNativeFixture.GcdRoom(e,catalog)).Select(p=>new PlannedUse(p.ActionId,p.In)).ToList();
        if(still.Count>0)HealPlanReservation.Apply(s,n=>HealPlanReservation.HeldFor(n,kit,still,Id,s.Gauge,Adjusted,
            id=>new NativeHealRecast(Row(id)?.RecastFor(PairedNativeFixture.Level)??catalog.RecastSeconds,
                Math.Max(1,Row(id)?.ChargesFor(PairedNativeFixture.Level)??Row(id)?.MaxCharges??1),ready.Contains(id)?1:0,false,0)));
        var watch=new HitWatch();var tanks=s.Members.Where(m=>m.Role==HealRole.Tank&&!m.Dead).ToList();
        foreach(var m in tanks)
        {
            var own=m.Statuses.Keys.Where(HealGuard.TankMits.Contains).ToList();
            watch.Mitigation(m.Key,own,own.Count>0||(kit.Guard?.Covered.Split('|').Any(m.Has)??false),now);
        }
        foreach(var x in casts)watch.Casting(x.Actor,x.Action,x.Recipient.ToString("X"),x.Remaining,now,"paired",true);
        watch.Tick(now,s.Members.Where(m=>!m.Dead).ToDictionary(m=>m.Key,m=>m.Frac),live:true);
        watch.Merge(s,now,tanks.Select(m=>m.Key).ToList(),s.Members.Select(m=>m.Key).ToList());
        var d=HealPlanner.Decide(s,kit,!c.Buster);
        var slot=HealArbiter.Choose(s,kit,!c.Buster,c.GcdLeft,0,2,Cast);
        string Show(HealDecision? a)=>a==null?"WAIT":a.Action+(a.Via!=null?" via "+a.Via:"")+"@"+(a.Target?.Key??"party");
        var n=s.Incoming.FirstOrDefault(x=>!x.FromCast);
        return new(d,slot,n?.Pending.Count??0,newV1,PairedNativeFixture.Fingerprint(c),
            $"fixture={PairedNativeFixture.Fingerprint(c)} native-ready=[{string.Join(",",ready.OrderBy(x=>x))}] due={due:0.00} hit={c.HitIn:0.00} raw={n?.Weight:0.00} measured={n?.WeightFromTable} target={c.CastTarget:X} cast={c.CastAction:X}/{c.HitIn+c.CastOffset:0.00} pending={n?.Pending.Count??0} legacyFlag={n?.Planned} direct={Show(d)} arbiter={Show(slot?.Do)}");
    }
    public static int Run(string[] args,TextWriter? outputWriter=null)
    {
        var writer=outputWriter??Console.Out;
        var old=args.Length>0&&File.Exists(args[0])?JsonSerializer.Deserialize<Dictionary<string,float[]>>(File.ReadAllText(args[0])):null;
        var output=new Dictionary<string,float[]>();int fails=0,total=0;
        bool Expected(PairedCase c,Result r)
        {
            var fallback=PairedNativeFixture.Abbr(c) switch{"WHM"=>"Medica II","SCH"=>"Succor","AST"=>"Aspected Helios",_=>"Eukrasian Prognosis"};
            if(!c.Buster)
            {
                if(!c.HasPlan)return r.Action==fallback;
                if(c.OutlierHp<1)return r.Target==PairedNativeFixture.Outlier.ToString("X");
                return r.Wait;
            }
            if(c.ExistingShield)return c.TankHp>=.70?r.Wait:r.Action=="Aquaveil";
            if(!c.HasPlan||!c.Enabled)return r.Action=="Divine Benison"||r.Action=="Aquaveil";
            if(c.CastTarget!=PairedNativeFixture.Tank)return r.Target==c.CastTarget.ToString("X")&&r.Action!=null;
            if(c.Adjacent)return r.Action!=null;
            if(!c.Measured)
            {
                var e=Data.Job("WHM").Heals!.Rules.Emergency;
                if(c.TankHp<e)return r.Action=="Tetragrammaton"&&r.Target==PairedNativeFixture.Tank.ToString("X");
                // A genuine HP restore is allowed; do not call a redundant second pre-hit shield.
                return r.Wait||r.Action=="Tetragrammaton";
            }
            return r.Wait;
        }
        void Check(string name,bool ok,Result r){total++;if(!ok)fails++;writer.WriteLine($"{(ok?"PASS":"FAIL")} {name} | {r.Summary}");}
        foreach(var c in PairedNativeFixture.Cases())
        {
            var r=Probe(c);output[c.Id]=r.V1;
            Check("PAIRED "+c.Id,Expected(c,r),r);
            var healthyEligible=c.HasPlan&&c.Enabled&&c.Measured&&c.TankHp==1&&c.OutlierHp==1&&!c.Adjacent&&c.CastTarget==PairedNativeFixture.Tank&&
                (!c.Buster||c.Id=="WHM-buster-exact"||c.Id=="WHM-buster-manual")&&c.OutlierDistance<=4;
            if(healthyEligible)
            {
                Check("new V1 provider retains eligible old plan bit "+c.Id,r.V1.Length>=5&&r.V1[4]>0,r);
                if(old!=null && old.TryGetValue(c.Id,out var oldWire))
                {
                    var legacy=Probe(c,1,oldWire);
                    Check("genuinely old V1 provider -> new consumer "+c.Id,oldWire.Length>=5&&oldWire[4]>0&&legacy.Wait,legacy);
                }
                var v2=Probe(c,2);
                Check("V2-only timing has no fabricated pending claim "+c.Id,v2.Pending==0&&!v2.Wait,v2);
            }
        }
        if(args.Length>1)File.WriteAllText(args[1],JsonSerializer.Serialize(output));
        writer.WriteLine($"Paired candidate: {total-fails}/{total} pass, {fails} fail, old V1 file={(old!=null?"present":"absent")}");
        return fails==0?0:1;
    }
}
