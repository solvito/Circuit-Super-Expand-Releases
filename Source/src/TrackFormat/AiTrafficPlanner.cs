using System;

namespace CircuitSuperExpand.TrackFormat
{
    public struct AiTrafficVehicle
    {
        public int id, intentLane;
        public Point3 position, forward;
        public Point3 roadForward;
        public Point3 velocity;
        public bool hasVelocity;
        public float speed, forwardSpeed, preferredSpeed, lateral, halfWidth, halfLength,routeDistance,routeLength;
        public bool ghosted;
        public bool inSlipstream;
        public bool defending;
        public bool hasIntentOffset;
        public float intentOffset,laneWeight;
        public float laneSpacing,distanceToCorner;
        public int shortPassingMask;
        public int cornerInsideLane;
    }
    public sealed class AiTrafficState
    {
        public int lane;
        public int passingTarget=-1;
        public float passingUntil;
        public float holdUntil;
        public float reverseUntil,clearUntil,nextReverseAt;
        public bool defending,defenseTurnSeen;
        public float defenseUntil;
        public bool holdPassingSideInOnlineTraffic;
        public bool easeAlongsidePush;
    }
    public struct AiTrafficDecision
    {
        public int lane, lead;
        public float speedLimit;
        public bool rearClear;
        public bool reverse;
        public bool creep;
        public bool parallelCreep;
        public bool aligning;
        public bool nudge;
        public bool holdGridLane;
        public float gridLaneOffset;
        public bool defending;
        public bool blockedByDefender;
        public bool cornerFollowing;
        public bool cornerTraffic;
        public bool cornerContact;
        public bool pushTraffic;
        public float alongsideSteeringOffset;
    }
    // Selects a validated native spline and a longitudinal ceiling. Native PID,
    // radars, reversing, car physics and network ownership remain authoritative.
    public static class AiTrafficPlanner
    {
        // Follow one continuous opening, including across start/finish. A second
        // passing area beyond a pinch cannot extend the first one's usable length.
        public static bool SustainedOpening(float[] weights,float[] lengths,int segment,float fraction,float speed,float preview=0)
        {
            float remaining=speed*1.2f+preview;
            float width=weights[segment]+fraction*(weights[(segment+1)%weights.Length]-weights[segment]);
            for(int n=0;n<weights.Length;n++)
            {
                int next=(segment+1)%weights.Length;
                float distance=lengths[segment]*(1-fraction);
                if(distance>remaining)
                    return width+(weights[next]-width)*remaining/distance>=.9f;
                if(weights[next]<.9f && weights[next]<width)return false;
                remaining-=distance;
                width=weights[next];
                fraction=0;
                segment=next;
            }
            return width>=.9f;
        }

        // At racing speed a nearby car is an overtaking target, not a reason
        // to reduce the circuit speed plan. Keep low-speed queue recovery.
        public static AiTrafficDecision RacingPedals(AiTrafficDecision traffic,bool recovering)
        {
            if(recovering)return traffic;
            // The gap forecast chooses a route. Only a physical obstruction can take over the pedals.
            traffic.speedLimit=100;
            traffic.blockedByDefender=traffic.cornerFollowing=traffic.cornerTraffic=false;
            traffic.nudge=traffic.pushTraffic=traffic.reverse=traffic.creep=traffic.parallelCreep=traffic.aligning=false;
            return traffic;
        }

