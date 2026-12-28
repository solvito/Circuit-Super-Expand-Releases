using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CircuitSuperExpand.RuntimeIntegration;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperstars;
using HarmonyLib;
using Mirror;
using UnityEngine;

namespace CircuitSuperExpand.AI
{
    public sealed partial class NativeCircuitAiPlugin
    {
        // Several server physics steps may run during one rendered frame.
        private static float TrafficTime => RaceManager.Instance?.TimeSinceRaceStart ?? Time.fixedTime;
        private static bool InSlipstream(AutomobilePipeline automobile) => RaceBalance.IsDrafting(automobile.slipStream);
        private static readonly int[] MarkedPassingSides={-1,1};
        private struct TrafficShape{internal float halfWidth,halfLength,halfHeight,height;}
        private readonly Dictionary<AutomobilePipeline,TrafficShape> trafficShapes=new Dictionary<AutomobilePipeline,TrafficShape>();
        private readonly List<AutomobilePipeline> trafficAutomobiles = new List<AutomobilePipeline>(12);
        private readonly List<KeyValuePair<RacingTeamID, AutomobilePipeline>> unmanagedTraffic = new List<KeyValuePair<RacingTeamID, AutomobilePipeline>>();
        private AiTrafficVehicle[] trafficVehicles = Array.Empty<AiTrafficVehicle>();
        // RacingTeamID uses fixed-width hexadecimal digits for both unsigned halves.
        // Its numeric order matches ordinal ordering of that formatted identifier.
        private static readonly Comparison<KeyValuePair<RacingTeamID, AutomobilePipeline>> TrafficTeamOrder =
            (left, right) => left.Key.CompareTo(right.Key);
        private static readonly FieldInfo DrivingSplines=AccessTools.Field(typeof(RacerAiManager),"allDrivingSplines");
        private static bool UsesDedicatedOnlineTraffic => NetworkServer.active && !NetworkClient.active
            && PrivateTrackCapability.PhysicsOnly && PrivateTrackCapability.IsNativeSetup;
        private bool TryStraightCorridor(CircuitCar car,ref RacerAiManager.DriveTarget target,Vector2 position,Vector2 heading,Vector2 motion)
        {
            using(AiRuntimeProfile.Measure(AiWorkStage.StraightCorridor))return TryStraightCorridorCore(car,ref target,position,heading,motion);
        }
        private bool TryStraightCorridorCore(CircuitCar car,ref RacerAiManager.DriveTarget target,Vector2 position,Vector2 heading,Vector2 motion)
        {
            if(TrafficTime>=car.NextCorridorCheck)
            {
                car.NextCorridorCheck=TrafficTime+.2f;car.CorridorCached=false;
                var beginLocal=new Point3(position.x-car.Origin.x,0,position.y-car.Origin.z);
                // Qualify the native continuous lookahead only. Jumping to a
                // distant exit produced slower laps and grass excursions in
                // the human comparison; do not replace the steering target.
                for(int candidate=0;candidate<1;candidate++)
                {
                    var end=target.targetThrottlePosition;var exitForward=target.targetThrottleForward;
                    var endLocal=new Point3(end.x-car.Origin.x,0,end.y-car.Origin.z);
                    car.CorridorReason="lookahead length or alignment";
                    var delta=end-position;float length=delta.magnitude;if(length<8||length>45)continue;
                    var direction=delta/length;if(Vector2.Dot(direction,heading)<.98f||Vector2.Dot(direction,exitForward)<.98f
                        ||Vector2.Dot(direction,motion)<.995f)continue;
                    car.CorridorReason="checkpoint order";if(!car.Plan.CanStraighten(beginLocal,endLocal))continue;
                    var footprint=Shape(car.Car);
                    car.CorridorReason="full body road clearance";if(!car.TrafficLines[1].StraightCorridor(beginLocal,endLocal,footprint.halfWidth,footprint.halfLength))continue;
                    var body=car.Car.cachedRigidbody;float height=body.position.y;
                    var centre=new Vector3((position.x+end.x)*.5f,height,(position.y+end.y)*.5f);
                    var box=new Vector3(footprint.halfWidth+.35f,1,footprint.halfLength+length*.5f+.35f);
                    foreach(var collider in Physics.OverlapBox(centre,box,Quaternion.LookRotation(new Vector3(direction.x,0,direction.y)),~0,QueryTriggerInteraction.Collide))
                    {
                        if(collider.attachedRigidbody==body)continue;
                        if(collider.isTrigger)
                        {if(collider.GetComponent<PenaltyTrigger>()!=null||collider.GetComponents<MonoBehaviour>().Any(b=>b!=null&&b.GetType().Name.IndexOf("Penalty",StringComparison.Ordinal)>=0)){car.CorridorReason="penalty trigger";return false;}continue;}
                        if(collider.GetComponent<DrivingSurfaceMaterialComponent>()==null){car.CorridorReason="solid obstacle: "+collider.name;return false;}
                    }
                    float cap=car.StraightReferenceSpeed;
                    if(car.AuthoredCaps!=null)
                        for(int i=0;i<=16;i++)
                        {float t=i/16f;cap=Mathf.Min(cap,car.AuthoredCaps.Project(new Point3(beginLocal.x+(endLocal.x-beginLocal.x)*t,0,beginLocal.z+(endLocal.z-beginLocal.z)*t)).maximumSpeed);}
                    float exit=car.ConservativePlan.Target(endLocal,car.Settings.brakingMargin);
                    cap=Mathf.Min(cap,Mathf.Sqrt(exit*exit+2*car.Settings.brakingDeceleration*length));
                    car.CorridorSpeedLimit=cap;car.CorridorEnd=end;car.CorridorCached=true;car.CorridorReason="clear";
                    break;
                }
            }
            if(!car.CorridorCached)return false;
            var remaining=car.CorridorEnd-position;
            if(remaining.magnitude<5||Vector2.Dot(remaining.normalized,heading)<.98f)return false;
            return true;
        }
        private const float ForwardSweepDistance=2;

