using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using CombatPilot.Engine.Healing;
using CombatPilot.Jobs;
using MitPlanner;
using Newtonsoft.Json.Linq;
using Shared;

namespace CombatPilot.Sim;

// Deterministic native observations, actual shared production stages. No hand-authored pending/IPC rows.
public static class HealingIntegrationCases
{
    private static readonly uint[] Jobs = HealerKits.Jobs;
    private static readonly string[] Abbr = { "WHM", "SCH", "AST", "SGE" };
    private static readonly uint[] ScheduledRaid = {16536,188,3613,24298};
    private static readonly string[] FallbackRaid = {"Medica II","Succor","Aspected Helios","Eukrasian Prognosis"};
    private static readonly uint[] FallbackTankId={25861,25867,16556,24305};
    private static readonly string[] FallbackTank={"Aquaveil","Protraction","Celestial Intersection","Haima"};
    private static readonly JObject Catalog = JObject.Parse(File.ReadAllText(Path.Combine(Data.Root(),"MitPlanner.Check","mit_actions.json")));

    private sealed class Scenario
    {
        public readonly uint Job;
        public readonly string Abbr;
        public readonly JobBinding Binding;
        public readonly HealKitDef Kit;
        public readonly Dictionary<string,ActionData> DataRows;
        public readonly Timeline Timeline;
        public readonly FightDefinition Fight;
        public readonly TimelineEvent Event;
        public readonly CatalogEntry Ability;
        public readonly PlanEntry Entry;
        public readonly HealerTool Tool;
        public readonly List<ProjectionActor> Actors = new();
        public readonly Dictionary<ulong,List<ProjectionStatus>> Statuses = new();
        public readonly List<CastObservation> Casts = new();
        public readonly HashSet<uint> Ready = new();
        public readonly PlanPressState PressState = new();
        public bool Enabled=true, Running=true, Preview=false, Moving=false, NativeCastable=true, PrereqCastable=true;
        public bool Manual=false, ResourceMissing=false, PlanRemoved=false, ResolvedTank=true;
        public bool NativeCooldown=false;
        public float Remaining=0, HitIn=4.5f, Raw=.8f, HeadsUp=10;
        public float? Radius=null;
        public double GcdLeft=0;
        public float Samples=8;
        public ulong Target=0x1003, PlacementTank=0x1003;
        public TargetSource TargetSource=TargetSource.HeadMarker;
        public bool Adjacent=false, ShowOnGcd=true;
        public string? KnownShield=null;
        public double ShieldRemaining=10;
        public int Version=3;
        public bool GcdAcceptedNotObserved=false, Completed=false;
        public double AcceptedAgo=0;
        public bool UseObservedSnapshotRadius=false;
        public uint NativeObservedAction=0, PlayerCastAction=0, AdjustedSequencePress=0;
        public float NativeObservedElapsed=.5f, PlayerCastRemaining=0;
        public ulong PlayerCastTarget=0;
        public float LateStart=0;
        public ulong? NativeAcceptedTarget=null;
        public uint PriorPlayerCastAction=0;
        public ulong PriorPlayerCastTarget=0;
        public int? InitialCharges=null, CurrentCharges=null, NativeMaxCharges=null;
        public float ActorDistance=4;
        public float OutlierDistance=4;
        public int Outliers=1;
        public MechanicType? TagOverride=null;
        public double LearnedCast=0; // share of max HP this cast took the last time it landed
        public Action<HealState>? Tweak=null;

        public Scenario(uint job,uint tool,bool buster,float lead=3,float hitIn=4.5f,bool timelineHasId=true)
        {
            Job=job; Abbr=HealerKits.For(job)!.Abbr; Tool=HealerKits.For(job)!.ById(tool)!;
            DataRows=Data.Actions(Abbr); Binding=Data.Bind(Data.Job(Abbr),100,out _); Kit=Binding.Def.Heals!;
            var c=Catalog[Abbr]!.Children().Single(r=>r.Value<uint>("id")==tool);
            Ability=new CatalogEntry(tool,c.Value<string>("name")!,0,c.Value<int>("level"),c.Value<float>("recast"),
                c.Value<bool>("canTargetParty"),c.Value<bool>("gcd"),c.Value<float>("cast"),c.Value<bool>("ground"));
            var text=buster ? "100 \"Buster\" Ability { id: \"A123\" }\n100.8 \"Adjacent\" Ability { id: \"A123\" }" : "100 \"Raid\" Ability { id: \"A124\" }";
            if(buster&&!timelineHasId) text="100 \"Buster\"\n100.8 \"Adjacent\" Ability { id: \"A123\" }";
            Timeline=Timeline.Parse("integration fixture", text); Event=Timeline.Events[0];
            Fight=new FightDefinition(999999,"Fixture","DT Raid","test",new()
            {
                [Event.Label]=buster ? MechanicType.TankBuster:MechanicType.Raidwide,
                ["Adjacent"]=MechanicType.TankBuster,
            });
            Entry=HealerKits.Template(Ability,Event,lead,buster && Tool.Use is (HealerUse.Tank or HealerUse.TankHeal),Tag(Event));
            HitIn=hitIn;
            Actors.Add(new(0x1000,0x1000,job,80000,false,Vector3.Zero,"healer"));
            for(var i=1;i<8;i++) Actors.Add(new((ulong)(0x1000+i),(uint)(0x1000+i),i==3?19u:i==4?21u:30u,80000,false,new Vector3(2,0,2),"member"));
        }
        public MechanicType Tag(TimelineEvent ev)=>ev==Event&&TagOverride is { } tag?tag:Fight.DefaultTags.GetValueOrDefault(ev.Label,MechanicType.Other);
        private ActionData? Row(uint id)=>DataRows.Values.FirstOrDefault(a=>a.Id==id);
        private uint Adjusted(uint id)
        {
            if(AdjustedSequencePress!=0 && id==HealerKits.PressId(Entry.ActionId)) return AdjustedSequencePress;
            foreach(var (from,to) in new[]{("Medica II","Medica III"),("Succor","Concitation"),("Aspected Helios","Helios Conjunction"),
                ("Eukrasian Prognosis","Eukrasian Prognosis II"),("Physis","Physis II")})
                if(DataRows.TryGetValue(from,out var old)&&old.Id==id&&DataRows.TryGetValue(to,out var up)&&up.Level<=100) return up.Id;
            return id;
        }
        private double Cast(string n)=>Binding.ByName.TryGetValue(n,out var a) ? Row(Adjusted(a.Id))?.Cast ?? 0:0;
        private uint? Id(string n)=>Binding.ByName.TryGetValue(n,out var a) ? a.Id:null;
        public void ReadyNames(params string[] names)
        {
            foreach(var n in names) if(Id(n) is { } id) Ready.Add(Adjusted(id)); else throw new InvalidOperationException("Missing shipped fallback "+Abbr+" "+n);
        }
        public void Hp(ulong id,double fraction)
        {
            var i=Actors.FindIndex(a=>a.Id==id); Actors[i]=Actors[i] with {Hp=(uint)(80000*fraction),IsDead=fraction==0};
        }
        private ProjectionActor? Actor(ulong id)=>Actors.Where(a=>a.Id==id).Select(a=>(ProjectionActor?)a).FirstOrDefault();
        private bool Tank(ulong id)=>Actor(id) is { Job:19 or 21 or 32 or 37 };
        private TargetCheck TargetFacts()=>new(Target==Actors[0].Id,TargetSource,ResolvedTank?Target:0);
        private IEnumerable<ProjectionParty> Party()=>Actors.Select(a=>new ProjectionParty(a.Entity,a.Hp,a.Id));
        private IEnumerable<ProjectionStatus> Status(ulong id)=>Statuses.GetValueOrDefault(id)??new();
        public bool CostsGcd=>Ability.IsGcd || HealerKits.AlsoRollsGcd(Entry.ActionId);
        private float Gcd=>HealerKits.AlsoRollsGcd(Entry.ActionId)?2.5f:(float)(Row(Entry.ActionId)?.Recast??Ability.RecastSeconds);
        public PressTiming Timing()
        {
            var prereq=HealerKits.Prereq(Entry.ActionId);
            return new(HealerKits.GcdRoom(Entry.LeadSeconds,CostsGcd,Gcd),(float)(Row(Adjusted(Entry.ActionId))?.Cast ?? Ability.CastSeconds),
                prereq==HealerKits.Eukrasia?1f:prereq!=0?(float)(Row(prereq)?.Recast??2.5):0);
        }
        public float PressBefore(PlanEntry e)
        {
            var t=Timing();
            return HealerKits.PressBefore(e.ActionId,e.LeadSeconds,t.Cast,t.Prereq,CostsGcd,Gcd);
        }
        private ProjectionAction Native(uint pressId,ulong recipient)
        {
            var row=Row(Adjusted(pressId));
            // The positive geometry fixture deliberately supplies a native response radius for an all-in-range
            // 8-player party. Separate snapshot probe passes the shipped sheet's actual zero or missing values.
            float? radius=UseObservedSnapshotRadius ? (float?)row?.EffectRange : Radius??20;
            return new(Adjusted(pressId),NativeCastable,PrereqCastable,NativeCooldown,Remaining,
                (float)(Row(Entry.ActionId)?.Cast??Ability.CastSeconds),radius,row?.Range??30,
                HealerKits.Prereq(Entry.ActionId)==HealerKits.Eukrasia?1f:0,Timing().GcdRoom);
        }

