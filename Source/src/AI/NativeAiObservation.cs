using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using BepInEx;
using CircuitSuperExpand.RuntimeIntegration;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperstars;
using Newtonsoft.Json;
using UnityEngine;

namespace CircuitSuperExpand.AI
{
    // Per genuine AI team; all observation state survives manager index changes.
    internal sealed class NativeAiObservation
    {
        private readonly NativeAiBaselinePlugin owner;
        private readonly RaceManager race;
        private readonly AutomobilePipeline car;
        private readonly RacingTeamID team;
        private readonly ValidatedTrackPackage package;
        private readonly string telemetryPath;
        private readonly Collider[] colliders;
        private readonly CCRSpline2D drivingSpline;
        private readonly NativeAiKnowledgeCar knowledge;
        private string previousProgress, previousCheckpointEvent, previousCollisionState;
        private float nextSample,lastSampleTime,stuckSeconds,nextGhostLog;
        private bool wasOffRoad,wasStuck;
        private int offRoadEvents,offRoadSamples,stuckEvents,recoveryEvents,obstacleContacts,carContacts,bodyContacts,ghostRequests;
        private readonly Dictionary<RacingTeamID,float> otherGhostLogTimes=new Dictionary<RacingTeamID,float>();
        internal AutomobilePipeline Car { get { return car; } }
        internal RacingTeamID Team { get { return team; } }