        private float ForwardClearance(CircuitCar car,out bool vehiclesOnly)
        {
            using(AiRuntimeProfile.Measure(AiWorkStage.ForwardSweep))return ForwardClearanceCore(car,out vehiclesOnly);
        }
        private float ForwardClearanceCore(CircuitCar car,out bool vehiclesOnly)
        {
            vehiclesOnly = true;
            var automobile = car.Car;
            var body = automobile.cachedRigidbody;
            var direction = car.DedicatedPose ? body.rotation * Vector3.forward : automobile.cachedTransform.forward;
            direction.y = 0;
            direction.Normalize();
            int ghostingLayer = RacingSystemsConfig.Instance.ghostingLayer;
            float distance = ForwardSweepDistance;
            List<Collider> inactiveTouches = null;
            var touches = car.ContactMonitor.Touches;
            foreach (var pair in touches)
            {
                var collider = pair.Key;
                if (!IsActiveCollider(collider))
                {
                    // Deactivation or destruction can omit a collision exit.
                    if (inactiveTouches == null) inactiveTouches = new List<Collider>();
                    inactiveTouches.Add(collider);
                    continue;
                }
                if (!CanBlockForward(collider, body, ghostingLayer)) continue;
                foreach (var point in pair.Value)
                {
                    if (Vector3.Dot(direction, point.normal) < -.05f && !IsGroundContact(collider, point.normal))
                    {
                        distance = 0;
                        if (collider.GetComponentInParent<AutomobilePipeline>() == null) vehiclesOnly = false;
                        break;
                    }
                }
            }
            if (inactiveTouches != null)
                foreach (var collider in inactiveTouches) touches.Remove(collider);
            // Don't allocate a hit array for an empty road. If a vehicle, ground
            // or ghost masks another hit, still check every collider behind it.
            if (!body.SweepTest(direction, out var nearest, ForwardSweepDistance, QueryTriggerInteraction.Ignore)) return distance;
            if (IsActiveCollider(nearest.collider) && CanBlockForward(nearest.collider, body, ghostingLayer)
                && !IsGroundContact(nearest.collider, nearest.normal)
                && nearest.collider.GetComponentInParent<AutomobilePipeline>() == null)
            {
                vehiclesOnly = false;
                return Mathf.Min(distance, nearest.distance);
            }
            foreach (var hit in body.SweepTestAll(direction, ForwardSweepDistance, QueryTriggerInteraction.Ignore))
            {
                var collider = hit.collider;
                if (!IsActiveCollider(collider) || !CanBlockForward(collider, body, ghostingLayer)
                    || IsGroundContact(collider, hit.normal)) continue;
                distance = Mathf.Min(distance, hit.distance);
                if (collider.GetComponentInParent<AutomobilePipeline>() == null) vehiclesOnly = false;
            }
            return distance;
        }
        private static bool IsActiveCollider(Collider collider)
        { return collider != null && collider.enabled && collider.gameObject.activeInHierarchy; }
        private static bool CanBlockForward(Collider collider, Rigidbody body, int ghostingLayer)
        { return !collider.isTrigger && collider.attachedRigidbody != body && collider.gameObject.layer != ghostingLayer; }
        private static bool IsGroundContact(Collider collider, Vector3 normal)
        { return normal.y > .7f && collider.GetComponent<DrivingSurfaceMaterialComponent>() != null; }
        private static void InitializeTraffic(CircuitCar car,ValidatedTrackPackage package,NativeAiLine manualLine)
        {
            ValidatedTrackPackage active;ProofSceneGeometry geometry;
            if(!CatalogueExperimentPlugin.TryGetActiveAiGeometry(out active,out geometry)||!ReferenceEquals(active,package))
                throw new InvalidOperationException("Traffic routes require the active validated scene.");
            car.TrafficState.holdPassingSideInOnlineTraffic=car.DedicatedPose;
            car.TrafficState.easeAlongsidePush=car.TrafficState.holdPassingSideInOnlineTraffic;
            car.TrafficLines=car.LearnedTrafficLines??(manualLine==null
                ?(NativeAiLine[])NativePrivateAiRoutes.TrafficLines(package,geometry,car.Settings).Clone()
                :NativePrivateAiRoutes.ManualTrafficLines(manualLine,geometry.WorldOrigin,car.Settings,car.PassingPlan,false));
            car.MarkedPassing=manualLine!=null && car.ManualSetup.lineKnots.Any(k=>k.passingArea);
            if(car.MarkedPassing)
            {
                var main=car.TrafficLines[1];
                var shape=instance.Shape(car.Car);
                car.TrafficLines=new NativeAiLine[]{null,main,null};
                foreach(int side in new[]{-1,1})
                {
                    try {car.TrafficLines[side+1]=main.MarkedLane(car.ManualSetup,car.Settings,side,shape.halfWidth,shape.halfLength);}
                    catch(Exception error) when(error is ArgumentException || error is InvalidOperationException)
                    {Debug.LogWarning("CSE marked passing route unavailable: side="+side+"; "+error.Message);}
                }
            }
            car.TrafficPlans=new AiRacePlan[3];
            float spare=float.MaxValue;
            for(int i=0;i<car.TrafficLines.Length;i++)
            {
                var route=car.TrafficLines[i];if(route==null)continue;
                try{float radius=route.CheckVehicle(car.Car,i!=1);car.NativePathRadius=Mathf.Max(car.NativePathRadius,radius);spare=Mathf.Min(spare,route.AlignedFootprintClearance.HasValue?(float)route.AlignedFootprintClearance.Value-.25f:(float)route.MinimumClearance-radius-.25f);car.TrafficLaneMask|=1<<i;
                    car.TrafficPlans[i]=i==1?car.Plan:route.RacePlan(car.Settings,car.PlanningCeiling,AiRacePlan.Superstar);}
                catch(InvalidOperationException error){if(i==1)throw;Debug.LogWarning("CSE passing vehicle clearance rejected: lane="+(i-1)+"; "+error.Message);car.TrafficLines[i]=null;}
            }
            if(package.Data.cautionAreas?.Length>0)
            {
                car.CautionMap=new CircuitCautionMap(package.Data.centreline);
                var main=car.TrafficLines[1];
                var shape=instance.Shape(car.Car);
                car.CautionLines=new NativeAiLine[]{null,main,null};
                car.CautionPlans=new AiRacePlan[]{null,car.Plan,null};
                car.UsualLines=car.TrafficLines;car.UsualPlans=car.TrafficPlans;car.UsualMask=car.TrafficLaneMask;
                foreach(int side in MarkedPassingSides)
                {
                    try
                    {
                        var line=main.MarkedLane(null,car.Settings,side,shape.halfWidth,shape.halfLength,car.CautionMap);
                        if(line==null)continue;
                        line.CheckVehicle(car.Car,true);
                        car.CautionPlans[side+1]=line.RacePlan(car.Settings,car.PlanningCeiling,AiRacePlan.Superstar);
                        car.CautionLines[side+1]=line;
                        car.CautionMask|=1<<(side+1);
                    }
                    catch(Exception error) when(error is ArgumentException || error is InvalidOperationException)
                    {Debug.LogWarning("CSE caution route unavailable: side="+side+"; "+error.Message);}
                }
            }
            car.NormalMaximum=car.Car.aiSettings.targetSpeed;car.NormalMinimum=car.Control.throttleLowTargetSpeed;
            car.NormalBlockedMask=car.Control.blockedObjectsLayerMask.value;
            // The original avoidance is a short-range correction around a
            // committed road-safe passing route, rather than a 3-unit weave.
            car.Control.steerAvoidanceOffset=Mathf.Sign(car.Control.steerAvoidanceOffset)*Mathf.Min(.5f,Mathf.Max(0,spare));
            car.NormalAvoidance=car.Control.steerAvoidanceOffset;
            car.NormalBrakeClose=car.Control.brakeRadarCloseAngle;car.NormalBrakeFar=car.Control.brakeRadarFarAngle;
            car.DefensiveLines=car.LearnedDefensiveLines??(manualLine==null
                ?(NativeAiLine[])NativePrivateAiRoutes.DefensiveLines(package,geometry,car.Settings).Clone()
                :NativePrivateAiRoutes.ManualTrafficLines(manualLine,geometry.WorldOrigin,car.Settings,car.PassingPlan,true));
            car.DefensivePlans=new AiRacePlan[3];
            for(int i=0;i<car.DefensiveLines.Length;i++)
            {
                var route=car.DefensiveLines[i];if(route==null)continue;
                try
                {
                    route.CheckVehicle(car.Car,i!=1);car.DefensiveLaneMask|=1<<i;
                    // The inside route's own curvature supplies its lower corner
                    // ceiling; do not apply the extra passing-route margin.
                    car.DefensivePlans[i]=i==1?car.Plan:route.RacePlan(car.Settings,car.PlanningCeiling,AiRacePlan.Superstar);
                }
                catch(InvalidOperationException error){if(i==1)throw;Debug.LogWarning("CSE defensive vehicle clearance rejected: lane="+(i-1)+"; "+error.Message);car.DefensiveLines[i]=null;}
            }
        }
        private TrafficShape Shape(AutomobilePipeline car)
        {
            TrafficShape shape;if(trafficShapes.TryGetValue(car,out shape))return shape;
            var root=car.cachedTransform;
            float low=float.MaxValue,high=float.MinValue;
            foreach(var collider in car.GetComponentsInChildren<Collider>(true).Where(c=>c.enabled&&!c.isTrigger&&c.gameObject.activeInHierarchy))
            {
                // A world-aligned bounding box projected back into the car
                // grows on diagonal grids. Transform the actual local hull.
                Vector3 center, size;
                var local = collider.transform;
                if (collider is BoxCollider box) { center = box.center; size = box.size * .5f; }
                else if (collider is MeshCollider mesh && mesh.sharedMesh != null)
                {
                    var bounds = mesh.sharedMesh.bounds;
                    center = bounds.center;
                    size = bounds.extents;
                }
                else if (collider is SphereCollider || collider is CapsuleCollider)
                {
                    // A swept sphere has a round end independent of shape yaw.
                    var scale = local.lossyScale;
                    var capsule = collider as CapsuleCollider;
                    float radius;
                    Vector3 segment;
                    if (capsule != null)
                    {
                        int axis = capsule.direction;
                        radius = capsule.radius * Mathf.Max(Mathf.Abs(scale[(axis+1)%3]), Mathf.Abs(scale[(axis+2)%3]));
                        segment = Vector3.zero;
                        segment[axis] = Mathf.Max(0, capsule.height * .5f * Mathf.Abs(scale[axis]) - radius);
                        segment = root.InverseTransformVector(local.TransformDirection(segment));
                        center = root.InverseTransformPoint(local.TransformPoint(capsule.center));
                    }
                    else
                    {
                        var sphere = (SphereCollider)collider;
                        radius = sphere.radius * Mathf.Max(Mathf.Abs(scale.x), Mathf.Max(Mathf.Abs(scale.y), Mathf.Abs(scale.z)));
                        segment = Vector3.zero;
                        center = root.InverseTransformPoint(local.TransformPoint(sphere.center));
                    }
                    size = Vector3.zero;
                    for (int axis=0; axis<3; axis++)
                        size[axis] = Mathf.Abs(segment[axis]) + radius / Mathf.Max(.0001f, Mathf.Abs(root.lossyScale[axis]));
                    local = root;
                }
                else { center = collider.bounds.center; size = collider.bounds.extents; local = null; }
                for(int x=-1;x<=1;x+=2)for(int y=-1;y<=1;y+=2)for(int z=-1;z<=1;z+=2)
                {
                    var point=center+Vector3.Scale(size,new Vector3(x,y,z));
                    if (local != root) point = root.InverseTransformPoint(local == null ? point : local.TransformPoint(point));
                    shape.halfWidth=Mathf.Max(shape.halfWidth,Mathf.Abs(point.x));shape.halfLength=Mathf.Max(shape.halfLength,Mathf.Abs(point.z));
                    shape.halfHeight=Mathf.Max(shape.halfHeight,Mathf.Abs(point.y));
                    low=Mathf.Min(low,point.y);high=Mathf.Max(high,point.y);
                }
            }
            shape.halfWidth=Mathf.Max(.25f,shape.halfWidth*Mathf.Abs(root.lossyScale.x));shape.halfLength=Mathf.Max(.5f,shape.halfLength*Mathf.Abs(root.lossyScale.z));
            shape.halfHeight=Mathf.Max(.25f,shape.halfHeight*Mathf.Abs(root.lossyScale.y));
            shape.height=high>=low?(high-low)*Mathf.Abs(root.lossyScale.y):0;
            trafficShapes.Add(car,shape);return shape;
        }
        private void UpdateMantraSoloLine(CircuitCar car,AiTrafficVehicle own,AiTrafficVehicle[] vehicles,bool liveRace)
        {
            if(car.MantraSoloLine==null)return;
            float progress=car.CourseProgress();
            int sectionIndex=-1;
            if(liveRace)
                for(int i=0;i<car.MantraSoloSections.Length;i++)
                {
                    var section=car.MantraSoloSections[i];
                    if(progress>=section.Start&&progress<section.End){sectionIndex=i;break;}
                }
            if(sectionIndex!=car.MantraSoloSectionIndex)
            {
                car.MantraSoloActive=false;
                car.MantraSoloConsidered=false;
                car.MantraSoloRetried=false;
                car.MantraSoloRetryAfter=null;
                car.MantraSoloDecision=null;
                car.MantraSoloSectionIndex=sectionIndex;
            }
            if(sectionIndex<0)return;
            var plan=car.MantraSoloSections[sectionIndex];
            if(car.MantraSoloActive)
            {
                // Keep the shared junction ahead. Native recovery remains free
                // to leave the path immediately.
                if(own.ghosted||car.TrafficState.reverseUntil>TrafficTime)car.MantraSoloActive=false;
                return;
            }
            if(car.MantraSoloConsidered)
            {
                if(!car.MantraSoloRetryAfter.HasValue||Time.fixedTime<=car.MantraSoloRetryAfter.Value)return;
                float delay=Time.fixedTime-car.MantraSoloRetryAfter.Value;
                car.MantraSoloRetryAfter=null;
                if(delay>Time.fixedDeltaTime+.001f||progress>plan.Start+.001f
                    ||!car.LearnedMainLine.HasSharedJoinAhead(car.MantraSoloLine,own.position,plan.Sweep))return;
                car.MantraSoloRetried=true;
            }
            car.MantraSoloConsidered=true;
            if(progress>plan.Start+.005f){car.MantraSoloDecision="missed-entry";return;}
            if(own.ghosted||!car.StartReleased||car.QueueManoeuvre)
            {car.MantraSoloDecision="start-or-recovery";return;}
            if(car.TrafficState.lane!=0||car.TrafficState.defending||!(car.ForwardSweepClearance>=ForwardSweepDistance))
            {car.MantraSoloDecision="lane-or-forward-probe";return;}
            if(own.forwardSpeed<plan.MinimumSpeed||Mathf.Abs(own.lateral)>plan.MaximumLateral)
            {car.MantraSoloDecision="speed-or-alignment";return;}
            if(plan.Sweep>0)
            {
                var heading=new Vector2(own.forward.x,own.forward.z);
                var velocity=new Vector2(own.velocity.x,own.velocity.z);
                var motion=velocity.normalized;
                if(Vector2.Dot(heading,motion)<.90f||!ControlPatch.MantraCorridorClear(car,velocity.magnitude,heading,motion,plan.Sweep))
                {car.MantraSoloDecision="entry-footprint";return;}
            }

            // Only enter when the shared route snapshot leaves room to finish
            // the branch. Keep native following, wall and recovery logic live.
            float ownRoadSpeed=own.velocity.x*own.roadForward.x+own.velocity.z*own.roadForward.z;
            foreach(var other in vehicles)
            {
                if(other.id<0||other.id==own.id||other.ghosted)continue;
                float dx=other.position.x-own.position.x,dz=other.position.z-own.position.z;
                if(dx*dx+dz*dz<15*15)
                {car.MantraSoloDecision="near-racer";return;}
                float gap=other.routeDistance-own.routeDistance;
                if(gap>own.routeLength*.5f)gap-=own.routeLength;
                if(gap< -own.routeLength*.5f)gap+=own.routeLength;
                float otherRoadSpeed=other.velocity.x*other.roadForward.x+other.velocity.z*other.roadForward.z;
                float closing=Mathf.Max(0,Mathf.Sign(gap)*(ownRoadSpeed-otherRoadSpeed));
                float projectedGap=Mathf.Abs(gap)-plan.Horizon*closing;
                if(projectedGap<10)
                {
                    car.MantraSoloDecision="projected-traffic";car.MantraSoloProjectedGap=projectedGap;
                    if(!car.MantraSoloRetried&&benchmark?.mantraSoloRetrySection==sectionIndex)
                        car.MantraSoloRetryAfter=Time.fixedTime;
                    return;
                }
            }
            car.MantraSoloDecision="qualified";
            car.MantraSoloActive=true;
        }
        private void UpdateTraffic(RacerAiManager manager)
        {
            CircuitCar reference=null;
            for(int i=0;i<manager.GetNumAi();i++){reference=Find(manager,i);if(reference!=null)break;}
            if(reference==null)return;
            long snapshotStarted=AiRuntimeProfile.Begin();
            int managedCount=manager.GetNumAi();
            var automobiles = trafficAutomobiles;
            automobiles.Clear();
            for (int i = 0; i < managedCount; i++) automobiles.Add(manager.GetAutomobile(i));
            // A human who has disabled drive assist can be absent from the AI
            // manager. Include every live racer so defending also sees players.
            unmanagedTraffic.Clear();
            foreach (var pair in RacingTeamIDComponent.AutomobileRegistry)
                if (pair.Value != null && pair.Value.gameObject.activeInHierarchy && pair.Value.cachedRigidbody != null
                    && !automobiles.Contains(pair.Value)) unmanagedTraffic.Add(pair);
            if (unmanagedTraffic.Count > 1) unmanagedTraffic.Sort(TrafficTeamOrder);
            foreach (var pair in unmanagedTraffic)
                if (!automobiles.Contains(pair.Value)) automobiles.Add(pair.Value);
            unmanagedTraffic.Clear();

            // Decisions see exactly this tick's roster, including native indices.
            // The planner consumes the array synchronously and does not retain it.
            if (trafficVehicles.Length != automobiles.Count) trafficVehicles = new AiTrafficVehicle[automobiles.Count];
            var vehicles = trafficVehicles;
            bool onlineTraffic = reference.DedicatedPose;
            for(int i=0;i<vehicles.Length;i++)
            {
                var automobile=automobiles[i];if(automobile==null){vehicles[i]=new AiTrafficVehicle{id=-1};continue;}
                var body = automobile.cachedRigidbody;
                var motion = body.velocity;
                Vector2 position,heading;float speed,forwardSpeed;
                if(i<managedCount&&!onlineTraffic)
                {
                    var vectors=manager.GetAutomobileVectors2d(i);var velocity=manager.GetAutomobileVelocities(i);
                    position=vectors.position;heading=vectors.forward;speed=velocity.speed;forwardSpeed=velocity.forwardSpeed;
                }
                else
                {
                    // The dedicated server advances physics and adopts snapshots
                    // manually. Rank traffic using the same body poses as its hull
                    // sweeps, including human cars outside the native AI roster.
                    var p=onlineTraffic?body.position:automobile.cachedTransform.position;
                    var f=onlineTraffic?body.rotation*Vector3.forward:automobile.cachedTransform.forward;
                    position=new Vector2(p.x,p.z);heading=new Vector2(f.x,f.z).normalized;
                    speed=new Vector2(motion.x,motion.z).magnitude;forwardSpeed=motion.x*heading.x+motion.z*heading.y;
                }
                var point=new Point3(position.x-reference.Origin.x,0,position.y-reference.Origin.z);
                var shape=Shape(automobile);var owned=i<managedCount?Find(manager,i):null;
                if(owned?.CautionMap!=null)owned.UpdateCautionRoutes(point);
                Point3 roadForward;float lateral,distance;reference.Plan.RoadFrame(point,out roadForward,out lateral,out distance);
                bool defending=owned!=null&&owned.TrafficState.defending;
                float laneWeight=defending?1:(owned??reference).PassingWeight(point,owned?.TrafficState.lane??0,Mathf.Max(15,speed));
                float spacing=(defending?AiTrafficPlanner.DefensiveLaneOffset:AiTrafficPlanner.LaneOffset)*(owned?.Settings.trafficLaneScale??1);
                reference.Plan.CornerAhead(point,Mathf.Max(35,speed*2.5f),out int insideLane,out float cornerDistance);
                vehicles[i]=new AiTrafficVehicle{id=i,position=point,forward=new Point3(heading.x,0,heading.y),
                    hasVelocity=true,velocity=new Point3(motion.x,0,motion.z),
                    roadForward=roadForward,speed=speed,forwardSpeed=forwardSpeed,lateral=lateral,routeDistance=distance,routeLength=reference.Plan.Length,halfWidth=shape.halfWidth,halfLength=shape.halfLength,
                    preferredSpeed=owned==null?speed:Mathf.Min(owned.NormalMaximum,owned.Plan.Target(point,
                        owned.Settings.BrakingMarginAt(owned.HasRegionalBrakingMargin?owned.CourseProgress():float.NaN))),
                    inSlipstream=InSlipstream(automobile),
                    ghosted=automobile.gameObject.layer==RacingSystemsConfig.Instance.ghostingLayer,
                    hasIntentOffset=owned!=null,laneWeight=laneWeight,laneSpacing=spacing,cornerInsideLane=insideLane,distanceToCorner=cornerDistance,defending=defending,
                    intentOffset=owned==null?lateral:owned.StartHoldActive?owned.StartLaneOffset
                        :owned.StraightCorridorClear||owned.MantraSoloActive?lateral:owned.TrafficState.lane*spacing*laneWeight,
                    intentLane=owned==null?99:owned.TrafficState.lane};
                if(owned!=null){owned.PreferredSpeed=vehicles[i].preferredSpeed;owned.UpcomingInsideLane=insideLane;owned.UpcomingCornerDistance=cornerDistance;}
            }
            automobiles.Clear();
            AiRuntimeProfile.End(AiWorkStage.TrafficSnapshot,snapshotStarted);
            long decisionsStarted=AiRuntimeProfile.Begin();
            var splines=(List<CCRSpline2D>)DrivingSplines.GetValue(manager);
            for(int i=0;i<managedCount;i++)
            {
                var car=Find(manager,i);if(car==null||manager.GetMode(i)!=RacerAiMode.Race)continue;
                var own=vehicles[i];int previous=car.TrafficState.lane;
                // Use available validated side routes in bends as well as on
                // straights. The route taper and vehicle clearance remain in force.
                bool passingZone=own.speed>=4&&own.laneWeight>.3f;
                var race=RaceManager.Instance;
                bool liveRace=race!=null&&(race.LocalStageId==RaceStageID.Racing||race.LocalStageId==RaceStageID.RaceFinalizing);
                if(!car.StartCaptured||!liveRace)
                {
                    car.Plan.RoadFrame(own.position,out _,out float gridOffset,out _);
                    car.StartCaptured=true;car.StartLaneOffset=gridOffset;car.StartRouteDistance=own.routeDistance;
                    car.StartGreenAt=TrafficTime;car.StartReleased=false;car.StartEvading=false;
                }
                float startProgress=own.routeDistance-car.StartRouteDistance;
                if(startProgress< -own.routeLength*.5f)startProgress+=own.routeLength;
                if(startProgress>own.routeLength*.5f)startProgress-=own.routeLength;
                float releaseDistance=Mathf.Min(50,own.routeLength*.25f);
                if(liveRace && !car.StartReleased && !car.StartEvading)
                {
                    bool release=vehicles.Length==1 || startProgress>=releaseDistance;
                    // A starting column is an offset from the racing line, which can itself
                    // approach the road edge. Check the projected car body before holding it.
                    float reach=Mathf.Min(releaseDistance-Mathf.Max(0,startProgress),Mathf.Clamp(own.speed,16,32));
                    for(float distance=0;!release;distance=Mathf.Min(distance+4,reach))
                    {
                        car.Plan.Ahead(own.position,distance,out var point,out var tangent,true);
                        point.x+=tangent.z*car.StartLaneOffset;point.z-=tangent.x*car.StartLaneOffset;
                        release=car.TrafficLines[1].RoadFootprintClearanceAt(point,tangent,own.halfWidth,own.halfLength)<.5;
                        if(distance>=reach)break;
                    }
                    if(release)
                    {
                        car.StartReleased=true;
                        if(car.StartHoldActive){car.TrafficState.lane=0;car.TrafficState.holdUntil=TrafficTime+.75f;}
                    }
                }
                car.StartHoldActive=liveRace&&!car.StartReleased&&!car.StartEvading;
                bool authoredStart=liveRace && car.StartKnots?.Length>=2 && !car.StartLineFinished;
                if(authoredStart){car.StartReleased=true;car.StartHoldActive=false;passingZone=false;}
                bool vehiclesOnly=false;
                float? forwardClearance=liveRace?(float?)ForwardClearance(car,out vehiclesOnly):null;
                car.ForwardSweepClearance=forwardClearance;
                car.ForwardWallBlocked=forwardClearance.HasValue&&forwardClearance.Value<ForwardSweepDistance&&!vehiclesOnly;
                UpdateMantraSoloLine(car,own,vehicles,liveRace);
                int passingMask=authoredStart||car.MantraSoloActive?2:car.TrafficLaneMask;
                if((car.MarkedPassing||car.UsingCautionRoutes) && !car.MantraSoloActive && !authoredStart)
                {
                    // Allow entry only where the side is open now and remains wide ahead.
                    // The active branch itself tapers smoothly back to the racing line.
                    car.Plan.Ahead(own.position,Mathf.Clamp(own.speed*.65f,8,24),out var ahead,out var axis);
                    // At the grid the car is accelerating and the steering target
                    // reaches the merge well before the front axle does.
                    float preview=car.StartStraight.Contains(own.position)?Mathf.Max(15,own.speed*.6f):0;
                    foreach(int side in MarkedPassingSides)
                    {
                        float weight=car.PassingWeight(own.position,side,15);
                        bool continuing=previous==side && !car.TrafficState.defending && weight>.01f;
                        // Enter a widening, validated branch during its taper when anticipating a pass.
                        float entryWeight=own.inSlipstream || car.Settings.passPullOutMetres>0 ? .15f : .8f;
                        if(!continuing && (weight<entryWeight || car.PassingWeight(ahead,side,15)<.9f))
                            passingMask &= ~(1<<(side+1));
                        else if(!continuing && car.MarkedPassing && !car.UsingCautionRoutes && own.speed>=8 &&
                            (passingMask&(1<<(side+1)))!=0 && !car.TrafficLines[side+1].SustainedOpening(own.position,own.speed,preview))
                            own.shortPassingMask |= 1<<(side+1);
                    }
                    passingZone=own.speed>=4 && (passingMask&5)!=0;
                }
                int defendingMask=liveRace&&!authoredStart&&(!car.InCautionArea||car.TrafficState.defending)&&!car.MantraSoloActive&&!car.Settings.disableDefensiveLine?car.DefensiveLaneMask:0;
                if(defendingMask!=0&&car.Settings.defensiveLaneExclusions?.Length>0)
                    defendingMask=car.Settings.DefensiveLaneMaskAt(car.CourseProgress(),defendingMask);
                car.ActiveDefensiveLaneMask=defendingMask;
                bool recovering=liveRace && (car.ForwardWallBlocked || own.speed<1 && forwardClearance<=.25f
                    || car.QueueManoeuvre && own.speed<4 && forwardClearance<.5f);
                if(!recovering)car.QueueManoeuvre=false;
                car.Traffic=AiTrafficPlanner.Decide(TrafficTime,own,vehicles,passingMask,car.TrafficState,car.Settings.brakingDeceleration,car.Settings.trafficCaution,
                    recovering,car.RoadHalfWidth,passingZone,!car.QueueManoeuvre,forwardClearance,car.Settings.ResolvedTrafficAggression,vehiclesOnly,
                    car.StartHoldActive?(float?)car.StartLaneOffset:null,TrafficTime-car.StartGreenAt>1.25f,defendingMask,car.InCautionArea,car.MarkedPassing||car.UsingCautionRoutes,car.Settings.passPullOutMetres);
                car.ForecastTrafficLimit=car.Traffic.speedLimit;
                car.Traffic=AiTrafficPlanner.RacingPedals(car.Traffic,recovering);
                if(car.StartHoldActive&&!car.Traffic.holdGridLane){car.StartEvading=true;car.StartHoldActive=false;}
                if(car.Traffic.creep||car.Traffic.reverse||car.Traffic.aligning)car.QueueManoeuvre=true;
                if(car.Traffic.pushTraffic)car.QueueManoeuvre=false;
                float laneSpacing=(car.Traffic.defending?AiTrafficPlanner.DefensiveLaneOffset:AiTrafficPlanner.LaneOffset)*car.Settings.trafficLaneScale;
                float routeWeight=car.Traffic.defending?1:car.PassingWeight(own.position,car.Traffic.lane,15);
                float desired=car.Traffic.holdGridLane?car.Traffic.gridLaneOffset:car.Traffic.lane*laneSpacing*routeWeight;
                var motion=manager.GetAutomobileVelocities(i).motionDirection2D;
                if(car.QueueManoeuvre&&!car.Traffic.reverse&&Mathf.Abs(own.lateral-desired)<.3f
                    &&own.forward.x*own.roadForward.x+own.forward.z*own.roadForward.z>.995f
                    &&motion.x*own.roadForward.x+motion.y*own.roadForward.z>.995f)car.QueueManoeuvre=false;
                vehicles[i].intentLane=car.Traffic.lane;
                vehicles[i].intentOffset=car.MantraSoloActive?own.lateral:desired;
                vehicles[i].laneWeight=routeWeight;vehicles[i].laneSpacing=laneSpacing;vehicles[i].defending=car.Traffic.defending;
                splines[i]=car.MantraSoloActive?car.MantraSoloLine.Spline
                    :(car.Traffic.defending?car.DefensiveLines:car.TrafficLines)[car.Traffic.lane+1].Spline;
                // A stopped racer is a queue, not a static obstruction that
                // should trigger the native timed reverse manoeuvre.
                car.Control.blockedObjectsLayerMask=car.NormalBlockedMask;
                if(previous!=car.Traffic.lane)car.LaneChanged(car.Traffic.lane);
            }
            AiRuntimeProfile.End(AiWorkStage.TrafficDecisions,decisionsStarted);
        }
    }
}