        public (HealDecision? Decision, HealDecision? Slot, int Pending, int Confirmed, double Due, string? ActorKey, bool PressDone,bool AutoWindow,bool Reserved,HealSlot? Arbitration, string Output) Evaluate()
        {
            for(var i=0;i<Outliers;i++)Actors[7-i]=Actors[7-i] with {Position=new Vector3(OutlierDistance,0,i)};
            Entry.AutoUse=!Manual;
            var now=Event.Time-HitIn;
            var clock=new DateTime(2027,1,1).AddSeconds(now);
            var due=Event.Time-PressBefore(Entry)-now;
            var atStart=NativeCooldown&&!Completed;
            var max=NativeMaxCharges??1;
            if(PendingMitigation.DisplayWindow(due,HeadsUp))
                PlanProjection.StartObservation(PressState,new AbilityStatus(atStart?Remaining:0,InitialCharges??(atStart?0:1),max,atStart,!atStart),clock.AddSeconds(-5));
            if(GcdAcceptedNotObserved||NativeAcceptedTarget.HasValue)
                PlanProjection.RecordAccepted(PressState,true,Ability.IsGcd,clock.AddSeconds(-AcceptedAgo),Entry.ActionId,NativeAcceptedTarget??0);
            if(PriorPlayerCastAction!=0)
            {
                // Previous actual player cast bar sample, followed by current observed action.
                PlanProjection.CheckDone(Entry,PressState,new AbilityStatus(0,1,1,false,true),Ability.IsGcd,false,()=>clock.AddSeconds(-2),Adjusted,
                    (_,_)=>false,_=>false,new NativePlanProgress(PriorPlayerCastAction,1,Adjusted(HealerKits.PressId(Entry.ActionId)),default,PressState.MainPressedAt,false,PriorPlayerCastTarget));
            }
            if(Completed && !Ability.IsGcd) {NativeCooldown=true;Remaining=Ability.RecastSeconds;}
            var status=new AbilityStatus(Remaining,CurrentCharges??(NativeCooldown?0:1),max,NativeCooldown,!NativeCooldown);
            var observed=Completed && Ability.IsGcd?Adjusted(Entry.ActionId):NativeObservedAction;
            var gcdObservation=new NativeGcdObservation(observed!=0,observed,NativeObservedElapsed);
            if(PressState.Started) PlanProjection.CheckDone(Entry,PressState,status,Ability.IsGcd,HealerKits.MatureSeconds(Entry.ActionId)>0,()=>clock,Adjusted,
                (id,within)=>PlanProjection.GcdUsedWithin(gcdObservation,Adjusted(id),within),within=>PlanProjection.GcdStartedWithin(gcdObservation,within),
                  new NativePlanProgress(PlayerCastAction,PlayerCastRemaining,Adjusted(HealerKits.PressId(Entry.ActionId)),gcdObservation,PressState.MainPressedAt,PressState.PrereqUp,PlayerCastTarget));
            if(KnownShield!=null) Statuses[Target]=new(){new(KnownShield,(float)ShieldRemaining,Actors[0].Entity)};
            var plan=PlanRemoved?new List<PlanEntry>():new(){Entry};
            var condition=Entry.Condition!=TargetCondition.Always||Entry.Placement==EntryPlacement.OnTank?TargetFacts():(TargetCheck?)null;
            var place=PlacementProjection.Resolve(Entry,Ability,Actors[0],()=>ResolvedTank?Actor(PlacementTank):null,()=>null,()=>Vector3.Zero,()=>"fixture");
            var progress=new NativePlanProgress(PlayerCastAction,PlayerCastRemaining,Adjusted(HealerKits.PressId(Entry.ActionId)),gcdObservation,PressState.MainPressedAt,PressState.PrereqUp,PlayerCastTarget,LateStart);
            var probe=new PlanProbe(Running,Preview,Enabled,true,()=>true,Moving,PressState.Done,PressState.Placed,ResourceMissing,Entry.LeadSeconds>=0,
                condition,0,place,Ability,Actors[0],TargetFacts,Actor,Party,Native,Tank,
                progress,PressState,clock,Status);
            var hitIn=Event.Time-now;
            var pending=new List<(PlanEntry Entry,TimelineEvent Event,PendingMitigation Pending)>();
            if(Running && Enabled && plan.Contains(Entry) && PendingMitigation.AssessWindow(due,hitIn,HeadsUp,Entry.OpenAfterHit()) &&
                PlanProjection.Assess(Entry,Event,Tag(Event),probe,due,hitIn) is { } p) pending.Add((Entry,Event,p));
            bool Done(Guid id)=>id==Entry.Id && PressState.Done;
            var events=Timeline.Events.Where(e=>Adjacent||e==Event).ToList();
            // Native measured hit table fixture: real production filter/tag/weights projection.
            var rows=Running&&!Preview ? PlanProjection.Rows(events,Fight,now,Tag,e=>Samples>0?new HitInfo(Raw,Samples,Tag(e).IsBuster(),DamageKind.Unknown):null,
                (e,t)=>Raw,(e,t)=>PlanProjection.Confirmed(e,t,now,Enabled,Running,Preview,plan,Actors[0],Done,TargetFacts,Actor,Party,Tank,Status)).ToList():new();
            PendingMitigation[] Fresh(TimelineEvent e)=>PlanProjection.Fresh(pending,e,Running,Preview,Enabled,0,plan,Done,now,PressBefore);
            var encoded=rows.Select(r=>PlanProjection.Encode(r.Event,r.Type,r.In,r.Kind,r.Raw,r.Targets,r.Effects,Fresh(r.Event),
                targets=>PlanProjection.MatchCast(r.Event,r.In,targets,Casts,events,now,Tag))).ToArray();
            var incoming=Version switch
            {
                1=>TimelineHitWire.Legacy(PlanProjection.EncodeV1(rows,Fresh)),
                2=>TimelineHitWire.Versioned(PlanProjection.EncodeV2(rows)),
                _=>TimelineHitWire.Version3(encoded),
            };
            var s=new HealState {InCombat=true,InDuty=true,Mp=10000,PetOut=true,Gauge=_=>3};
            foreach(var a in Actors)
            {
                var m=new HealMember {Key=a.Id.ToString("X"),ObjectId=a.Id,Job=a.Id==Actors[0].Id?Abbr:Tank(a.Id)?"PLD":"NIN",
                    Role=a.Id==Actors[0].Id?HealRole.Healer:Tank(a.Id)?HealRole.Tank:HealRole.Dps,IsMe=a.Id==Actors[0].Id,
                    Hp=a.Hp,MaxHp=80000,Dead=a.IsDead,Distance=Vector3.Distance(a.Position,Actors[0].Position),X=a.Position.X,Z=a.Position.Z};
                foreach(var v in Status(a.Id)) m.Statuses[v.Name]=v.Left;
                s.Members.Add(m);
            }
            s.Incoming=incoming;
            s.HealHp=n=>Id(n) is { } id?(Row(id)?.CurePotency??0)*34:0;
            s.ReadyIn=n=>Id(n) is { } id && Ready.Contains(Adjusted(id))?0:999;
            s.NativeViaUp=d=>d.Via!=null&&(AdjustedSequencePress!=0||s.Me?.Has(d.Via)==true);
            s.PreventionLead=(n,via,gcd)=>HealArbiter.PreventionLead(GcdLeft,via,gcd,Cast(n));
            s.Ready=LiveHealReadiness.Bind(Binding,Kit,s,100,id=>Row(id)?.Level??100,Adjusted,a=>Adjusted(Adjusted(a.PressId)),
                (id,who)=>who is {Dead:true}?null:who?.ObjectId??Actors[0].Id,id=>0,
                (id,target,recast)=>Ready.Contains(id)?0u:1u);
            var still=PlanProjection.StillToPress(185,Running,Preview,Enabled,plan,now,
                key=>events.FirstOrDefault(e=>e.Key==key),id=>Done(id)||PressState.Placed,
                id=>condition is {Source:not TargetSource.Unknown} t && !PlanProjection.Applies(Entry,t,Tank),
                _=>status,PressBefore,Tag,_=>progress,_=>PressState.Interrupted,_=>Timing().GcdRoom).Select(p=>new PlannedUse(p.ActionId,p.In)).ToList();
            HealPlanReservation.Apply(s,n=>HealPlanReservation.HeldFor(n,Kit,still,Id,s.Gauge,Adjusted,
                id=>new NativeHealRecast(Row(id)?.Recast??0,Math.Max(1,Row(id)?.MaxCharges??1),Ready.Contains(id)?1:0,false,0)));
            var watch=new HitWatch();
            if(LearnedCast>0)foreach(var c in Casts)
            {
                // The same action landed 20 s ago on the same player: its size is known from here on.
                var key=c.Recipient.ToString("X");var at=now-20;var hp=s.Members.ToDictionary(m=>m.Key,_=>1.0);
                watch.Casting(c.Actor,c.Action,key,0,at,"observed",true);watch.Tick(at,hp,true);watch.Tick(at+.1,hp,true);
                hp[key]=1-LearnedCast;watch.Tick(at+.5,hp,true);watch.Tick(at+3,hp,true);
            }
            foreach(var c in Casts.Where(c=>c.Casting)) watch.Casting(c.Actor,c.Action,c.Recipient.ToString("X"),c.Remaining,now,"observed",true);
            watch.Tick(now,s.Members.Where(m=>!m.Dead).ToDictionary(m=>m.Key,m=>m.Frac),live:true);
            watch.Merge(s,now,s.Members.Where(m=>m.Role==HealRole.Tank&&!m.Dead).Select(m=>m.Key).ToList(),s.Members.Select(m=>m.Key).ToList());
            Tweak?.Invoke(s);
            var decision=HealPlanner.Decide(s,Kit,ShowOnGcd);
            var arbitration=HealArbiter.Choose(s,Kit,ShowOnGcd,ShowOnGcd?GcdLeft:Math.Max(2,GcdLeft),0,2,Cast);
            var selected=arbitration?.Do;
            var n=incoming.Where(h=>!h.FromCast).FirstOrDefault();
            var autoWindow=Entry.AutoUse&&!PressState.Done&&Enabled&&PlanProjection.AutoPressWindow(Entry,Event,now,Event.Time-PressBefore(Entry),Tag(Event),PressState,progress,
                Timing() with{Ready=NativeCooldown?Remaining:0});
            var reserved=still.Any(x=>x.Id==Entry.ActionId);
            string Show(HealDecision? x)=>x==null?"WAIT":x.Action+(x.Via!=null?" via "+x.Via:"")+"@"+(x.Target?.Key??"party")+(x.After>0?$" after {x.After:0.0}s":"");
            return(decision,selected,n?.Pending.Count??0,n?.ConfirmedEffects.Count??0,due,n?.CastActor,PressState.Done,autoWindow,reserved,arbitration,
                $"tool={Tool.Names[0]}#{Tool.Id} due={due:0.00} hit={hitIn:0.00} V{Version} pending={n?.Pending.Count??0} effect={n?.ConfirmedEffects.Count??0} cast={n?.CastActor}/{n?.CastAction} done={PressState.Done} autoWindow={autoWindow} reserved={reserved} observed-gcd={gcdObservation.ActionId}/{gcdObservation.Elapsed:0.00} player-cast={PlayerCastAction}/{PlayerCastRemaining:0.00}s cast-target={PlayerCastTarget:X} accepted-target={PressState.AcceptedTarget:X} observed-target={PressState.ObservedCastTarget:X} adjusted-press={Adjusted(HealerKits.PressId(Entry.ActionId))} chosen={Show(decision)} arbiter={Show(selected)} hold={arbitration?.Hold} wait={arbitration?.Wait:0.00} afterHit={arbitration?.Do.AfterHit}");
        }
    }