        internal NativeAiObservation(NativeAiBaselinePlugin owner, RacingTeamID team, AutomobilePipeline car,
            ValidatedTrackPackage package, Vector3 origin, string vehicle, string descriptor, int laps, int gridIndex, string runId,
            CCRSpline2D drivingSpline, NativeAiLine line, float colliderRadius, NativeAiKnowledgeCar knowledge)
        {
            this.knowledge=knowledge;
            this.owner=owner; this.team=team; this.car=car; this.package=package; race=RaceManager.Instance;
            this.drivingSpline=drivingSpline;
            colliders=car.GetComponentsInChildren<Collider>(true); lastSampleTime=Time.time;
            string folder=Path.Combine(Paths.GameRootPath,"BepInEx","ai-telemetry"); Directory.CreateDirectory(folder);
            telemetryPath=Path.Combine(folder,runId+"-"+team.ToString()+".jsonl");
            var contact=car.gameObject.AddComponent<NativeAiContacts>(); contact.Owner=this;
            var config=GameStateManager.Instance.ActiveRaceConfiguration.Value;
            Write(new {kind="registration",utc=DateTime.UtcNow,runId,track=package.Manifest.trackId,contentSha256=package.Manifest.contentSha256,layoutSha256=package.LayoutSha256,
                runtimeVersion=RuntimeBuild.Version,gameBuild=package.Manifest.gameBuild,gameAssemblySha256=PackageRules.AssemblySha256,
                team=team.ToString(),vehicle,descriptor,spline=line==null ? "DynamicTrackData.RelaxedAISpline" : line.Algorithm,configuredMaximumSpeed=15,
                nativeAiDescriptor=knowledge==null ? descriptor : knowledge.Descriptor.name,
                ownedAiDescriptorInstance=knowledge==null ? 0 : knowledge.Descriptor.GetInstanceID(),
                ownedControlDescriptorInstance=knowledge==null ? 0 : knowledge.Control.GetInstanceID(),
                authoredKnowledge=knowledge!=null, speedProfileMetric=knowledge==null ? null : "native-throttle-lookahead-nearest-authored-polyline-v1",
                generatedLineSha256=line==null ? null : line.Sha256,generatedLinePointCount=line==null ? 0 : line.PointCount,
                generatedLineSpacing=line==null ? 0 : line.Spacing,generatedLineValidationSamples=line==null ? 0 : line.ValidationSamples,
                generatedLineMinimumClearance=line==null ? 0 : line.MinimumClearance,observedSolidColliderRadius=colliderRadius,
                adaptive=false,difficulty=1,scene=race.gameObject.scene.handle,expectedNativeLaps=laps,checkpointCount=package.Data.checkpoints.Length,
                origin=new[]{origin.x,origin.y,origin.z},gridIndex,carInstance=car.GetInstanceID(),netId=car.netId,
                proximityGhostingMode=config.proximityGhostingMode.ToString(),penaltyMode=config.penaltyMode.ToString(),respawnMode=config.respawnMode.ToString(),
                standingComparison=config.standingComparison.ToString()});
            owner.LogInfo("Native AI baseline registered: team="+team+"; vehicle="+vehicle+"; line="+(line==null ? "native relaxed" : line.Algorithm)+"; grid="+gridIndex+"; telemetry="+telemetryPath);
            ObserveCollisionState();
        }
        internal void Poll()
        {
            if (car == null || race == null) return;
            if (Time.unscaledTime < nextSample) return;
            nextSample = Time.unscaledTime + .25f;
            try
            {
                int index = RacerAiManager.Instance.IndexOfAi(team);
                var progress = RacerProgressManager.Instance;
                int progressIndex = progress.racingTeamIds.IndexOf(team);
                RacerLapDatum lap;
                if (index < 0 || progressIndex < 0 || !race.RacerData.LapData.TryGetValue(team, out lap)) return;
                bool expectedDrivingSpline=ReferenceEquals(RacerAiManager.Instance.GetDrivingSpline(index),drivingSpline);
                if(!owner.ProfileBound(knowledge,index)) throw new InvalidOperationException("Owned AI descriptor/controller binding changed, including after finish.");
                if(!expectedDrivingSpline) throw new InvalidOperationException("Native AI driving line changed unexpectedly, including after finish.");
                float force = car.aiInput.ForceMultiplier;
                if (Mathf.Abs(force - 1) > .00001f) throw new InvalidOperationException("Native AI force multiplier changed from1: " + force);
                var position = car.cachedRigidbody.position; var velocity = car.cachedRigidbody.velocity;
                string surface = "none", collider = "none"; RaycastHit hit;
                if (Physics.Raycast(position + Vector3.up * 2, Vector3.down, out hit, 10,
                    RacingSystemsConfig.Instance.wheelRaycastLayerMask, QueryTriggerInteraction.Ignore))
                {
                    collider=hit.collider.name; var mapping=hit.collider.GetComponent<DrivingSurfaceMaterialComponent>();
                    surface=mapping != null && mapping.surfaceMaterialDescriptor != null ? mapping.surfaceMaterialDescriptor.name : "unmapped";
                }
                string stage= race.LocalStageId.ToString();
                bool racing = (stage == "Racing" || stage == "RaceFinalizing") && !race.RacerData.IsFinished(team);
                float elapsed = Mathf.Max(0,Time.time-lastSampleTime); lastSampleTime=Time.time;
                bool offRoad = surface != package.Data.surfaceId;
                if (racing && elapsed > 0)
                {
                    if (offRoad) { offRoadSamples++; if (!wasOffRoad) offRoadEvents++; }
                    wasOffRoad=offRoad;
                    // Native reverse is expressed through brake; include both
                    // attempted-drive channels when detecting prolonged low speed.
                    stuckSeconds=velocity.magnitude < 1 && (car.playerInput.Throttle > .05f || car.playerInput.Brake > .05f) ? stuckSeconds+elapsed : 0;
                    bool stuck=stuckSeconds>=5; if(stuck && !wasStuck) stuckEvents++; wasStuck=stuck;
                }
                string state=race.LocalStageId + ":" + progress.lastCheckpoints[progressIndex] + ":" + lap.currentLapNumber + ":" + race.RacerData.IsFinished(team);
                if (state != previousProgress)
                {
                    previousProgress=state;
                    owner.LogInfo("Native AI progress: team="+team+"; stage="+race.LocalStageId+"; checkpoint="+progress.lastCheckpoints[progressIndex]
                        +"; adjusted="+progress.lapAdjustedCheckpoints[progressIndex]+"; lap="+lap.currentLapNumber
                        +"; last lap="+lap.lastLapTime+"; finished="+race.RacerData.IsFinished(team)
                        +"; off-road events="+offRoadEvents+"; stuck events="+stuckEvents+"; recovery requests="+recoveryEvents);
                }
                var target=RacerAiManager.Instance.GetDriveTarget(index); var controls=RacerAiManager.Instance.GetControlValues(index);
                float nativeTargetSpeed=owner.NativeTargetSpeed(index);
                ObserveCollisionState();
                Write(new { kind="sample", realtime=Time.realtimeSinceStartup, gameTime=Time.time, timeScale=Time.timeScale,
                    stage=race.LocalStageId.ToString(), checkpoint=progress.lastCheckpoints[progressIndex], adjusted=progress.lapAdjustedCheckpoints[progressIndex],
                    lap=lap.currentLapNumber, lastLapTime=lap.lastLapTime, finished=race.RacerData.IsFinished(team),
                    nativeLaps=race.RacerData.AllLapTimes.Where(t=>t.racingTeamID==team).Select(t=>new {lap=t.lap,seconds=t.lapTime,penalty=t.timePenalty}).ToArray(),
                    position=new[]{position.x,position.y,position.z}, velocity=new[]{velocity.x,velocity.y,velocity.z}, speed=velocity.magnitude,
                    routeTime=progress.timesOnProgressPath[progressIndex].time, surface, collider,
                    steerTarget=new[]{target.targetSteerPosition.x,target.targetSteerPosition.y}, routeSpeedMultiplier=target.speedMultiplier,
                    nativeRaceTargetSpeed=nativeTargetSpeed, expectedDrivingSpline,
                    expectedOwnedProfile=owner.ProfileBound(knowledge,index),authoredMaximumSpeed=knowledge==null ? 15 : knowledge.Control.targetSpeed,
                    profileSegment=knowledge==null ? -1 : knowledge.LastSample.segment,profileFraction=knowledge==null ? 0 : knowledge.LastSample.fraction,
                    profileUpdates=knowledge==null ? 0 : knowledge.Updates,
                    throttleTarget=new[]{target.targetThrottlePosition.x,target.targetThrottlePosition.y},
                    controlThrottle=controls.throttle, controlBrake=controls.brake, controlSteer=controls.steer,
                    throttle=car.playerInput.Throttle, brake=car.playerInput.Brake, steer=car.playerInput.Steer,
                    mode=RacerAiManager.Instance.GetMode(index).ToString(), forceMultiplier=force,
                    adaptiveStrength=RacerAiManager.Instance.GetDifficulty(index).dynamicDifficultyStrength,
                    offRoadEvents, offRoadSamples, stuckEvents, recoveryRequests=recoveryEvents, obstacleContacts, carContacts, bodyContacts,
                    nativeFinalLapTarget=race.RacerData.FinalLapNumbers[team], nativeFinishTime=race.RacerData.FinishTimes[team],
                    pitMembership=PitManager.Instance.IsRacerInPitLane(team), rootLayer=car.gameObject.layer, ghostRequests,
                    managerAiRegistrations=RacerAiManager.Instance.GetNumAi(), managerCpuCalls=owner.CpuCalls,
                    managerCpuMeanMs=owner.CpuCalls==0 ? 0 : owner.CpuTicks*1000.0/Stopwatch.Frequency/owner.CpuCalls,
                    managerCpuMaxMs=owner.CpuMaxTicks*1000.0/Stopwatch.Frequency });
            }
            catch (Exception error) { owner.Refuse("observation",error); }
        }

