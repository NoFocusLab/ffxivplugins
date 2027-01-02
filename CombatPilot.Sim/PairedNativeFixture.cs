using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CombatPilot.Engine.Healing;
using CombatPilot.Jobs;
using MitPlanner;
using Newtonsoft.Json.Linq;

namespace CombatPilot.Sim;

// Byte-identical native input contract in the baseline and candidate oracle. The production projection differs;
// every case's roster, actor facts, timing, action availability and plan entry are the same.
public sealed record PairedCase(string Id,uint Job,uint PlannedTool,bool Buster,float HitIn,float Raw,bool Measured,float Lead,double GcdLeft,
    double TankHp,string[] ReadyNames,bool HasPlan=true,bool Enabled=true,bool ExistingShield=false,double ShieldSeconds=10,
    uint CastAction=0xA123,ulong CastTarget=0x1003,float CastOffset=0,bool TimelineHasId=true,bool Adjacent=false,
    double OutlierHp=1,float OutlierDistance=4,bool Auto=true,float NativeRadius=20);
public readonly record struct PairedActor(ulong Id,uint Job,string JobName,HealRole Role,double Hp,double MaxHp,Vector3 Position);
public static class PairedNativeFixture
{
    public const ulong Self=0x1000, Tank=0x1003, OtherTank=0x1004, Outlier=0x1007, Enemy=0x2000;
    public const int Level=100;
    public static readonly uint[] Jobs={24,28,33,40};
    private static readonly uint[] Plan={16536,188,3613,24298};
    private static readonly string[] PlanNames={"Temperance","Sacred Soil","Collective Unconscious","Kerachole"};
    private static readonly string[] Fallback={"Medica II","Succor","Aspected Helios","Eukrasian Prognosis"};
    private static readonly JObject CatalogRows=JObject.Parse(File.ReadAllText(Path.Combine(Data.Root(),"MitPlanner.Check","mit_actions.json")));
    public static string Abbr(PairedCase c)=>HealerKits.For(c.Job)!.Abbr;
    public static CatalogEntry Catalog(PairedCase c)
    {
        var r=CatalogRows[Abbr(c)]!.Children().Single(a=>a.Value<uint>("id")==c.PlannedTool);
        return new(c.PlannedTool,r.Value<string>("name")!,0,r.Value<int>("level"),r.Value<float>("recast"),r.Value<bool>("canTargetParty"),
            r.Value<bool>("gcd"),r.Value<float>("cast"),r.Value<bool>("ground"));
    }
    public static IEnumerable<PairedCase> Cases()
    {
        for(var j=0;j<Jobs.Length;j++)
        foreach(var gcd in new[]{0d,.25,.5})
        {
            var ready=new[]{PlanNames[j],Fallback[j]}.Concat(j==3?new[]{"Eukrasia"}:Array.Empty<string>()).ToArray();
            var c=new PairedCase($"{HealerKits.For(Jobs[j])!.Abbr}-raid-gcd-{gcd:0.00}",Jobs[j],Plan[j],false,4.5f,.8f,true,3,gcd,1,ready,CastAction:0);
            yield return c;
            yield return c with{Id=c.Id+"-no-plan",HasPlan=false};
        }
        var b=new PairedCase("WHM-buster-exact",24,7432,true,4.9f,.8f,true,3,2,1,new[]{"Divine Benison","Aquaveil","Tetragrammaton"});
        yield return b;
        yield return b with{Id="WHM-buster-noplan",HasPlan=false};
        yield return b with{Id="WHM-buster-different-id",CastAction=0xB456};
        yield return b with{Id="WHM-buster-no-timeline-id",TimelineHasId=false};
        yield return b with{Id="WHM-buster-timing-offset",CastOffset=-1.5f};
        yield return b with{Id="WHM-buster-other-tank",CastTarget=OtherTank};
        yield return b with{Id="WHM-buster-ambiguous",Adjacent=true,CastOffset=.05f};
        yield return b with{Id="WHM-buster-manual",Auto=false};
        yield return b with{Id="WHM-buster-disabled",Enabled=false};
        var emergency=Data.Job("WHM").Heals!.Rules.Emergency;
        foreach(var hp in new[]{.85,.70,.45,emergency+.01,emergency,emergency-.01})
        {
            yield return b with{Id=$"WHM-unmeasured-pending-{hp:R}",Measured=false,TankHp=hp};
            yield return b with{Id=$"WHM-unmeasured-existing-shield-{hp:R}",Measured=false,TankHp=hp,HasPlan=false,ExistingShield=true,
                ReadyNames=new[]{"Aquaveil"}};
        }
        var edge=new PairedCase("SCH-seven-in-range",28,188,false,4.5f,.8f,true,3,0,1,new[]{"Sacred Soil","Succor"},CastAction:0,OutlierDistance:26,NativeRadius:15);
        yield return edge;
        yield return edge with{Id="SCH-vulnerable-outlier",OutlierHp=.45,ReadyNames=new[]{"Sacred Soil","Succor","Physick","Lustrate"}};
    }
    public static Timeline Timeline(PairedCase c)
    {
        var first=c.Buster ? c.TimelineHasId?"100 \"Buster\" Ability { id: \"A123\" }":"100 \"Buster\"" : "100 \"Raid\" Ability { id: \"A124\" }";
        return MitPlanner.Timeline.Parse("paired-native-fixture",first+(c.Adjacent?"\n100.8 \"Adjacent\" Ability { id: \"A123\" }":""));
    }
    public static FightDefinition Fight(PairedCase c)=>new(999999,"Paired Fixture","DT Raid","fixture",new()
        { [c.Buster?"Buster":"Raid"]=c.Buster?MechanicType.TankBuster:MechanicType.Raidwide,["Adjacent"]=MechanicType.TankBuster});
    public static HitWeights Weights(PairedCase c,Timeline t)=>c.Measured?HitWeights.Parse(JsonSerializer.Serialize(new{
        source="paired deterministic native facts",fights=new Dictionary<string,object>{{"999999",new{hits=new Dictionary<string,object>{{t.Events[0].Key,new{raw=c.Raw,targets=c.Buster?1:8,tankOnly=c.Buster,type="magical"}}}}}}
    })):HitWeights.Empty;
    public static List<PairedActor> Actors(PairedCase c)
    {
        var roster=new (ulong Id,uint Job,string Name,HealRole Role)[]{
            (Self,c.Job,Abbr(c),HealRole.Healer),(0x1001,24,"WHM",HealRole.Healer),(0x1002,30,"NIN",HealRole.Dps),
            (Tank,19,"PLD",HealRole.Tank),(OtherTank,21,"WAR",HealRole.Tank),(0x1005,22,"DRG",HealRole.Dps),
            (0x1006,23,"BRD",HealRole.Dps),(Outlier,25,"BLM",HealRole.Dps)};
        return roster.Select(m=>new PairedActor(m.Id,m.Job,m.Name,m.Role,80000*(m.Id==Tank?c.TankHp:m.Id==Outlier?c.OutlierHp:1),80000,
            m.Id==Self?Vector3.Zero:m.Id==Outlier?new Vector3(c.OutlierDistance,0,0):new Vector3(2,0,2))).ToList();
    }
    public static HealState State(PairedCase c)
    {
        var s=new HealState{InCombat=true,InDuty=true,Mp=10000,Gauge=_=>3,PetOut=true,TankHoldsAggro=false};
        foreach(var a in Actors(c)) s.Members.Add(new HealMember{ObjectId=a.Id,Key=a.Id.ToString("X"),Job=a.JobName,Role=a.Role,IsMe=a.Id==Self,
            Hp=a.Hp,MaxHp=a.MaxHp,Dead=a.Hp==0,Distance=a.Position.Length(),X=a.Position.X,Z=a.Position.Z});
        if(c.ExistingShield)s.Members.Single(m=>m.ObjectId==Tank).Statuses["Divine Benison"]=c.ShieldSeconds;
        return s;
    }
    public static PlanEntry Entry(PairedCase c,TimelineEvent e,CatalogEntry ability)
    {
        // Shared explicit native plan snapshot; candidate independently checks its production template produces identical fields.
        var t=HealerKits.For(c.Job)!.ById(c.PlannedTool)!;
        return new PlanEntry{EventKey=e.Key,ActionId=c.PlannedTool,LeadSeconds=c.Lead,AutoUse=c.Auto,
            Condition=t.Use==HealerUse.Tank&&c.Buster?TargetCondition.IfTankTargeted:TargetCondition.Always,
            Placement=ability.IsGround?EntryPlacement.ArenaCenter:t.Use==HealerUse.Tank&&c.Buster&&ability.CanTargetAlly?EntryPlacement.OnTank:EntryPlacement.Default};
    }
    public static float PressBefore(PairedCase c,PlanEntry e,CatalogEntry ability)
    {
        var prereq=HealerKits.Prereq(e.ActionId);
        return HealerKits.PressBefore(e.ActionId,e.LeadSeconds,ability.CastSeconds,prereq==HealerKits.Eukrasia?1f:0,
            ability.IsGcd||HealerKits.AlsoRollsGcd(e.ActionId),HealerKits.AlsoRollsGcd(e.ActionId)?2.5f:ability.RecastSeconds);
    }
    public static float GcdRoom(PlanEntry e,CatalogEntry ability)=>HealerKits.GcdRoom(e.LeadSeconds,
        ability.IsGcd||HealerKits.AlsoRollsGcd(e.ActionId),HealerKits.AlsoRollsGcd(e.ActionId)?2.5f:ability.RecastSeconds);
    public static uint Adjusted(Dictionary<string,ActionData> rows,uint id)
    {
        foreach(var (from,to) in new[]{("Medica II","Medica III"),("Succor","Concitation"),("Aspected Helios","Helios Conjunction"),
            ("Eukrasian Prognosis","Eukrasian Prognosis II"),("Physis","Physis II")})
            if(rows.TryGetValue(from,out var old)&&old.Id==id&&rows.TryGetValue(to,out var up)&&up.Level<=Level)return up.Id;
        return id;
    }
    public static string Fingerprint(PairedCase c)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(c)+"|"+JsonSerializer.Serialize(Actors(c).Select(a=>new{a.Id,a.Job,a.JobName,a.Role,a.Hp,a.MaxHp,X=a.Position.X,Z=a.Position.Z})))));
}