    /// <summary>
    /// One planned GCD from its press time to the hit, at 0.1 s a frame: auto-press retried every 0.25 s, taken by the
    /// game only in the last 0.5 s of the GCD [Estimate]. Null when it lands in time and Combat Pilot kept out of it.
    /// </summary>
    private static string? PressThrough(uint job,HealerTool tool,float lead,float phase,string raidFallback,string tankFallback)
    {
        var buster=tool.Use==HealerUse.Tank;
        Scenario At(float hitIn)
        {
            var a=new Scenario(job,tool.Id,buster,lead,hitIn){Raw=.8f,Samples=buster?1:8};
            a.ReadyNames(raidFallback,tankFallback);if(job==40)a.ReadyNames("Eukrasia","Eukrasian Diagnosis");if(job==28)a.ReadyNames("Adloquium");
            if(buster)a.Casts.Add(new(0x2000,0xA123,0x1003,hitIn,true));
            return a;
        }
        var first=At(8);var before=first.PressBefore(first.Entry);var timing=first.Timing();var prereq=timing.Prereq>0;
        float ready=phase,last=-9;float? prereqAt=null,pressAt=null;var prereqQueued=false;
        for(var i=0;i*.1f<before;i++)
        {
            var t=i*.1f;
            if(prereqQueued&&prereqAt==null&&t>=ready){prereqAt=ready;ready+=timing.Prereq;}
            if(pressAt is { } at&&t>=at)return at+timing.Cast<before?null:$"lands {at+timing.Cast-before:0.00} s after the hit";
            var a=At(before-t);a.GcdLeft=Math.Max(0,ready-t);
            if(a.Ability.IsGcd){a.NativeCooldown=ready>t;a.Remaining=(float)a.GcdLeft;}
            if(prereqAt is { } up){a.AdjustedSequencePress=tool.Id;a.NativeObservedAction=HealerKits.Prereq(tool.Id);a.NativeObservedElapsed=t-up;}
            var r=a.Evaluate();
            if(r.Slot!=null&&!r.Slot.AfterHit)return $"{r.Slot.Action} took the slot {t:0.00} s after the press time";
            if(!r.Reserved)return $"no longer reserved {t:0.00} s after the press time";
            if(!r.AutoWindow||pressAt!=null||t-last<.25f)continue;
            last=t;
            if(ready-t>.5f)continue;
            if(prereq&&!prereqQueued)prereqQueued=true;
            else if(!prereq||prereqAt!=null)pressAt=Math.Max(t,ready);
        }
        return "never pressed";
    }