        internal void Checkpoint(AutomobilePipeline automobile)
        {
            if(car==null || automobile!=car || race==null || !owner.LiveGate()) return;
            var progress=RacerProgressManager.Instance; int i=progress.racingTeamIds.IndexOf(team);
            if(i<0) return;
            var lap=race.RacerData.LapData[team];
            string signature=progress.lastCheckpoints[i]+":"+progress.lapAdjustedCheckpoints[i]+":"+lap.currentLapNumber;
            if(signature==previousCheckpointEvent || progress.lastCheckpoints[i]<0) return;
            previousCheckpointEvent=signature;
            int aiIndex=RacerAiManager.Instance.IndexOfAi(team);
            bool expectedDrivingSpline=aiIndex>=0 && ReferenceEquals(RacerAiManager.Instance.GetDrivingSpline(aiIndex),drivingSpline);
            Write(new {kind="native-checkpoint",realtime=Time.realtimeSinceStartup,gameTime=Time.time,
                checkpoint=progress.lastCheckpoints[i],adjusted=progress.lapAdjustedCheckpoints[i],lap=lap.currentLapNumber,
                finished=race.RacerData.IsFinished(team),expectedDrivingSpline,
                expectedOwnedProfile=aiIndex>=0 && owner.ProfileBound(knowledge,aiIndex),
                nativeFinalLapTarget=race.RacerData.FinalLapNumbers[team],nativeFinishTime=race.RacerData.FinishTimes[team],
                nativeLaps=race.RacerData.AllLapTimes.Where(t=>t.racingTeamID==team).Select(t=>new {lap=t.lap,seconds=t.lapTime,penalty=t.timePenalty}).ToArray()});
            if(!expectedDrivingSpline || !owner.ProfileBound(knowledge,aiIndex)) throw new InvalidOperationException("Unexpected native AI line/profile at checkpoint/finish.");
        }
        internal void Contact(Collision collision)
        { owner.Observe(()=>ContactCore(collision)); }
        private void ContactCore(Collision collision)
        {
            if(car==null || race==null) return;
            string stage=race.LocalStageId.ToString();
            if(stage!="Racing" && stage!="RaceFinalizing") return;
            bodyContacts++;
            if(collision.collider.CompareTag("HardEnvironment")) obstacleContacts++;
            if(collision.collider.GetComponentInParent<AutomobilePipeline>()!=null) carContacts++;
            var ownCollider=collision.contactCount>0 ? collision.GetContact(0).thisCollider : null;
            Write(new {kind="body-contact",realtime=Time.realtimeSinceStartup,physicsTick=owner.CpuCalls,other=collision.collider.name,
                hardEnvironment=collision.collider.CompareTag("HardEnvironment"),relativeSpeed=collision.relativeVelocity.magnitude,
                otherTeam=collision.collider.GetComponentInParent<AutomobilePipeline>()?.cachedRacingTeamIDComponent.RacingTeamId.ToString(),
                otherIsCar=collision.collider.GetComponentInParent<AutomobilePipeline>()!=null,
                ownCollider=ownCollider!=null ? ownCollider.name : null,ownLayer=ownCollider!=null ? ownCollider.gameObject.layer : -1,
                otherLayer=collision.collider.gameObject.layer,finished=race.RacerData.IsFinished(team)});
        }