        public static float ArcadeSpeedLimit(float speed, float trafficLimit,bool preserveFollowing=false)
        { return speed >= 4&&!preserveFollowing ? 100 : trafficLimit; }
        public const float LaneOffset=2.8f;
        public const float DefensiveLaneOffset=1.4f;
        private static float LaneSpacing(AiTrafficVehicle own)
        {return own.laneSpacing>0?own.laneSpacing:LaneOffset;}
        private static Point3 Axis(AiTrafficVehicle own)
        {return own.roadForward.x*own.roadForward.x+own.roadForward.z*own.roadForward.z>.5f?own.roadForward:own.forward;}
        private static Point3 Velocity(AiTrafficVehicle car)
        {return car.hasVelocity?car.velocity:new Point3(car.forward.x*car.forwardSpeed,0,car.forward.z*car.forwardSpeed);}
        private static float RoadSpeed(AiTrafficVehicle car,Point3 axis)
        {var velocity=Velocity(car);return velocity.x*axis.x+velocity.z*axis.z;}
        private static float ProjectedLength(AiTrafficVehicle vehicle,Point3 axis)
        {return vehicle.halfLength*Math.Abs(vehicle.forward.x*axis.x+vehicle.forward.z*axis.z)
            +vehicle.halfWidth*Math.Abs(vehicle.forward.x*axis.z-vehicle.forward.z*axis.x);}
        private static float ProjectedWidth(AiTrafficVehicle vehicle,Point3 axis)
        {return vehicle.halfWidth*Math.Abs(vehicle.forward.x*axis.x+vehicle.forward.z*axis.z)
            +vehicle.halfLength*Math.Abs(vehicle.forward.x*axis.z-vehicle.forward.z*axis.x);}
        private static float Along(AiTrafficVehicle own,AiTrafficVehicle other)
        {var axis=Axis(own);return (other.position.x-own.position.x)*axis.x+(other.position.z-own.position.z)*axis.z;}
        private static float ProgressGap(AiTrafficVehicle own,AiTrafficVehicle other,float along)
        {
            if(own.routeLength<=0||Math.Abs(own.routeLength-other.routeLength)>.1f)return along;
            float gap=other.routeDistance-own.routeDistance;
            if(gap>own.routeLength*.5f)gap-=own.routeLength;
            if(gap< -own.routeLength*.5f)gap+=own.routeLength;
            return gap;
        }
        private static bool Near(AiTrafficVehicle own,AiTrafficVehicle other,float range=40)
        {
            if(other.ghosted)return false;
            float x=own.position.x-other.position.x,z=own.position.z-other.position.z;
            float arc=Math.Abs(own.routeDistance-other.routeDistance);
            if(own.routeLength>0&&Math.Min(arc,own.routeLength-arc)>range+5)return false;
            return x*x+z*z<range*range;
        }
        private static float Across(AiTrafficVehicle own,AiTrafficVehicle other)
        {var axis=Axis(own);return (other.position.x-own.position.x)*axis.z-(other.position.z-own.position.z)*axis.x;}
        private static float CollisionDistance(AiTrafficVehicle own,AiTrafficVehicle other)
        {
            float enter=0,leave=float.MaxValue;
            for (int i = 0; i < 4; i++)
            {
                var direction = i < 2 ? own.forward : other.forward;
                var axis = (i & 1) == 0 ? direction : new Point3(direction.z,0,-direction.x);
                float center=(other.position.x-own.position.x)*axis.x+(other.position.z-own.position.z)*axis.z;
                float radius=ProjectedLength(own,axis)+ProjectedLength(other,axis)+.075f;
                float movement=own.forward.x*axis.x+own.forward.z*axis.z;
                if(Math.Abs(movement)<.0001f){if(Math.Abs(center)>radius)return float.MaxValue;continue;}
                float a=(center-radius)/movement,b=(center+radius)/movement;
                enter=Math.Max(enter,Math.Min(a,b));leave=Math.Min(leave,Math.Max(a,b));
                if(leave<enter)return float.MaxValue;
            }
            return leave<0?float.MaxValue:enter;
        }
        private static bool Free(int lane,AiTrafficVehicle own,AiTrafficVehicle[] all,float deceleration,float caution,float aggression=0)
        {
            float target=lane*LaneSpacing(own)*(own.hasIntentOffset?own.laneWeight:1);var axis=Axis(own);
            float ownRoadSpeed=RoadSpeed(own,axis);
            float approachSpeed=Math.Max(ownRoadSpeed,own.preferredSpeed);
            // A walking queue cannot instantly attain its unimpeded top speed.
            // Let it join behind a moving car; the reserved-route following cap
            // still governs acceleration and braking. Moving-car forecasts stay full.
            if(own.speed<4)approachSpeed=Math.Min(approachSpeed,Math.Max(0,ownRoadSpeed)+5);
            foreach(var other in all)
            {
                float heading=axis.x*other.forward.x+axis.z*other.forward.z;
                float otherRoadSpeed=RoadSpeed(other,axis);
                float closing=Math.Max(0,approachSpeed-otherRoadSpeed);
                float frontWindow=Math.Max(own.speed<4?6:9,approachSpeed*.4f*Math.Max(1,caution)+closing*closing*Math.Max(1,caution)/(2*Math.Min(8,deceleration))
                    +ProjectedLength(own,axis)+ProjectedLength(other,axis));
                float sensingRange=Math.Max(Math.Max(40,(own.speed+other.speed)*1.5f+own.halfLength+other.halfLength+5),frontWindow+5);
                bool stoppedAhead=other.speed<.5f&&heading>.5f;
                if(stoppedAhead){frontWindow=Math.Max(frontWindow,approachSpeed*3+own.halfLength+other.halfLength);sensingRange=Math.Max(sensingRange,frontWindow+5);}
                if(other.id<0||other.id==own.id||!Near(own,other,sensingRange))continue;
                float along=Along(own,other);
                float longitudinal=along<0?Math.Max(9,Math.Max(0,otherRoadSpeed-ownRoadSpeed)*1.5f+own.halfLength+other.halfLength+3)
                    :frontWindow;
                if(aggression>.5f&&own.speed<8)
                    longitudinal=ProjectedLength(own,axis)+ProjectedLength(other,axis)+.15f
                        +Math.Max(0,along<0?otherRoadSpeed-ownRoadSpeed:ownRoadSpeed-otherRoadSpeed)*.35f;
                else if(aggression>.5f&&other.speed>=4)
                    // Moving arcade traffic needs body room plus relative
                    // closing room, not a full absolute-speed braking reserve.
                    // The latter rejected a 15 m gap at matched race speed,
                    // sending an unfinished pass across the track again.
                    longitudinal=ProjectedLength(own,axis)+ProjectedLength(other,axis)+.5f
                        +Math.Max(0,along<0?otherRoadSpeed-ownRoadSpeed:approachSpeed-otherRoadSpeed)*.65f;
                if(Math.Abs(along)>longitudinal)continue;
                float clearance=own.halfWidth+ProjectedWidth(other,axis)+.3f-.25f*aggression;
                float across=Across(own,other);if(Math.Abs(across)>6+clearance)continue;
                float otherTarget=other.hasIntentOffset?other.intentOffset:other.intentLane*LaneOffset;
                // A stopped rear car requesting a cross-road move must yield
                // to the car ahead and closer to that corridor. Its actual body still
                // reserves space; only the unfulfilled distant intent yields.
                bool yieldingRearIntent=own.speed<4&&other.speed<.5f&&along<0
                    &&Math.Abs(target-own.lateral)+.5f<Math.Abs(target-(own.lateral+across))
                    &&other.hasIntentOffset&&Math.Abs(otherTarget-(own.lateral+across))>clearance;
                if(Math.Abs(own.lateral+across-target)<clearance
                    ||aggression<.5f&&!yieldingRearIntent&&heading>.25f&&other.intentLane!=99&&Math.Abs(otherTarget-target)<clearance)return false;
            }
            return true;
        }
        private static void Defend(float time,ref AiTrafficVehicle own,AiTrafficVehicle[] all,int defenseMask,AiTrafficState state,float deceleration,float caution,bool starting,float roadHalfWidth)
        {
            if(starting){state.defending=false;state.defenseTurnSeen=false;return;}
            if(state.defending)
            {
                own.laneSpacing=DefensiveLaneOffset;own.laneWeight=1;
                if(own.cornerInsideLane==state.lane&&own.distanceToCorner<4)state.defenseTurnSeen=true;
                bool exit=own.cornerInsideLane==0||own.distanceToCorner>8;
                bool release=starting||own.speed<6||(state.defenseTurnSeen||time>=state.defenseUntil)&&exit;
                if(release&&Free(0,own,all,deceleration,caution))
                {state.defending=false;state.defenseTurnSeen=false;state.lane=0;state.holdUntil=time+1;}
                return;
            }
            int inside=own.cornerInsideLane;
            if(starting||state.lane!=0||own.speed<8||inside==0||Math.Abs(inside)>1||time<state.holdUntil
                ||own.distanceToCorner<Math.Max(8,own.speed*.55f)||own.distanceToCorner>Math.Max(30,own.speed*2.5f)
                ||(defenseMask&(1<<(inside+1)))==0||Math.Abs(own.lateral)>1)return;
            var candidate=own;candidate.laneSpacing=DefensiveLaneOffset;candidate.hasIntentOffset=true;candidate.laneWeight=1;
            if(DefensiveLaneOffset+ProjectedWidth(own,Axis(own))>roadHalfWidth-.35f||!Free(inside,candidate,all,deceleration,caution))return;
            bool rearThreat=false;
            foreach(var other in all)
            {
                if(other.id<0||other.id==own.id||!Near(own,other,Math.Max(35,own.speed*1.5f)))continue;
                float along=Along(own,other),across=Across(own,other);
                float extent=ProjectedLength(own,Axis(own))+ProjectedLength(other,Axis(own));
                // Check the entire lateral move even when the destination is
                // free. An overlapping car has earned its existing corridor.
                float target=inside*DefensiveLaneOffset;
                float width=ProjectedWidth(own,Axis(own))+ProjectedWidth(other,Axis(own))+.35f;
                if(Math.Abs(along)<extent+Math.Max(2,Math.Abs(own.forwardSpeed-other.forwardSpeed)*.8f)
                    &&own.lateral+across>Math.Min(own.lateral,target)-width&&own.lateral+across<Math.Max(own.lateral,target)+width)return;
                var axis=Axis(own);float heading=axis.x*other.forward.x+axis.z*other.forward.z;
                if(along< -extent-1&&along> -Math.Max(12,own.speed*1.25f)-extent&&heading>.75f
                    &&RoadSpeed(other,axis)>=RoadSpeed(own,axis)-2&&Math.Abs(across)<roadHalfWidth+1)rearThreat=true;
            }
            if(!rearThreat)return;
            state.lane=inside;state.defending=true;state.defenseTurnSeen=false;state.defenseUntil=time+Math.Min(7,own.distanceToCorner/Math.Max(8,own.speed)+3);
            state.holdUntil=state.defenseUntil;state.passingTarget=-1;state.passingUntil=0;own=candidate;
        }
        public static AiTrafficDecision Decide(float time,AiTrafficVehicle own,AiTrafficVehicle[] all,int laneMask,AiTrafficState state,float deceleration,float caution,bool allowQueueEscape=false,float roadHalfWidth=5,bool allowLaneChange=true,bool allowReturn=true,float? nativeForwardClearance=null,float aggression=0,bool vehicleContactAllowed=false,float? startingLaneOffset=null,bool startEvasionAllowed=false,int defenseLaneMask=0,bool cautionArea=false,bool markedPassing=false,float passPullOutMetres=0)
        {
            if(all==null||state==null||!PackageRules.Finite(time)||deceleration<=0||!PackageRules.Finite(caution)||caution<0
                ||!PackageRules.Finite(aggression)||aggression<0||aggression>1)throw new ArgumentException("Invalid traffic frame.");
            Defend(time,ref own,all,defenseLaneMask,state,deceleration,caution,startingLaneOffset.HasValue,roadHalfWidth);
            if(state.defending){laneMask=defenseLaneMask;allowLaneChange=false;allowReturn=false;}
            if((laneMask&(1<<(state.lane+1)))==0){state.lane=0;state.defending=false;}
            int gridLane=0;
            if(startingLaneOffset.HasValue)
            {
                gridLane=Math.Abs(startingLaneOffset.Value)<.5f?0:Math.Sign(startingLaneOffset.Value);
                if((laneMask&(1<<(gridLane+1)))==0)gridLane=0;
                state.lane=gridLane;
            }
            bool threat=false;AiTrafficVehicle obstacle=default(AiTrafficVehicle);float nearest=float.MaxValue;
            var result=new AiTrafficDecision{lane=state.lane,lead=-1,speedLimit=100,rearClear=true,defending=state.defending};
            bool choosingPass = state.lane == 0 && allowLaneChange && !startingLaneOffset.HasValue && own.speed >= 4;
            float customDistance = choosingPass ? passPullOutMetres : 0;
            float paceDistance = Math.Max(12,own.speed*1.2f);
            float range=Math.Max(Math.Max(40,customDistance+1),own.speed*own.speed*caution/(2*Math.Min(8,deceleration))+own.speed*.25f*caution+own.halfLength+10);
            float rearHorizon=1.5f*Math.Max(1,caution);
            var axis=Axis(own);
            var ownVelocity=Velocity(own);
            float ownRoadSpeed=RoadSpeed(own,axis);
            float ownWidth=ProjectedWidth(own,axis);
            foreach(var other in all)
            {
                float sensingRange=Math.Max(range,(own.speed+other.speed)*rearHorizon+own.halfLength+other.halfLength+5);
                if(other.id<0||other.id==own.id||!Near(own,other,sensingRange))continue;
                float along=Along(own,other),clearance=ownWidth+ProjectedWidth(other,axis)+.3f;
                var otherVelocity=Velocity(other);
                float across=Across(own,other);
                float sideways=Math.Abs(across);
                float projectedAcross=across+((otherVelocity.x-ownVelocity.x)*axis.z-(otherVelocity.z-ownVelocity.z)*axis.x)*.65f;
                float otherIntent=other.hasIntentOffset?other.intentOffset:own.lateral+across;
                bool intentConflict=own.hasIntentOffset&&Math.Abs(own.intentOffset-otherIntent)<clearance+.35f
                    &&(Math.Abs(own.intentOffset-own.lateral)>.4f||other.hasIntentOffset&&Math.Abs(otherIntent-(own.lateral+across))>.4f);
                bool sharedCorridor=intentConflict||Math.Min(sideways,Math.Abs(projectedAcross))<clearance+.35f||across*projectedAcross<0;
                float otherRoadSpeed=RoadSpeed(other,axis);
                float bodyExtent=ProjectedLength(own,axis)+ProjectedLength(other,axis)+.35f;
                float projectedAlong=along+(otherRoadSpeed-ownRoadSpeed)*.65f;
                // Nearby followers at the same pace do not constrain a
                // leader's corner speed. Keep the guard for actual overlap
                // or a rear car closing into it during the lateral forecast.
                bool longitudinalConflict=along>=-bodyExtent||projectedAlong>=-bodyExtent;
                // Arcade racers may lean on a moving rival through a bend.
                // Keep the native corner/road speed control, but do not turn
                // matched side contact into a demand to fall behind its bumper.
                bool cornerContact=aggression>.5f&&vehicleContactAllowed&&own.speed>=8&&other.speed>=6
                    &&own.cornerInsideLane!=0&&own.distanceToCorner<Math.Max(12,own.speed*2)
                    &&axis.x*other.forward.x+axis.z*other.forward.z>.75f
                    &&Math.Abs(ownRoadSpeed-otherRoadSpeed)<=1+3*aggression
                    &&Math.Abs(along)<bodyExtent+2&&sideways>(ProjectedWidth(own,axis)+ProjectedWidth(other,axis))*.6f
                    &&sideways<clearance+.4f;
                result.cornerContact|=cornerContact;
                if(own.cornerInsideLane!=0&&own.distanceToCorner<Math.Max(12,own.speed*2)
                    &&Math.Abs(along)<Math.Max(10,own.speed*.45f)&&sharedCorridor&&longitudinalConflict&&!cornerContact)result.cornerTraffic=true;
                float closing=Math.Max(0,otherRoadSpeed-ownRoadSpeed);
                if(along<0&&along>-Math.Max(8,own.halfLength+other.halfLength+closing*rearHorizon+3)&&sideways<clearance)result.rearClear=false;
                bool merging=own.hasIntentOffset&&own.intentLane!=0&&own.intentLane!=99&&own.laneWeight<.85f&&Math.Abs(own.intentOffset-own.lateral)>.4f
                    &&Math.Abs(own.intentOffset-otherIntent)<clearance&&axis.x*other.forward.x+axis.z*other.forward.z>.5f;
                bool established=Math.Abs(otherIntent-(own.lateral+Across(own,other)))<.4f;
                float mergeExtent=ProjectedLength(own,axis)+ProjectedLength(other,axis);
                float mergeGap=ProgressGap(own,other,along);
                // A trailing car may already occupy the converging lane, but
                // braking the leader for it creates mutual following. Native
                // progress gives both cars the same ordering through bends.
                // Side-by-side ties retain the established lane/id priority;
                // ordinary following and physical clearance remain below.
                bool mergePriority=mergeGap>.25f||Math.Abs(mergeGap)<=.25f&&(established||other.id<own.id);
                if(merging&&along>=-mergeExtent&&Math.Abs(along)<Math.Max(15,own.speed*1.5f+own.halfLength+other.halfLength)
                    &&mergePriority&&!cornerContact)
                {
                    // Yield just enough to establish a real longitudinal gap.
                    // A fixed fraction of lead speed kept reducing pace even
                    // after the merge was safely separated, or for a rear car.
                    float desiredGap=mergeExtent+1+own.speed*.15f;
                    float yielding=Math.Max(3,Math.Max(0,otherRoadSpeed)+Math.Max(-own.speed*.25f,Math.Min(5,(along-desiredGap)*.6f)));
                    if(aggression>.5f&&vehicleContactAllowed&&along>desiredGap)
                    {
                        // A distant converging car is not an immediate bumper.
                        // The fixed lead-speed-plus-five ceiling braked racers
                        // 40-50 m behind even with ample closing/braking room.
                        // Use that room while keeping the same near-gap yield;
                        // road corner limits and solid-obstacle handling remain.
                        double leadSpeed=Math.Max(0,otherRoadSpeed);
                        float approach=(float)Math.Sqrt(leadSpeed*leadSpeed+2d*deceleration*(along-desiredGap));
                        yielding=Math.Min(100,Math.Max(yielding,approach));
                    }
                    if(yielding<result.speedLimit){result.speedLimit=yielding;result.lead=other.id;result.blockedByDefender=other.defending;result.cornerFollowing=true;}
                }
                float target=state.lane*LaneSpacing(own)*(own.hasIntentOffset?own.laneWeight:1);
                bool reserved=state.lane!=0&&Math.Abs(Across(own,other))<6+clearance
                    &&(Math.Abs(own.lateral+Across(own,other)-target)<clearance
                        ||other.intentLane!=99&&axis.x*other.forward.x+axis.z*other.forward.z>.25f&&Math.Abs(otherIntent-target)<clearance);
                if(along>0&&(sideways<clearance||reserved))
                {
                    float leadSpeed=Math.Max(0,otherRoadSpeed),gap=ProjectedLength(own,axis)+ProjectedLength(other,axis)+.7f*caution;
                    float usable=Math.Max(0,along-gap-own.speed*.25f*caution);
                    float braking=sideways>=clearance||leadSpeed<ownRoadSpeed*.5f?Math.Min(8,deceleration):deceleration;
                    // Zero removes the extra following buffer. Retain physical
                    // overlap handling below without dividing by zero at contact.
                    float allowed=caution==0?(usable>0?100:leadSpeed):(float)Math.Sqrt(leadSpeed*leadSpeed+2*braking*usable/caution);
                    if(along<gap)allowed=Math.Min(allowed,leadSpeed*Math.Max(0,(along-.5f)/Math.Max(.5f,gap-.5f)));
                    if(cornerContact)allowed=Math.Max(allowed,Math.Min(own.preferredSpeed,leadSpeed+1+3*aggression));
                    if(allowed<result.speedLimit)
                    {
                        result.speedLimit=allowed;result.lead=other.id;result.blockedByDefender=other.defending&&!cornerContact;
                        // Passing lanes taper onto the same line at bends.
                        // Keep the computed gap while sharing that corridor;
                        // the race-speed override must not erase merge yielding.
                        result.cornerFollowing=result.cornerFollowing||own.cornerInsideLane!=0
                            &&own.distanceToCorner<Math.Max(12,own.speed*2)
                            &&(sideways<clearance||own.hasIntentOffset&&own.laneWeight<.85f);
                    }
                }
                bool onTargetLane=Math.Abs(own.lateral+Across(own,other)-state.lane*LaneSpacing(own))<clearance;
                bool beside=Math.Abs(along)<own.halfLength+other.halfLength+2&&sideways<clearance+.4f;
                // Following already equalizes actual speeds. Passing intent
                // must also consider the car's unimpeded pace, otherwise a
                // faster car can remain content behind a slower one forever.
                bool wantsPass=own.speed>other.speed+.5f||own.preferredSpeed>other.speed+2;
                bool cautionConflict=cautionArea && onTargetLane && sharedCorridor && along>0
                    && along<Math.Min(40,Math.Max(15,own.speed*1.8f))
                    && otherRoadSpeed<=ownRoadSpeed+1 && axis.x*other.forward.x+axis.z*other.forward.z>.65f;
                // A drafting pair can run at the same speed until the follower pulls out.
                bool draftingLead = choosingPass && own.inSlipstream && otherRoadSpeed >= 4
                    && otherRoadSpeed <= ownRoadSpeed + .5f && axis.x*other.forward.x+axis.z*other.forward.z > .75f;
                float passDistance = wantsPass ? paceDistance : 8;
                if (draftingLead) passDistance += 6;
                if (customDistance > 0 && (wantsPass || draftingLead)) passDistance = customDistance;
                if(cautionConflict||(onTargetLane&&along>0&&along<passDistance)||beside)
                {threat=true;if(Math.Abs(along)<nearest){nearest=Math.Abs(along);obstacle=other;}}
            }
            bool gridEmergency=startingLaneOffset.HasValue&&startEvasionAllowed&&threat&&result.lead==obstacle.id
                &&Along(own,obstacle)>0&&Along(own,obstacle)<Math.Max(own.halfLength+obstacle.halfLength+2,own.speed*.6f)
                &&(obstacle.speed<1||own.speed>obstacle.speed+4);
            if(startingLaneOffset.HasValue){allowLaneChange=gridEmergency;allowReturn=false;}
            // In an authored caution area, respect a rival's reserved destination as well as its current body.
            float laneAggression=cautionArea?0:aggression;
            float laneCaution=cautionArea?Math.Max(1,caution):caution;
            bool freeCurrent=Free(state.lane,own,all,deceleration,laneCaution,laneAggression);
            var roadAxis=Axis(own);
            bool nativeSideClear=allowQueueEscape&&nativeForwardClearance.HasValue&&nativeForwardClearance.Value>.25f
                &&state.lane!=0&&own.speed<4&&(!own.hasIntentOffset||own.laneWeight>.95f)
                &&Math.Abs(state.lane*LaneSpacing(own)-own.lateral)<.5f
                &&own.forward.x*roadAxis.x+own.forward.z*roadAxis.z>.97f
                &&Math.Abs(own.lateral)+ProjectedWidth(own,roadAxis)<roadHalfWidth-.25f;
            bool completingPass=false;
            if(state.lane!=0&&allowLaneChange&&time<state.passingUntil)
                foreach(var other in all)
                    if(other.id==state.passingTarget&&Near(own,other)
                        &&Along(own,other)>-(own.halfLength+other.halfLength+2))
                    {completingPass=true;break;}
            bool stationaryApproach=allowQueueEscape&&threat&&own.speed<8&&result.lead>=0&&obstacle.id==result.lead&&obstacle.speed<.5f;
            if(stationaryApproach)result.speedLimit=Math.Min(3,result.speedLimit);
            bool escapeLane=!state.defending&&((allowQueueEscape&&own.speed<1&&result.speedLimit<1&&result.lead>=0)||stationaryApproach)
                &&(!startingLaneOffset.HasValue||gridEmergency);
            // A gap forecast may flicker as two moving cars pull alongside. Keep the selected
            // branch while the target is still in play and the forward body sweep is clear.
            bool committed=markedPassing && state.lane!=0 && !state.defending && !startingLaneOffset.HasValue
                && own.speed>=4 && allowLaneChange && (laneMask&(1<<(state.lane+1)))!=0
                && (nativeForwardClearance>=2 || vehicleContactAllowed && threat && obstacle.speed>=4);
            if(!committed && threat&&(allowLaneChange||escapeLane)&&!nativeSideClear&&(!freeCurrent||state.lane==0&&time>=state.holdUntil))
            {
                // Avoid a brief pull-out and immediate merge at matched pace.
                // Keep the original escape options for a slow or stopped blocker.
                if(state.lane==0 && own.shortPassingMask!=0 && !escapeLane && !gridEmergency &&
                    obstacle.speed>=4 && ownRoadSpeed-RoadSpeed(obstacle,axis)<4)
                    laneMask&=~own.shortPassingMask;
                float away=own.lateral-obstacle.lateral;
                int preferred=Math.Abs(away)>.2f?(away>0?1:-1):(own.id%2==0?1:-1);
                // A moving rival can briefly make a reserved side lane look
                // occupied. Keep the current commitment when the native hull
                // sweep is clear. A stopped queue or actual hit can still
                // reverse the chosen side, and the centre remains available.
                bool holdPassingSide=state.holdPassingSideInOnlineTraffic&&!state.defending&&state.lane!=0&&!startingLaneOffset.HasValue
                    &&own.speed>=8&&obstacle.speed>=4&&time<state.holdUntil&&nativeForwardClearance>=2;
                for(int choice=0;choice<3;choice++)
                {
                    int candidate=choice==0?preferred:choice==1?-preferred:0;
                    if((holdPassingSide || markedPassing && state.lane!=0 && !escapeLane) && candidate==-state.lane)continue;
                    if(candidate==state.lane||(laneMask&(1<<(candidate+1)))==0||!Free(candidate,own,all,deceleration,laneCaution,laneAggression))continue;
                    // Crossing from one side to the other also sweeps the
                    // main lane; a free destination alone is insufficient.
                    bool stoppedBackoff=allowQueueEscape&&result.rearClear&&own.speed<.5f&&result.speedLimit<.5f;
                    if(Math.Abs(candidate-state.lane)>1&&!Free(0,own,all,deceleration,laneCaution,laneAggression)&&!stoppedBackoff&&laneAggression<.5f)continue;
                    state.lane=candidate;state.holdUntil=time+2;
                    if(candidate!=0&&Along(own,obstacle)>0)
                    {state.passingTarget=obstacle.id;state.passingUntil=time+8;}
                    break;
                }
            }
            else if(!committed&&(!threat||!allowLaneChange)&&!completingPass&&allowReturn&&state.lane!=0&&time>=state.holdUntil&&Free(0,own,all,deceleration,laneCaution,laneAggression))
            {state.lane=0;state.holdUntil=time+1;}
            if(state.lane==0){state.passingTarget=-1;state.passingUntil=0;}
            float sidewaysMotion=own.forward.x*roadAxis.z-own.forward.z*roadAxis.x;
            float laneGoal=startingLaneOffset.HasValue&&state.lane==gridLane?startingLaneOffset.Value:state.lane*LaneSpacing(own);
            float laneDelta=laneGoal-own.lateral;
            // A large cross-road move needs turning room before creeping past
            // a close stationary car. A short straight back-off is preferable
            // to rotating almost sideways at the bumper and overshooting the road.
            bool turningRoom=allowQueueEscape&&nativeForwardClearance.HasValue&&nativeForwardClearance.Value<1.75f
                &&Math.Abs(laneDelta)>2.5f&&own.speed<.5f&&result.lead>=0&&result.speedLimit<.5f;
            if(turningRoom&&result.rearClear&&time>=state.nextReverseAt&&Free(state.lane,own,all,deceleration,caution,aggression))
            {state.reverseUntil=time+1.6f;state.clearUntil=time+2.2f;state.nextReverseAt=time+4.5f;}
            if(allowQueueEscape&&own.speed<4&&result.speedLimit<3&&result.lead>=0&&Math.Abs(laneDelta)>.5f
                &&sidewaysMotion*Math.Sign(laneDelta)>-.1f&&Free(state.lane,own,all,deceleration,caution,aggression)
                &&(Math.Max(Math.Abs(own.lateral),Math.Abs(own.lateral+sidewaysMotion*.25f))+ProjectedWidth(own,roadAxis)<roadHalfWidth-.25f
                    ||Math.Abs(own.lateral+sidewaysMotion*.25f)<Math.Abs(own.lateral)-.01f))
            {
                bool clear=true;
                foreach(var other in all)if(other.id>=0&&other.id!=own.id&&Near(own,other)&&CollisionDistance(own,other)<.25f){clear=false;break;}
                float clearing=clear?2:0;
                if(nativeForwardClearance.HasValue)
                    clearing=Math.Min(2,2*Math.Max(0,nativeForwardClearance.Value-.15f));
                if(clearing>.2f){result.speedLimit=clearing;result.creep=true;}
            }
            // A long car already settled beside a stopped queue can have a
            // genuinely clear hull corridor while projected boxes plus padding
            // still overlap. Only an actual native sweep can authorize this
            // walking-speed move; high-speed following and lane entry stay intact.
            if(nativeSideClear&&state.lane!=0&&result.speedLimit<3&&result.lead>=0)
            {
                float clearing=Math.Min(3,2*Math.Max(0,nativeForwardClearance.Value-.15f));
                if(clearing>.2f){result.speedLimit=Math.Max(result.speedLimit,clearing);result.creep=true;result.parallelCreep=true;}
            }
            if(allowQueueEscape&&result.rearClear&&time>=state.nextReverseAt&&own.speed<.5f&&result.speedLimit<.5f
                &&result.lead>=0&&Math.Abs(laneDelta)>.6f&&Free(state.lane,own,all,deceleration,caution,aggression))
            {
                state.reverseUntil=time+1.3f;state.clearUntil=time+1.9f;state.nextReverseAt=time+4;
            }
            if(!result.rearClear){state.reverseUntil=0;state.clearUntil=0;}
            float reverseDistance=Math.Max(.75f,own.speed*.5f);
            float reverseExtent=Math.Max(Math.Abs(own.lateral),Math.Abs(own.lateral-sidewaysMotion*reverseDistance))+ProjectedWidth(own,roadAxis);
            if(own.speed>=4||reverseExtent>roadHalfWidth-.5f)state.reverseUntil=0;
            result.reverse=allowQueueEscape&&time<state.reverseUntil;
            // After the short native reverse pulse, a positive target lets the
            // native throttle PID arrest reverse motion before following again.
            if(allowQueueEscape&&time<state.clearUntil&&own.forwardSpeed<-.1f)result.speedLimit=Math.Max(12,result.speedLimit);
            if(allowQueueEscape&&time<state.nextReverseAt&&own.forwardSpeed<-.1f&&!result.reverse)
                result.speedLimit=Math.Max(own.speed+5,result.speedLimit);
            result.holdGridLane=startingLaneOffset.HasValue&&state.lane==gridLane;
            result.gridLaneOffset=startingLaneOffset??0;
            float alignmentOffset=result.holdGridLane?result.gridLaneOffset:state.lane*LaneSpacing(own)*(own.hasIntentOffset?own.laneWeight:1);
            bool normalCorner=own.cornerInsideLane!=0&&own.distanceToCorner<Math.Max(12,own.speed*2);
            result.aligning=allowQueueEscape&&own.speed<10&&Math.Abs(alignmentOffset)>1&&Math.Abs(alignmentOffset-own.lateral)>.5f
                &&(!normalCorner||own.speed<4||time<state.nextReverseAt);
            // At arcade aggression, another car may be pushed out of the way.
            // A slow human, a defender or a corner-following flag must not
            // switch this off and propagate a stationary queue through the pack.
            // Also cover alongside cars missed by the longitudinal lead search:
            // the native proximity radar can otherwise brake for those alone.
            float pressureHeading=own.forward.x*roadAxis.x+own.forward.z*roadAxis.z;
            float pressureExtent=Math.Abs(own.lateral)+ProjectedWidth(own,roadAxis);
            if(aggression>.5f&&vehicleContactAllowed&&pressureHeading>.65f&&pressureExtent<roadHalfWidth-.1f)
            {
                bool easeAlongside=state.easeAlongsidePush&&own.speed>=8&&nativeForwardClearance>=2;
                float leftPressure=0,rightPressure=0;
                foreach(var other in all)
                {
                    if(other.id<0||other.id==own.id||!Near(own,other))continue;
                    float along=Along(own,other),across=Across(own,other);
                    float bodyLength=ProjectedLength(own,roadAxis)+ProjectedLength(other,roadAxis);
                    float bodyWidth=ProjectedWidth(own,roadAxis)+ProjectedWidth(other,roadAxis);
                    float sideways=Math.Abs(across);
                    if(along< -bodyLength||along>Math.Max(12,own.speed*.8f)||sideways>bodyWidth+.6f)continue;
                    result.pushTraffic=true;result.nudge=true;result.speedLimit=100;
                    result.cornerFollowing=false;result.cornerTraffic=false;result.blockedByDefender=false;
                    result.reverse=false;result.aligning=false;result.creep=false;
                    state.reverseUntil=0;state.clearUntil=0;state.nextReverseAt=0;
                    if(!easeAlongside)break;

                    float peerSpeed=RoadSpeed(other,roadAxis);
                    // Preserve the full push when another car blocks the forward corridor.
                    if(along>0&&(sideways<=bodyWidth*.65f||peerSpeed<6&&sideways<=bodyWidth))
                    {leftPressure=rightPressure=0;break;}
                    if(Math.Abs(along)>=bodyLength||sideways<=bodyWidth*.65f||peerSpeed<6
                        ||Math.Abs(RoadSpeed(own,roadAxis)-peerSpeed)>1+3*aggression
                        ||roadAxis.x*other.forward.x+roadAxis.z*other.forward.z<.85f)continue;

                    // Ease the steering target away from a peer at nearly the same pace.
                    // Keep the full longitudinal push, with a smaller offset as the gap opens.
                    float relief=.15f*Math.Max(0,1-Math.Max(0,sideways-bodyWidth)/.6f);
                    if(across<0)leftPressure=Math.Max(leftPressure,relief);
                    else rightPressure=Math.Max(rightPressure,relief);
                }
                float lateralRoom=roadHalfWidth-ProjectedWidth(own,roadAxis)-.25f;
                result.alongsideSteeringOffset=Math.Max(-Math.Max(0,lateralRoom+own.lateral),
                    Math.Min(Math.Max(0,lateralRoom-own.lateral),leftPressure-rightPressure));
            }
            if(!result.pushTraffic&&aggression>0&&vehicleContactAllowed&&!result.reverse&&!result.blockedByDefender&&!result.cornerFollowing&&!result.cornerTraffic&&result.lead>=0)
            {
                foreach(var other in all)
                {
                    if(other.id!=result.lead||other.id==own.id||!Near(own,other))continue;
                    float bodyHeading=own.forward.x*roadAxis.x+own.forward.z*roadAxis.z;
                    float otherRoadSpeed=Math.Max(0,RoadSpeed(other,roadAxis));
                    float closing=RoadSpeed(own,roadAxis)-otherRoadSpeed;
                    float extent=Math.Max(Math.Abs(own.lateral),Math.Abs(own.lateral+sidewaysMotion*.6f))+ProjectedWidth(own,roadAxis);
                    if(bodyHeading>.65f&&extent<roadHalfWidth-.1f&&closing<2+6*aggression)
                    {
                        // Race hard through close traffic instead of making an
                        // immovable queue. Relative closing speed is bounded;
                        // this permits contact even when both cars are fast.
                        result.nudge=true;
                        result.speedLimit=Math.Max(result.speedLimit,Math.Min(own.preferredSpeed,otherRoadSpeed+1+3*aggression));
                        result.creep=own.speed<4;
                    }
                    break;
                }
            }
            result.lane=state.lane;return result;
        }
    }
}
