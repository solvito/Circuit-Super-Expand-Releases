using System;
using System.Collections.Generic;
using System.Linq;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperstars;
using HarmonyLib;
using Mirror;
using UnityEngine;

namespace CircuitSuperExpand.RuntimeIntegration
{
    public sealed class PackagePenaltyGroups : MonoBehaviour
    {
        private sealed class Racer
        {
            internal AutomobilePipeline car;
            internal bool hasActiveBatches;
            internal readonly Dictionary<string,PenaltyContactBatch> groups=new Dictionary<string,PenaltyContactBatch>();
        }
        private readonly Dictionary<RacingTeamID,Racer> racers=new Dictionary<RacingTeamID,Racer>();
        private readonly Dictionary<string,List<PrimitivePlacement>> footprints=new Dictionary<string,List<PrimitivePlacement>>();
        private readonly List<RacingTeamID> departedRacers=new List<RacingTeamID>();
        private RoadRibbonMesh road,pit;private PrimitivePlacement[] kerbs;private Vector3 origin;
        internal void Configure(TrackData data,Vector3 worldOrigin)
        {
            origin=worldOrigin;road=RoadRibbonBuilder.Build(data);
            pit=data.raceFeatures!=null&&data.raceFeatures.pitLane!=null&&data.raceFeatures.pitLane.enabled?PitRoadBuilder.Build(data.raceFeatures.pitLane,data):null;
            kerbs=data.features.objects.Where(o=>o.kind=="kerb").ToArray();
            if(data.raceFeatures!=null&&data.raceFeatures.cutZones!=null)
                foreach(var z in data.raceFeatures.cutZones)Add(z.id,new PrimitivePlacement{position=z.position,size=new Point3(z.width,8,z.length),yaw=z.yaw});
            foreach(var p in data.features.objects.Where(o=>o.kind=="limit-post"))Add(p.id,p);
        }
        private void Add(string id,PrimitivePlacement shape)
        {
            string group;if(!PenaltyContactRules.TryGroup(id,out group))return;
            List<PrimitivePlacement> list;if(!footprints.TryGetValue(group,out list))footprints.Add(group,list=new List<PrimitivePlacement>());
            list.Add(shape);
        }
        internal bool Queue(string group,PenaltyTrigger trigger,Collider other)
        {
            if(!isActiveAndEnabled||other==null)return false;
            if(!NetworkServer.active)return true;
            var team=other.GetComponentInParent<RacingTeamIDComponent>();var car=other.GetComponentInParent<AutomobilePipeline>();
            if(team==null||car==null||car.gameObject.scene!=gameObject.scene)return false;
            Racer racer;if(!racers.TryGetValue(team.RacingTeamId,out racer)||racer.car!=car)
                racers[team.RacingTeamId]=racer=new Racer{car=car};
            PenaltyContactBatch batch;if(!racer.groups.TryGetValue(group,out batch))racer.groups.Add(group,batch=new PenaltyContactBatch());
            batch.Queue(trigger.speedLimiterDuration,trigger.lapTimePenalty);
            racer.hasActiveBatches=true;
            return true;
        }
        private void FixedUpdate()
        {
            if(!NetworkServer.active||PenaltyManager.Instance==null)return;
            Dispatch((team,slowdown,lap)=>PenaltyManager.Instance.ApplyPenalty(team,slowdown,lap,PenaltyManager.PenaltyType.TrackLimits));
        }
        internal void Dispatch(Func<RacingTeamID,float,float,bool> nativeApply)
        {
            foreach(var racer in racers)
            {
                if(!racer.Value.hasActiveBatches)continue;
                foreach(var batch in racer.Value.groups.Values)
                    if(batch.Pending)batch.Applied(nativeApply(racer.Key,batch.Slowdown,batch.LapPenalty));
            }
        }
        private void Update()
        {
            departedRacers.Clear();
            foreach(var entry in racers)
            {
                var racer=entry.Value;
                if(racer.car==null){departedRacers.Add(entry.Key);continue;}
                if(!racer.hasActiveBatches)continue;
                var position=racer.car.transform.position-origin;var p=new Point3(position.x,0,position.z);
                bool legal=FeatureRules.InsideRoad(road,p)||(pit!=null&&FeatureRules.InsideRoad(pit,p))||InsideAnyFootprint(p,kerbs,0);
                bool hasActiveBatches=false;
                foreach(var item in racer.groups)
                {
                    var batch=item.Value;
                    // Keep dictionary order for simultaneous native awards. Once
                    // rearmed, the next Queue starts a fresh clean interval.
                    if(!batch.Awarded&&!batch.Pending)continue;
                    batch.ObserveLegal(legal&&!InsideAnyFootprint(p,footprints[item.Key],1.2f),Time.deltaTime);
                    if(batch.Awarded||batch.Pending)hasActiveBatches=true;
                }
                racer.hasActiveBatches=hasActiveBatches;
            }
            foreach(var team in departedRacers)racers.Remove(team);
        }
        private static bool InsideAnyFootprint(Point3 position,IReadOnlyList<PrimitivePlacement> shapes,float padding)
        {
            for(int i=0;i<shapes.Count;i++)
            {
                var shape=shapes[i];
                if(FeatureRules.InFootprint(position,shape.position,shape.size.x,shape.size.z,shape.yaw,padding))return true;
            }
            return false;
        }
        private void OnDisable(){racers.Clear();departedRacers.Clear();}
    }
    public sealed class PackagePenaltyGroupTrigger : MonoBehaviour
    {internal PackagePenaltyGroups owner;internal string group;}
    [HarmonyPatch(typeof(PenaltyTrigger),"OnTriggerEnter")]
    internal static class PackagePenaltyContactPatch
    {
        private static bool Prefix(PenaltyTrigger __instance,Collider other)
        {
            var marker=__instance.GetComponent<PackagePenaltyGroupTrigger>();
            return marker==null||marker.owner==null||!marker.owner.Queue(marker.group,__instance,other);
        }
    }
    public sealed partial class ProofSceneGeometry
    {
        private void BindPenaltyGroup(PenaltyTrigger trigger,string id)
        {
            string group;if(!PenaltyContactRules.TryGroup(id,out group))return;
            var owner=Root.GetComponent<PackagePenaltyGroups>();
            if(owner==null)throw new System.InvalidOperationException("Grouped penalties require a scene-owned native dispatcher.");
            var marker=trigger.gameObject.AddComponent<PackagePenaltyGroupTrigger>();marker.owner=owner;marker.group=group;
        }
    }
}