    public static bool Run(TextWriter o)
    {
        int fails=0, total=0;
        void Check(string name,Scenario a,Func<(HealDecision? Decision,HealDecision? Slot,int Pending,int Confirmed,double Due,string? ActorKey,bool PressDone,bool AutoWindow,bool Reserved,HealSlot? Arbitration,string Output),bool> expected)
        {
            var r=a.Evaluate(); bool pass=expected(r); total++; if(!pass) fails++;
            o.WriteLine($"{(pass?"PASS":"FAIL")} {name} | {r.Output}");
        }
        bool Wait((HealDecision? Decision,HealDecision? Slot,int Pending,int Confirmed,double Due,string? ActorKey,bool PressDone,bool AutoWindow,bool Reserved,HealSlot? Arbitration,string Output) r)=>r.Decision==null&&r.Slot==null;
        bool Action((HealDecision? Decision,HealDecision? Slot,int Pending,int Confirmed,double Due,string? ActorKey,bool PressDone,bool AutoWindow,bool Reserved,HealSlot? Arbitration,string Output) r,string n,string? who=null)=>
            r.Slot?.Action==n&&(who==null||r.Slot.Target?.Key==who);
        Scenario Raid(int j,float raw=.8f,float at=4.5f)
        {
            var a=new Scenario(Jobs[j],ScheduledRaid[j],false,3,at){Raw=raw};
            a.ReadyNames(FallbackRaid[j]); if(j==3)a.ReadyNames("Eukrasia"); return a;
        }
        Scenario Buster(float at=4.9f,bool cast=true,bool timelineHasId=true)
        {
            var a=new Scenario(24,7432,true,3,at,timelineHasId){Raw=.8f,ShowOnGcd=false,Samples=1};
            a.ReadyNames("Aquaveil"); if(cast)a.Casts.Add(new(0x2000,0xA123,0x1003,at,true)); return a;
        }
        for(var j=0;j<Jobs.Length;j++)
        foreach(var gcd in new[]{0d,.25,.5})
        {
            var a=Raid(j);a.GcdLeft=gcd;
            Check($"{Abbr[j]} healthy measured 80% raid / live GCD {gcd:0.00}",a,r=>Wait(r)&&r.Pending==1);
            var no=Raid(j);no.GcdLeft=gcd;no.Enabled=false;
            Check($"{Abbr[j]} no enabled plan fallback / GCD {gcd:0.00}",no,r=>Action(r,FallbackRaid[j]));
        }

        // Every actual kit tool: test generated template and native timing where eligible before hit.
        // Unknown game-sheet radius is represented explicitly, not claimed as live.
        for(var j=0;j<Jobs.Length;j++)
        foreach(var tool in HealerKits.For(Jobs[j])!.Tools)
        {
            var buster=tool.Use is HealerUse.Tank or HealerUse.TankHeal;
            var pre=tool.Use is HealerUse.Party or HealerUse.Tank;
            var a=new Scenario(Jobs[j],tool.Id,buster,pre?(tool.Gcd?0:3):-1.5f,buster?4.9f:4.5f)
                {Raw=.75f,ShowOnGcd=!buster,Samples=buster?1:8};
            var fallback=buster?FallbackTank[j]:FallbackRaid[j];
            if(buster && tool.Id==FallbackTankId[j]) fallback=j switch{0=>"Divine Benison",1=>"Excogitation",2=>"Exaltation",_=>"Taurochole"};
            a.ReadyNames(fallback); if(j==3&&!buster)a.ReadyNames("Eukrasia");
            if(buster)a.Casts.Add(new(0x2000,0xA123,0x1003,a.HitIn,true));
            Check($"{Abbr[j]} actual template {tool.Names[0]} [{tool.Use}]",a,
                r=>pre ? r.Pending==1 && Wait(r) : r.Pending==0 && Action(r,fallback,buster?"1003":null));
        }
        foreach(var mode in new[]{"exact","different-id","missing-id","late-1.5"})
        {
            var a=Buster(timelineHasId:mode!="missing-id");
            if(mode=="different-id")a.Casts[0]=a.Casts[0] with{Action=0xB456};
            // Missing timeline ability ID, but an actual cast still names the target.
            if(mode=="late-1.5")a.Casts[0]=a.Casts[0] with{Remaining=a.HitIn-1.5f};
            Check($"Benison same target {mode}",a,Wait);
        }
        var other=Buster();other.Casts[0]=other.Casts[0] with{Recipient=0x1004};
        Check("Benison actual other tank cannot suppress other-target fallback",other,r=>Action(r,"Aquaveil","1004"));
        var adjacent=Buster();adjacent.Adjacent=true;adjacent.Casts[0]=adjacent.Casts[0] with{Remaining=adjacent.HitIn+.05f};
        Check("ambiguous adjacent buster cannot claim exact cast",adjacent,r=>r.ActorKey=="" && Action(r,"Aquaveil"));
        foreach(var hp in new[]{.85,.70,.45,.30,.299})
        {
            var a=Buster(cast:true);a.Samples=0;a.Raw=.5f;a.KnownShield="Divine Benison";a.Enabled=false;a.Hp(0x1003,hp);
            // Existing listed shield is actual protection, not an assumed mitigation percentage.
            Check($"unknown-size buster listed shield HP={hp:0.00}",a,r=>hp>=.70?Wait(r):Action(r,"Aquaveil","1003"));
        }
        var expired=Buster();expired.Samples=0;expired.KnownShield="Divine Benison";expired.ShieldRemaining=.2;expired.Enabled=false;
        Check("expired shield releases first-seen buster",expired,r=>Action(r,"Aquaveil","1003"));

        foreach(var offset in new[]{-1.01f,-1f,-.5f,0f,.5f,1f})
        {
            var a=Buster(3+offset); // actual signed due = hit time - 3 seconds
            Check($"signed press due {offset:0.00}",a,r=>offset>=-1 ? Wait(r):Action(r,"Aquaveil","1003"));
        }
        var ownershipMissed=Buster(1.8f);ownershipMissed.NativeCastable=false;
        Check("overdue prevention transfers ownership: MP no late auto press/reserve, CP actual fallback",ownershipMissed,r=>!r.AutoWindow&&!r.Reserved&&Action(r,"Aquaveil","1003"));
        // Coordination scope must not touch distinct tank/DPS mitigation and reservation contracts.
        // Actual explicit native target evidence from the accepted main auto use or prior matching player cast.
        Scenario ExcogOn(ulong current,ulong? accepted,bool manual)
        {
            var a=new Scenario(28,7434,true,3,4.9f){ShowOnGcd=false,Raw=.8f,Completed=true,Samples=1,Target=current,PlacementTank=current,NativeAcceptedTarget=accepted,Manual=manual};
            a.ReadyNames("Protraction");a.Casts.Add(new(0x2000,0xA123,current,4.9f,true));return a;
        }
        var originalTarget=ExcogOn(0x1003,0x1003,false);Check("completed no-status auto accepted on same tank A owns only A",originalTarget,r=>r.PressDone&&Wait(r));
        var swapped=ExcogOn(0x1004,0x1003,false);Check("completed no-status auto accepted on tank A cannot reassign to swapped tank B",swapped,r=>r.PressDone&&Action(r,"Protraction","1004"));
        var manualUnknown=ExcogOn(0x1003,null,true);Check("completed manual no-status unknown actual recipient cannot claim",manualUnknown,r=>r.PressDone&&Action(r,"Protraction","1003"));
        var manualWrong=new Scenario(28,185,true,0,4.9f){ShowOnGcd=false,Raw=.8f,Completed=true,Samples=1,Target=0x1004,PlacementTank=0x1004,Manual=true,
            PriorPlayerCastAction=185,PriorPlayerCastTarget=0x1003};manualWrong.ReadyNames("Protraction");manualWrong.Casts.Add(new(0x2000,0xA123,0x1004,4.9f,true));
        Check("matching manual cast observed on A cannot fulfill plan for changed B",manualWrong,r=>r.PressDone&&Action(r,"Protraction","1004"));
        var known=Buster();known.Target=0x1004;known.PlacementTank=0x1004;known.Casts[0]=known.Casts[0] with{Recipient=0x1004};known.Completed=true;
        known.NativeAcceptedTarget=0x1003;known.KnownShield="Divine Benison";known.ShieldRemaining=12;
        Check("actual owned-source lasting shield on current B is valid despite prior receipt A",known,r=>r.Confirmed==1&&Wait(r));
        var controlTimeline=MitPlanner.Timeline.Parse("control","100 \"Impact\"");
        var controlEvent=controlTimeline.Events[0];
        foreach(var control in new[]{(7393u,MechanicType.TankBuster,"DRK TBN"),(7382u,MechanicType.TankBuster,"PLD Intervention"),(7549u,MechanicType.Raidwide,"DPS Feint")})
        {
            var e=new PlanEntry{ActionId=control.Item1,EventKey=controlEvent.Key,LeadSeconds=3,AutoUse=true};
            var now=98.2f;var ok=PlanProjection.AutoPressWindow(e,controlEvent,now,97,control.Item2,new PlanPressState(),default)&&
                PlanProjection.StillToPress(185,true,false,true,new[]{e},now,controlTimeline.Find,_=>false,_=>false,
                    _=>new AbilityStatus(0,1,1,false,true),p=>p.LeadSeconds,_=>control.Item2).Any();
            total++;if(!ok)fails++;o.WriteLine($"{(ok?"PASS":"FAIL")} unchanged noncoordinated late auto and reservation: {control.Item3}");
        }
        var disabled=Buster();disabled.Enabled=false;Check("disabled plan",disabled,r=>Action(r,"Aquaveil","1003"));
        var noCond=Buster();noCond.TargetSource=TargetSource.Unknown;Check("conditional target unknown",noCond,r=>Action(r,"Aquaveil","1003"));
        var notMe=Buster();notMe.Entry.Condition=TargetCondition.IfTargeted;Check("resolved condition false",notMe,r=>Action(r,"Aquaveil","1003"));
        var wrong=Buster();wrong.PlacementTank=0x1004;Check("wrong native resolved recipient",wrong,r=>Action(r,"Aquaveil","1003"));
        var bad=Buster();bad.ResolvedTank=false;Check("unresolved placement",bad,r=>Action(r,"Aquaveil","1003"));
        var missed=Buster();missed.NativeCooldown=true;missed.Remaining=12;Check("native cooldown cannot meet deadline",missed,r=>Action(r,"Aquaveil","1003"));
        var backSoon=Buster();backSoon.NativeCooldown=true;backSoon.Remaining=.5f;Check("native cooldown returns before scheduled deadline",backSoon,Wait);
        // A raw transient native status refusal is not independently established invalidity.
        var earlyRefusal=Buster();earlyRefusal.NativeCastable=false;Check("early transient native refusal keeps plausible scheduled intent",earlyRefusal,Wait);
        var dueRefusal=Buster(3);dueRefusal.NativeCastable=false;Check("due-now transient native refusal owns until signed grace",dueRefusal,Wait);
        var overdueRefusal=Buster(1.99f);overdueRefusal.NativeCastable=false;Check("overdue transient native refusal after grace relinquishes",overdueRefusal,r=>Action(r,"Aquaveil","1003"));
        var graceCooldown=Buster(3);graceCooldown.NativeCooldown=true;graceCooldown.Remaining=.5f;
        Check("due-now cooldown returning inside signed grace and before impact owns",graceCooldown,Wait);
        var arrival=Buster(3);arrival.Entry.LeadSeconds=2;arrival.NativeCooldown=true;arrival.Remaining=1.5f;
        Check("instant cooldown ready1.5 due1 hit3 still arrives before impact",arrival,Wait);
        var impossible=Buster(.5f);impossible.Entry.LeadSeconds=.1f;impossible.NativeCooldown=true;impossible.Remaining=.8f;
        Check("cooldown within grace but after actual impact cannot claim intent",impossible,r=>r.Pending==0);
        var cancelled=Buster();cancelled.PlanRemoved=true;Check("cancelled entry",cancelled,r=>Action(r,"Aquaveil","1003"));
        var manual=Buster();manual.Manual=true;Check("eligible deliberate manual entry",manual,Wait);
        var emergency=Buster();emergency.Hp(0x1003,.12);emergency.ReadyNames("Tetragrammaton");Check("actual emergency overrides planned prevention",emergency,r=>Action(r,"Tetragrammaton","1003"));
        var done=Buster();done.Completed=true;done.KnownShield="Divine Benison";done.ShieldRemaining=12;Check("successful observed lasting shield",done,r=>Wait(r)&&r.Confirmed==1);
        var consumed=Buster();consumed.Completed=true;consumed.KnownShield="Divine Benison";consumed.ShieldRemaining=.2;Check("completed consumed or expiring shield releases",consumed,r=>Action(r,"Aquaveil","1003"));
        var excog=new Scenario(28,7434,true,3,4.9f){ShowOnGcd=false,Raw=.8f,Completed=true,Samples=1,NativeAcceptedTarget=0x1003};excog.ReadyNames("Protraction");excog.Casts.Add(new(0x2000,0xA123,0x1003,4.9f,true));excog.Statuses[0x1003]=new(){new("Excogitation",20,0x1000)};
        Check("completed Excog status stays useful without allowlist status inference",excog,Wait);
        var excogNoStatus=new Scenario(28,7434,true,3,4.9f){ShowOnGcd=false,Raw=.8f,Completed=true,Samples=1,NativeAcceptedTarget=0x1003};excogNoStatus.ReadyNames("Protraction");excogNoStatus.Casts.Add(new(0x2000,0xA123,0x1003,4.9f,true));
        Check("completed Excog observed cooldown without allowlisted status",excogNoStatus,r=>r.PressDone&&Wait(r));
        var physis=new Scenario(40,24288,false,3,4.5f){Raw=.8f,Completed=true};physis.ReadyNames("Eukrasia","Eukrasian Prognosis");
        Check("completed Physis observed cooldown without allowlisted status",physis,r=>r.PressDone&&Wait(r));
        var inflight=new Scenario(40,24292,false,0,2.5f){Raw=.65f,GcdAcceptedNotObserved=true,NativeCastable=false,AcceptedAgo=0};inflight.ReadyNames("Eukrasia","Eukrasian Prognosis");
        Check("accepted planned GCD before observation must not double-press",inflight,Wait);
        var failed=new Scenario(40,24292,false,0,1){Raw=.8f,GcdAcceptedNotObserved=true,NativeCastable=false,AcceptedAgo=1.2};failed.ReadyNames("Eukrasia","Eukrasian Prognosis");
        Check("missed planned GCD no longer safe to defer",failed,r=>!Wait(r));
        // Native matching player action/sequence genuinely still in flight after the original due+1 grace.
        // These facts enter PlanProbe.Progress through the exact native adapter; current provider ignores them.
        var matchingCast=new Scenario(28,186,false,0,3.2f){Raw=.8f,GcdAcceptedNotObserved=true,AcceptedAgo=1.1,
            NativeCastable=false,PlayerCastAction=37013,PlayerCastRemaining=.8f,NativeObservedAction=37013,NativeObservedElapsed=1.1f};
        matchingCast.ReadyNames("Succor");
        Check("matching planned Concitation player cast in flight after due+1",matchingCast,r=>Wait(r));
        var matchingAuto=new Scenario(28,186,false,0,3.2f){Raw=.8f,GcdAcceptedNotObserved=true,AcceptedAgo=1.1,NativeCastable=false,PlayerCastAction=37013,PlayerCastRemaining=.8f,NativeObservedAction=37013,NativeObservedElapsed=1.1f};
        matchingAuto.ReadyNames("Succor");
        Check("matching cast still in flight cannot auto-press it twice",matchingAuto,r=>!r.AutoWindow&&r.Reserved&&Wait(r));
        // No progress seen: still the plan's while a fresh 2 s cast lands before the hit, released once it can't.
        var onTime=new Scenario(28,186,false,0,3.2f){Raw=.8f,GcdAcceptedNotObserved=true,AcceptedAgo=1.1,NativeCastable=false};
        onTime.ReadyNames("Succor");
        Check("planned GCD without progress after due+1 is retried inside its GCD room",onTime,r=>Wait(r)&&r.AutoWindow&&r.Reserved&&!r.PressDone);
        var interrupted=new Scenario(28,186,false,0,1.9f){Raw=.8f,GcdAcceptedNotObserved=true,AcceptedAgo=1.1,NativeCastable=false};
        interrupted.ReadyNames("Succor");
        Check("planned cast that can no longer land releases and stops pressing",interrupted,r=>!Wait(r)&&!r.AutoWindow&&!r.PressDone);
        var sequence=new Scenario(40,24292,false,0,1.25f){Raw=.8f,NativeCastable=false,AdjustedSequencePress=37034,
            NativeObservedAction=24290,NativeObservedElapsed=.1f};
        sequence.Statuses[0x1000]=new(){new("Eukrasia",30,0x1000)};
        sequence.ReadyNames("Eukrasia","Eukrasian Prognosis");
        Check("fresh matching Eukrasia sequence owns pre-hit; actual held post-impact slot never starts early",sequence,r=>
            r.Pending==1&&r.Arbitration is {Hold:true,Do.AfterHit:true,Do.Action:"Eukrasian Prognosis"} postSlot&&
            postSlot.Do.ForHit?.EventKey==sequence.Event.Key&&postSlot.Wait>=sequence.HitIn+HealArbiter.AfterHit-sequence.GcdLeft-.001);
        var sequenceAuto=new Scenario(40,24292,false,0,1.25f){Raw=.8f,NativeCastable=false,AdjustedSequencePress=37034,NativeObservedAction=24290,NativeObservedElapsed=.1f};
        sequenceAuto.ReadyNames("Eukrasia","Eukrasian Prognosis");
        Check("fresh matching sequence after grace can finish its actual main button",sequenceAuto,r=>r.AutoWindow&&r.Reserved);
        // Same native sequence on successive frames; real production held-release/plan-claim gate must not
        // permit an instant Eukrasian Prognosis before the impact plus AfterHit.
        var secondSequence=new Scenario(40,24292,false,0,.75f){Raw=.8f,NativeCastable=false,AdjustedSequencePress=37034,NativeObservedAction=24290,NativeObservedElapsed=.6f};
        secondSequence.Statuses[0x1000]=new(){new("Eukrasia",30,0x1000)};secondSequence.ReadyNames("Eukrasia","Eukrasian Prognosis");
        var firstSlot=sequence.Evaluate().Arbitration;var secondSlot=secondSequence.Evaluate().Arbitration;
        var frame0=new DateTime(2027,1,1);var gateState=new HealState{InCombat=true,Ready=(_,_)=>true};
        (HealDecision D,DateTime At)? heldSlot=null;
        var firstPress=HealSlotGate.Resolve(firstSlot,gateState,true,frame0,ref heldSlot,out var firstHold);
        var claimed=HealArbiter.PlanClaimsGcd(true,true,()=>true);
        var attemptedWhenClaimed=false;
        if(!claimed){attemptedWhenClaimed=HealSlotGate.Resolve(secondSlot,gateState,true,frame0.AddSeconds(.1),ref heldSlot,out _)!=null;}
        var secondPress=HealSlotGate.Resolve(secondSlot,gateState,true,frame0.AddSeconds(.5),ref heldSlot,out var secondHold);
        var beforeImpact=HealSlotGate.Resolve(null,gateState,true,frame0.AddSeconds(1.3),ref heldSlot,out var beforeHold);
        var afterImpact=HealSlotGate.Resolve(null,gateState,true,frame0.AddSeconds(1.46),ref heldSlot,out _);
        var timedOk=firstPress==null&&firstHold&&claimed&&!attemptedWhenClaimed&&secondPress==null&&secondHold&&beforeImpact==null&&beforeHold&&afterImpact?.Action=="Eukrasian Prognosis";
        total++;if(!timedOk)fails++;
        o.WriteLine($"{(timedOk?"PASS":"FAIL")} actual successive frame held release + planned GCD claim: firstWait={firstSlot?.Wait:0.00} secondWait={secondSlot?.Wait:0.00} beforeImpactPress={secondPress?.Action??beforeImpact?.Action??"none"} postImpactPress={afterImpact?.Action??"none"}");
        var staleSequence=new Scenario(40,24292,false,0,1.25f){Raw=.8f,NativeCastable=false,AdjustedSequencePress=37034,
            NativeObservedAction=24290,NativeObservedElapsed=3.0f};
        staleSequence.Statuses[0x1000]=new(){new("Eukrasia",30,0x1000)};
        staleSequence.ReadyNames("Eukrasia","Eukrasian Prognosis");
        Check("stale Eukrasia status alone after grace is not progress",staleSequence,r=>!Wait(r)&&!r.PressDone);

        // Actual GCD group action identity, elapsed time, initial and current cooldown/charges.
        var unrelated=new Scenario(28,186,false,0,3.2f){Raw=.8f,GcdAcceptedNotObserved=true,AcceptedAgo=1.1,
            NativeCastable=false,NativeCooldown=true,Remaining=2.35f,NativeObservedAction=25865,NativeObservedElapsed=.15f};unrelated.ReadyNames("Succor");
        Check("unrelated Broil IV GCD after accepted plan is not actual completion",unrelated,r=>!r.PressDone&&!Wait(r));
        var preexistingGcd=new Scenario(28,186,false,0,3.2f){Raw=.8f,GcdAcceptedNotObserved=true,AcceptedAgo=.2,
            NativeCastable=false,NativeCooldown=true,Remaining=.5f,NativeObservedAction=25865,NativeObservedElapsed=2.0f};preexistingGcd.ReadyNames("Succor");
        Check("unrelated already-rolling GCD before acceptance is not completion; the plan still presses after it",preexistingGcd,r=>!r.PressDone&&r.AutoWindow&&Wait(r));
        var actualGcd=new Scenario(28,186,false,0,4.5f){Raw=.8f,NativeObservedAction=37013,NativeObservedElapsed=.15f};
        actualGcd.ReadyNames("Succor");
        Check("actual adjusted Concitation GCD completes plan, no allowlisted effect observed yet",actualGcd,r=>r.PressDone&&Wait(r));
        var preexistingCooldown=Buster();preexistingCooldown.NativeCooldown=true;preexistingCooldown.Remaining=18;
        Check("preexisting native cooldown at callout is not completion",preexistingCooldown,r=>!r.PressDone&&Action(r,"Aquaveil","1003"));
        var charge=Buster();charge.NativeMaxCharges=2;charge.InitialCharges=2;charge.CurrentCharges=1;charge.NativeAcceptedTarget=0x1003;
        Check("specific planned Benison charge consumed verifies completion before effect display",charge,r=>r.PressDone&&Wait(r));
        var afterPlan=new Scenario(24,16534,false,-1.5f,-2f){Raw=.8f};
        afterPlan.ReadyNames("Medica II");
        Check("deliberately scheduled post-impact restoration retains its auto-use window",afterPlan,r=>r.AutoWindow&&r.Reserved);
        var post=Raid(0,at:-0.2f);post.Entry.LeadSeconds=-1.5f;foreach(var actor in post.Actors.ToList())post.Hp(actor.Id,.45);
        Check("post-hit observed HP still receives recovery heal",post,r=>Action(r,"Medica II"));
        var soil=Raid(1);soil.UseObservedSnapshotRadius=true;soil.OutlierDistance=26;
        Check("Sacred Soil actual snapshot radius 15 covers seven recipients",soil,Wait);
        var outlier=Raid(3);outlier.Radius=15;outlier.OutlierDistance=26;Check("7/8 covered radius group intent avoids duplicate",outlier,Wait);
        var vulnerable=Raid(3);vulnerable.Radius=15;vulnerable.OutlierDistance=26;vulnerable.Hp(0x1007,.45);vulnerable.ReadyNames("Druochole","Diagnosis");
        Check("vulnerable outlier independently cared for",vulnerable,r=>r.Slot?.Target?.Key=="1007");
        var dire=Raid(3);dire.Radius=15;dire.OutlierDistance=26;dire.Hp(0x1007,.15);dire.ReadyNames("Druochole","Diagnosis");
        Check("emergency outlier independently cared for",dire,r=>Action(r,"Druochole","1007"));
        foreach(var version in new[]{1,2,3})
        {
            var a=Buster();a.Version=version;Check($"wire V{version} mixed provider/consumer",a,r=>version==2?Action(r,"Aquaveil","1003"):Wait(r)); // V1 intent intentionally restored, V2 timing remains advisory
        }
        foreach(var heads in new[]{0f,10f})
        {
            var a=Buster();a.HeadsUp=heads;Check($"heads-up {heads}",a,Wait);
        }
        // ---- Fourth review, January 1 2027: the cases single snapshots, one tag per scenario and off-GCD slots missed.
        foreach(var j in Enumerable.Range(0,Jobs.Length))
        foreach(var tool in HealerKits.For(Jobs[j])!.Tools.Where(t=>t.Use is HealerUse.Party or HealerUse.Tank))
        foreach(var type in new[]{MechanicType.Raidwide,MechanicType.Stack,MechanicType.TankBuster,MechanicType.SharedTankBuster})
        {
            if(tool.Use==HealerUse.Tank&&!type.IsBuster())continue;
            foreach(var gcd in new[]{false,true})
            {
                var buster=type.IsBuster();
                Scenario Make()
                {
                    var a=new Scenario(Jobs[j],tool.Id,buster,tool.Gcd?0:3,buster?4.9f:4.5f){Raw=.8f,ShowOnGcd=gcd,Samples=buster?1:8,TagOverride=type};
                    a.ReadyNames(FallbackTank[j],j==0?"Divine Benison":j==1?"Adloquium":j==2?"Exaltation":"Eukrasian Diagnosis",FallbackRaid[j]);
                    if(j==3)a.ReadyNames("Eukrasia");
                    if(buster)a.Casts.Add(new(0x2000,0xA123,0x1003,a.HitIn,true));
                    return a;
                }
                // Nothing extra from a mitigation button; the same slot without the plan answers the hit.
                Check($"{type} planned {Abbr[j]} {tool.Names[0]} {(gcd?"GCD":"weave")} slot",Make(),r=>r.Pending==1&&r.AutoWindow==(r.Due<=0)&&Wait(r));
                var free=Make();free.Enabled=false;
                if(buster!=gcd)Check($"{type} no plan {Abbr[j]} {tool.Names[0]} {(gcd?"GCD":"weave")} slot",free,r=>!Wait(r));
            }
        }
        var sharedOther=new Scenario(24,7432,true,3,4.9f){Raw=.8f,ShowOnGcd=false,Samples=1,TagOverride=MechanicType.SharedTankBuster};
        sharedOther.ReadyNames("Aquaveil");sharedOther.Casts.Add(new(0x2000,0xA123,0x1004,4.9f,true));
        Check("shared buster: the cast names the other tank, still the same planned hit",sharedOther,Wait);

        // Frame by frame over every GCD phase: the plan's press goes out in time and nothing else takes its place meanwhile.
        foreach(var j in Enumerable.Range(0,Jobs.Length))
        foreach(var tool in HealerKits.For(Jobs[j])!.Tools.Where(t=>t.Gcd&&t.Use is HealerUse.Party or HealerUse.Tank&&t.Gcd))
        foreach(var lead in new[]{2f,3f}) // 3 s is the default; at 1 s a Sage shield behind a full 2.5 s GCD lands with the hit
        {
            var wrongPhases=new List<string>();var phases=0;
            for(var k=0;k<=10;k++)
            {
                phases++;
                var phase=k*.25f;var why=PressThrough(Jobs[j],tool,lead,phase,FallbackRaid[j],FallbackTank[j]);
                if(why!=null)wrongPhases.Add($"{phase:0.00}: {why}");
            }
            total++;if(wrongPhases.Count>0)fails++;
            o.WriteLine($"{(wrongPhases.Count==0?"PASS":"FAIL")} planned {Abbr[j]} {tool.Names[0]} lead {lead:0} over {phases} GCD phases{(wrongPhases.Count==0?"":" | "+string.Join("; ",wrongPhases))}");
        }
        // An off-GCD press waits for a cast of yours that is in the way, and is late 1 s after that.
        var behindCast=Buster(1.8f);behindCast.PlayerCastAction=25865;behindCast.PlayerCastRemaining=.4f;
        Check("planned off-GCD behind a running cast stays the plan's",behindCast,r=>r.AutoWindow&&r.Reserved&&Wait(r));

        // The timeline jumps to its next sync, past a press time that never came by: the press still goes out, for a second.
        foreach(var (at,late,mine) in new[]{(1.5f,1.5f,true),(1.5f,.3f,false),(.6f,1.5f,true),(.4f,1.5f,false)})
        {
            var a=Buster(at);a.LateStart=late;
            Check($"clock jump: press {3-at:0.0} s late, {late:0.0} s of it skipped",a,r=>mine?r.AutoWindow&&r.Reserved&&r.Pending==1&&Wait(r):!r.AutoWindow&&!r.Reserved&&r.Pending==0);
        }
        // A jump to 3 s before a raid-wide: the 2 s cast still lands, but not behind 1.5 s of a rolling GCD.
        foreach(var gcdLeft in new[]{0f,1.5f})
        {
            var a=new Scenario(28,186,false,3,3){Raw=.8f,LateStart=4,NativeCooldown=gcdLeft>0,Remaining=gcdLeft};a.ReadyNames("Succor");
            Check($"clock jump to 3 s before the hit, GCD {gcdLeft:0.0} s",a,r=>gcdLeft>0?!r.AutoWindow&&r.Pending==0:r.AutoWindow&&r.Pending==1&&Wait(r));
        }
        void Due(string name,bool alone,(float Due,float At)[] frames,float expected)
        {
            var st=new PlanPressState();var t0=new DateTime(2027,1,1);
            foreach(var (due,at) in frames)PlanProjection.ObserveDue(st,due,t0.AddSeconds(at),alone);
            var ok=Math.Abs(st.LateStart-expected)<.01;total++;if(!ok)fails++;
            o.WriteLine($"{(ok?"PASS":"FAIL")} late start {name}: {st.LateStart:0.00}");
        }
        Due("without a jump",false,new[]{(.02f,0f),(0f,.02f),(-.9f,.92f)},0);
        Due("jump over the press time",false,new[]{(6f,0f),(-3f,.02f),(-3.5f,.52f)},3);
        Due("jump after it came due",false,new[]{(0f,0f),(-.3f,.3f),(-2.3f,.32f)},1.98f);
        Due("jump back before it",false,new[]{(6f,0f),(-3f,.02f),(20f,.04f)},0);
        Due("alone",true,new[]{(0f,0f),(-2.5f,2.5f)},2.5f);

        // A buster cast under another ID or timing, its size already learned, in both slots.
        foreach(var (job,id,slot,via) in new[]{(28u,25867u,"Adloquium",""),(40u,24305u,"Eukrasian Diagnosis","Eukrasia")})
        foreach(var mode in new[]{"exact","different-id","missing-id","different-id +0.9 s","different-id +1.5 s"})
        foreach(var plan in new[]{true,false})
        {
            var a=new Scenario(job,id,true,3,4.9f,mode!="missing-id"){Raw=.9f,Samples=1,LearnedCast=.75,Enabled=plan};
            a.ReadyNames(slot);if(via!="")a.ReadyNames(via);
            a.Casts.Add(new(0x2000,mode.StartsWith("different")?0xB456u:0xA123u,0x1003,4.9f+(mode.EndsWith("+0.9 s")?.9f:mode.EndsWith("+1.5 s")?1.5f:0),true));
            Check($"{a.Abbr} learned buster cast {mode}, GCD slot, plan={plan}",a,r=>plan?r.Pending==1&&Wait(r):Action(r,slot,"1003"));
        }
        var learnedOther=new Scenario(28,25867,true,3,4.9f){Raw=.9f,Samples=1,LearnedCast=.75};learnedOther.ReadyNames("Adloquium");
        learnedOther.Casts.Add(new(0x2000,0xB456,0x1004,4.9f,true));
        Check("learned buster cast on the other tank still gets its shield",learnedOther,r=>Action(r,"Adloquium","1004"));

        foreach(var outliers in new[]{2,3})
        foreach(var j in Enumerable.Range(0,Jobs.Length))
        {
            var before=Raid(j,at:5.5f);before.Radius=15;before.OutlierDistance=26;before.Outliers=outliers;
            Check($"{Abbr[j]} {outliers} members out of range before the press",before,r=>r.Pending==1&&Wait(r));
            var after=Raid(j);after.Radius=15;after.OutlierDistance=26;after.Outliers=outliers;after.Completed=true;
            for(var i=0;i<8-outliers;i++)after.Statuses[(ulong)(0x1000+i)]=new(){new(after.Ability.Name,15,0x1000)};
            Check($"{Abbr[j]} {outliers} members out of range after the press",after,r=>r.PressDone&&Wait(r));
        }
        foreach(var (left,plan) in new[]{(1.0,true),(1.0,false),(12.0,true),(12.0,false)})
        {
            var a=new Scenario(33,3613,false,3,4.5f){Raw=.5f,ShowOnGcd=false,Enabled=plan,Tweak=s=>s.Me!.Statuses["Suntouched"]=left};a.ReadyNames("Sun Sign");
            Check($"Suntouched {left:0} s left, raid-wide planned={plan}",a,r=>plan&&left>4?Wait(r):Action(r,"Sun Sign"));
        }
        // Native sheet snapshot probes expose zero/missing indirect-effect radii separately from positive geometry fixtures.
        foreach(var j in Enumerable.Range(0,Jobs.Length))
        foreach(var tool in HealerKits.For(Jobs[j])!.Tools.Where(t=>t.Use==HealerUse.Party))
        {
            var a=new Scenario(Jobs[j],tool.Id,false,tool.Gcd?0:3,4.5f){UseObservedSnapshotRadius=true,Raw=.75f};
            a.ReadyNames(FallbackRaid[j]);if(j==3)a.ReadyNames("Eukrasia");
            var r=a.Evaluate();
            o.WriteLine($"OBS snapshot radius {Abbr[j]}/{tool.Names[0]}: {r.Output}");
        }
        o.WriteLine($"Integration healing: {total-fails}/{total} pass, {fails} fail");
        return fails>0;
    }
}