        internal void Recovery()
        {
            recoveryEvents++;
            Write(new {kind="native-recovery-request",realtime=Time.realtimeSinceStartup,team=team.ToString(),finished=race.RacerData.IsFinished(team)});
        }
        internal void Ghost(float duration)
        {
            ghostRequests++;
            if(Time.unscaledTime<nextGhostLog) return;
            nextGhostLog=Time.unscaledTime+1;
            var frames=new StackTrace(1,false).GetFrames();
            var callers=frames==null ? new string[0] : frames.Take(8).Select(f=>f.GetMethod().DeclaringType?.Name+"."+f.GetMethod().Name).ToArray();
            Write(new {kind="native-ghost-request",realtime=Time.realtimeSinceStartup,duration,requests=ghostRequests,callers});
        }
        internal void OtherGhost(RacingTeamID other,float duration)
        {
            float next;
            if(otherGhostLogTimes.TryGetValue(other,out next) && Time.unscaledTime<next) return;
            otherGhostLogTimes[other]=Time.unscaledTime+1;
            Write(new {kind="other-native-ghost-request",realtime=Time.realtimeSinceStartup,otherTeam=other.ToString(),duration});
        }
        private string RelativePath(Transform child)
        {
            string path=child.name;
            for(var parent=child.parent;parent!=null && parent!=car.transform;parent=parent.parent) path=parent.name+"/"+path;
            return path;
        }
        private void ObserveCollisionState()
        {
            var state=new {rootLayer=car.gameObject.layer,detectCollisions=car.cachedRigidbody.detectCollisions,
                isKinematic=car.cachedRigidbody.isKinematic,
                colliders=colliders.Where(c=>c!=null).Select(c=>new {id=c.GetInstanceID(),path=RelativePath(c.transform),layer=c.gameObject.layer,
                    enabled=c.enabled,isTrigger=c.isTrigger,active=c.gameObject.activeInHierarchy}).ToArray()};
            string serialized=JsonConvert.SerializeObject(state);
            if(serialized==previousCollisionState) return;
            previousCollisionState=serialized;
            Write(new {kind="collision-state",realtime=Time.realtimeSinceStartup,state});
        }
        internal void AssertControl()
        {
            if(car==null || race==null) return;
            int index=RacerAiManager.Instance.IndexOfAi(team);
            if(index<0 || !owner.ProfileBound(knowledge,index) || !ReferenceEquals(RacerAiManager.Instance.GetDrivingSpline(index),drivingSpline)
                || Mathf.Abs(car.aiInput.ForceMultiplier-1)>.00001f || RacerAiManager.Instance.GetDifficulty(index).dynamicDifficultyStrength!=0)
                throw new InvalidOperationException("Native AI control invariant failed for "+team);
        }
        internal void Pair(AutomobilePipeline other)
        {
            if(other==null || car==null) return;
            var others=other.GetComponentsInChildren<Collider>(true).Where(c=>c.enabled && !c.isTrigger && c.gameObject.activeInHierarchy).ToArray();
            var own=colliders.Where(c=>c!=null && c.enabled && !c.isTrigger && c.gameObject.activeInHierarchy).ToArray();
            var pairs=own.SelectMany(a=>others.Select(b=>new {ownCollider=a.GetInstanceID(),otherCollider=b.GetInstanceID(),
                ownLayer=a.gameObject.layer,otherLayer=b.gameObject.layer,layerIgnored=Physics.GetIgnoreLayerCollision(a.gameObject.layer,b.gameObject.layer),
                pairIgnored=Physics.GetIgnoreCollision(a,b)})).ToArray();
            RacingTeamConfiguration otherConfig;
            bool otherIsAi=RacingTeamConfigurationManager.TryGetPlayingConfig(other.cachedRacingTeamIDComponent.RacingTeamId,out otherConfig) && otherConfig.isAITeam;
            Write(new {kind="car-pair-state",realtime=Time.realtimeSinceStartup,gameTime=Time.time,stage=race.LocalStageId.ToString(),otherIsAi,
                otherTeam=other.cachedRacingTeamIDComponent.RacingTeamId.ToString(),
                distance=Vector3.Distance(car.cachedRigidbody.position,other.cachedRigidbody.position),ownFinished=race.RacerData.IsFinished(team),
                otherFinished=race.RacerData.IsFinished(other.cachedRacingTeamIDComponent.RacingTeamId),
                ownDetectCollisions=car.cachedRigidbody.detectCollisions,otherDetectCollisions=other.cachedRigidbody.detectCollisions,
                ownIsKinematic=car.cachedRigidbody.isKinematic,otherIsKinematic=other.cachedRigidbody.isKinematic,otherRootLayer=other.gameObject.layer,
                ownPit=PitManager.Instance.IsRacerInPitLane(team),otherPit=PitManager.Instance.IsRacerInPitLane(other.cachedRacingTeamIDComponent.RacingTeamId),pairs});
        }
        private void Write(object value) { File.AppendAllText(telemetryPath,JsonConvert.SerializeObject(value)+"\n"); }
    }
    public sealed class NativeAiContacts : MonoBehaviour
    {
        internal NativeAiObservation Owner;
        private void OnCollisionEnter(Collision collision) { if(Owner!=null) Owner.Contact(collision); }
    }
}
