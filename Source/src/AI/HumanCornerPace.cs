using System;
using System.Collections.Generic;
using System.Linq;
using CircuitSuperExpand.TrackFormat;

namespace CircuitSuperExpand.AI
{
    // Frozen for a race. Full-throttle evidence never crosses a lift, brake,
    // missing sample, off-track section or incompatible trajectory/condition.
    public sealed class HumanCornerPace
    {
        private const int BinCount=200;
        private readonly HumanDrivingSample[] samples;
        private readonly bool[] full=new bool[BinCount],present=new bool[BinCount];
        private readonly bool[] onTrack=new bool[BinCount];
        private readonly bool[] paceCovered=new bool[BinCount];
        private readonly string identity;
        private HumanCornerPace[] fallbacks=new HumanCornerPace[0];
        public HumanCornerPace[] QualifiedFallbacks {get{return (HumanCornerPace[])fallbacks.Clone();}}
        private readonly float[] speed=new float[BinCount];
        private readonly float[] origin;
        private readonly Dictionary<HumanDrivingSample,Point3> trajectoryForwards=new Dictionary<HumanDrivingSample,Point3>();
        private readonly Dictionary<HumanDrivingSample,int> sampleIndices=new Dictionary<HumanDrivingSample,int>();
        private readonly float[] headingCurvature;
        private readonly float[] headingCurvatureRate;
        public readonly float LapSeconds;
        public readonly string Sha256;
        public readonly string SourceRun,SourceVehicle,SourceHandling,SourceSetup;
        public readonly float ConservativeCornerAcceleration;
        public HumanCornerPace(HumanDrivingLap lap,string sha256)
        {
            if(HumanQuickLapRules.Rejection(lap,null)!=null)throw new ArgumentException("Human corner learning needs a qualified complete lap.");
            identity=string.Join("\n",lap.track,lap.pathIndex.ToString(),lap.vehicle,
                TrackLayoutIdentity.LearningRevision(lap.track,lap.contentSha256,lap.layoutSha256),lap.handlingSha256,lap.setup);
            origin=lap.origin??new float[3];if(origin.Length!=3)throw new ArgumentException("Invalid reference origin.");
            samples=lap.samples.Where(s=>s.position!=null&&s.position.Length==3&&s.position.All(PackageRules.Finite)
                &&s.forward!=null&&s.forward.Length==2&&s.forward.All(PackageRules.Finite)).ToArray();
            if(samples.Length<100)throw new ArgumentException("Insufficient human trajectory samples.");
            for(int i=0;i<samples.Length;i++)
            {
                sampleIndices[samples[i]]=i;
                var a=Position(samples[Math.Max(0,i-2)]);var b=Position(samples[Math.Min(samples.Length-1,i+2)]);
                float distance=(float)Math.Sqrt(DistanceSquared(a,b));
                if(distance>.1f)trajectoryForwards[samples[i]]=new Point3((b.x-a.x)/distance,0,(b.z-a.z)/distance);
            }
            if(lap.vehicle=="touring-road-rebel")
            {
                headingCurvature=new float[samples.Length];
                headingCurvatureRate=new float[samples.Length];
                for(int i=5;i<samples.Length-5;i++)
                {
                    var a=samples[i-5];var b=samples[i+5];
                    double distance=Math.Sqrt(DistanceSquared(Position(a),Position(b)));
                    double cross=b.forward[0]*a.forward[1]-b.forward[1]*a.forward[0];
                    double dot=b.forward[0]*a.forward[0]+b.forward[1]*a.forward[1];
                    if(distance>2)headingCurvature[i]=(float)(Math.Atan2(cross,dot)/distance);
                }
                for(int i=10;i<samples.Length-10;i++)
                {
                    double distance=Math.Sqrt(DistanceSquared(Position(samples[i-5]),Position(samples[i+5])));
                    if(distance>2)headingCurvatureRate[i]=(float)((headingCurvature[i+5]-headingCurvature[i-5])/distance);
                }
            }
            LapSeconds=lap.seconds;Sha256=sha256;
            SourceRun=lap.runId;SourceVehicle=lap.vehicle;SourceHandling=lap.handlingSha256;SourceSetup=lap.setup;
            foreach(var sample in samples)
            {
                int bin=Bin(sample.routeTime);bool eligible=sample.onTrack&&sample.throttle>=.95f&&sample.brake<=.05f;
                full[bin]=present[bin]?full[bin]&&eligible:eligible;
                onTrack[bin]=present[bin]?onTrack[bin]&&sample.onTrack:sample.onTrack;
                speed[bin]=present[bin]?Math.Max(speed[bin],sample.speed):sample.speed;present[bin]=true;
            }
            // Precompute coverage for the existing local/future braking window.
            // Choosing another qualified lap is O(1) per candidate, not another
            // per-frame scan of every human sample.
            for(int bin=0;bin<BinCount;bin++)
            {
                paceCovered[bin]=true;
                for(int k=-1;k<=12;k++)
                {int i=(bin+k+BinCount)%BinCount;if(!present[i]||!onTrack[i]){paceCovered[bin]=false;break;}}
            }
            var observed=new List<float>();
            for(int i=5;i<samples.Length-5;i++)
            {
                var sample=samples[i];if(!sample.onTrack||sample.speed<15||Math.Abs(sample.steer)<.9f||sample.brake>.05f)continue;
                if(Enumerable.Range(i-5,11).Any(j=>!samples[j].onTrack))continue;
                var a=Position(samples[i-5]);var b=Position(sample);var c=Position(samples[i+5]);
                double ab=Math.Sqrt(DistanceSquared(a,b)),bc=Math.Sqrt(DistanceSquared(b,c)),ac=Math.Sqrt(DistanceSquared(a,c));
                double denominator=ab*bc*ac;if(denominator<.01)continue;
                double curvature=2*Math.Abs((b.x-a.x)*(double)(c.z-b.z)-(b.z-a.z)*(double)(c.x-b.x))/denominator;
                if(curvature>.02)observed.Add((float)(sample.speed*sample.speed*curvature));
            }
            observed.Sort();
            if(observed.Count>=20)ConservativeCornerAcceleration=Math.Min(26,observed[observed.Count/2]*.9f);
        }
        private static int Bin(float time){return Math.Min(BinCount-1,Math.Max(0,(int)(time*BinCount)));}
        public void SetQualifiedFallbacks(IEnumerable<HumanCornerPace> references)
        {
            if(references==null)throw new ArgumentNullException(nameof(references));
            var candidates=references.ToArray();
            if(candidates.Length>4||candidates.Any(r=>r==null||r.identity!=identity))
                throw new ArgumentException("Fallback pace needs bounded, matching qualified references.");
            fallbacks=candidates.Where(r=>r.Sha256!=Sha256).GroupBy(r=>r.Sha256).Select(g=>g.First()).ToArray();
        }
        public HumanCornerPace SelectPaceReference(float progress)
        {
            if(fallbacks.Length==0||!PackageRules.Finite(progress)||progress<0||progress>1||paceCovered[Bin(progress)])return this;
            foreach(var candidate in fallbacks)if(candidate.paceCovered[Bin(progress)])return candidate;
            // Existing methods still refuse unsupported evidence. Never fill
            // a gap with an invented speed or an off-track sample.
            return this;
        }
        public HumanCornerPace SelectMatchedPaceReference(float progress,Point3 position,Point3 heading,Point3 motion,
            float fuel,float tire,float body,float brakingDeceleration,float fullThrottleTolerance=2,bool requireCloseMatch=false,float accelerationPreviewSeconds=0,float liftBrakeTolerance=2)
        {
            if(ReferenceEquals(SelectPaceReference(progress),this))return this;
            HumanCornerPace selected=this;float best=0;
            // Only fill an actual primary coverage gap. Compare usable local
            // evidence, including each lap's future real braking envelope,
            // instead of borrowing a slow corner from the fastest overall lap.
            foreach(var candidate in fallbacks)
                if(candidate.paceCovered[Bin(progress)]&&candidate.TryLocalPace(progress,position,heading,motion,
                    fuel,tire,body,brakingDeceleration,out var action,out var target,fullThrottleTolerance,requireCloseMatch,accelerationPreviewSeconds,liftBrakeTolerance)&&target>best)
                {selected=candidate;best=target;}
            return selected;
        }
        private bool Window(float progress,out float observedSpeed,bool fullOnly=true)
        {
            observedSpeed=0;int bin=Bin(progress);
            // Include an approach sample and the next 2% of native progress.
            for(int k=-1;k<=4;k++)
            {
                int i=(bin+k+BinCount)%BinCount;
                if(!present[i]||!onTrack[i]||fullOnly&&!full[i])return false;
                observedSpeed=Math.Max(observedSpeed,speed[i]);
            }
            return observedSpeed>5;
        }
        private Point3 Position(HumanDrivingSample sample)
        {return new Point3(sample.position[0]-origin[0],0,sample.position[2]-origin[2]);}
        private static double DistanceSquared(Point3 a,Point3 b)
        {double x=a.x-(double)b.x,z=a.z-(double)b.z;return x*x+z*z;}
        private HumanDrivingSample Nearest(Point3 position,float progress,bool future)
        {
            HumanDrivingSample best=null;double distance=double.MaxValue;
            foreach(var sample in samples)
            {
                float ahead=(sample.routeTime-progress+1)%1;
                if(future&&ahead>.06f||!future&&Math.Min(ahead,1-ahead)>.0125f)continue;
                double d=DistanceSquared(position,Position(sample));
                if(d<distance){distance=d;best=sample;}
            }
            return best;
        }
        private bool Compatible(HumanDrivingSample sample,Point3 position,Point3 forward,float tolerance,bool fullOnly=true)
        {
            if(sample==null||!sample.onTrack||fullOnly&&(sample.throttle<.95f||sample.brake>.05f)||DistanceSquared(position,Position(sample))>tolerance*tolerance)return false;
            return forward.x*sample.forward[0]+forward.z*sample.forward[1]>.95f;
        }
        public bool TryFullThrottle(float progress,Point3 position,Point3 heading,Point3 steerTarget,Point3 steerForward,
            Point3 throttleTarget,Point3 throttleForward,float fuel,float tire,float body,out float referenceSpeed,float accelerationPreviewSeconds=0)
        {
            if(!PackageRules.Finite(progress)||progress<0||progress>1){referenceSpeed=0;return false;}
            if(!Window(progress,out referenceSpeed))return false;
            var current=Nearest(position,progress,false);
            if(current==null)return false;
            // Full throttle through a bend can naturally scrub speed. Do not
            // turn its slowest future sample into an early braking command.
            // Bound the lookahead pace close to the locally observed speed.
            referenceSpeed=Math.Min(referenceSpeed,current.speed*1.05f+.5f);
            if(accelerationPreviewSeconds>0)referenceSpeed=Math.Max(referenceSpeed,AccelerationTarget(current,accelerationPreviewSeconds));
            return Compatible(current,position,heading,1.5f)
                &&Math.Abs(current.fuel-fuel)<=.1f&&Math.Abs(current.tireHealth-tire)<=.05f&&Math.Abs(current.bodyHealth-body)<=.05f
                &&Compatible(Nearest(steerTarget,progress,true),steerTarget,steerForward,1.5f)
                &&Compatible(Nearest(throttleTarget,progress,true),throttleTarget,throttleForward,1.5f);
        }
        private bool CompatibleTrajectory(HumanDrivingSample sample,Point3 position,Point3 forward,float tolerance,float minimumAlignment=.95f)
        {
            Point3 tangent;
            return sample!=null&&sample.onTrack&&DistanceSquared(position,Position(sample))<=tolerance*tolerance
                &&trajectoryForwards.TryGetValue(sample,out tangent)&&forward.x*tangent.x+forward.z*tangent.z>minimumAlignment;
        }

        internal bool TryRoadRebelHeading(float progress,Point3 position,Point3 motion,float vehicleSpeed,float minimumSpeedRatio,
            out float yawRate,out float yawAcceleration,out float confidence)
        {
            yawRate=yawAcceleration=confidence=0;
            if(headingCurvature==null||!PackageRules.Finite(progress))return false;
            var current=Nearest(position,progress,false);
            if(!CompatibleTrajectory(current,position,motion,2.5f,.95f)
                ||vehicleSpeed<minimumSpeedRatio*current.speed||vehicleSpeed>1.10f*current.speed)return false;
            int index=sampleIndices[current];
            if(index<10||index>=samples.Length-10)return false;
            for(int i=index-9;i<=index+10;i++)
                if(!samples[i].onTrack||samples[i].seconds-samples[i-1].seconds>.11f)return false;
            float distance=(float)Math.Sqrt(DistanceSquared(position,Position(current)));
            confidence=Math.Max(0,Math.Min(1,(2.5f-distance)/1.25f));
            yawRate=vehicleSpeed*headingCurvature[index];
            yawAcceleration=vehicleSpeed*vehicleSpeed*headingCurvatureRate[index];
            return confidence>0;
        }
        private float AccelerationTarget(HumanDrivingSample current,float preview)
        {
            // Anticipate only a small, actually recorded acceleration. Never
            // cross a lift, brake, missing observation, seam or off-track point.
            // Callers still apply pose/condition guards and future braking.
            if(preview<=0||!PackageRules.Finite(preview)||preview>.2f||current.throttle<.95f||current.brake>.05f)return current.speed;
            int index;if(!sampleIndices.TryGetValue(current,out index))return current.speed;
            float target=current.speed;var previous=current;
            for(int i=index+1;i<samples.Length;i++)
            {
                var sample=samples[i];float dt=sample.seconds-previous.seconds;
                if(dt<=0||dt>.11f||sample.seconds-current.seconds>preview+.0001f
                    ||sample.routeTime<previous.routeTime||!sample.onTrack||sample.throttle<.95f||sample.brake>.05f)break;
                target=Math.Max(target,Math.Min(current.speed+1.5f,sample.speed));previous=sample;
            }
            return target;
        }
        public bool TryPace(float progress,Point3 position,Point3 heading,Point3 motion,Point3 steerTarget,Point3 steerForward,
            Point3 throttleTarget,Point3 throttleForward,float fuel,float tire,float body,float brakingDeceleration,
            out AiCornerAction action,out float referenceSpeed,float accelerationPreviewSeconds=0)
        {
            action=AiCornerAction.Straight;referenceSpeed=0;
            if(!PackageRules.Finite(progress)||progress<0||progress>1||!PackageRules.Finite(brakingDeceleration)||brakingDeceleration<=0)return false;
            if(TryFullThrottle(progress,position,heading,steerTarget,steerForward,throttleTarget,throttleForward,
                fuel,tire,body,out referenceSpeed,accelerationPreviewSeconds))
            {action=AiCornerAction.FullThrottle;return true;}
            // Lift/brake samples describe a measured speed trajectory too.
            // Match the same pose, future line and car conditions, without
            // incorrectly demanding full throttle in these sections.
            if(!Window(progress,out referenceSpeed,false))return false;
            var current=Nearest(position,progress,false);
            // A native spline forward vector is a path tangent, whereas the
            // human chassis may point across that path while drifting. Match
            // motion/tangents to the recorded path and retain a heading guard.
            // A blended, road-validated line need not coincide with the human's
            // future lookahead points. Watkins replay showed 2–3 unit target
            // offsets rejecting aligned approaches and retaining early braking.
            // Keep the current trajectory closer, require matching tangents at
            // all three points, and retain condition/future-braking checks.
            if(heading.x*motion.x+heading.z*motion.z<.85f||!CompatibleTrajectory(current,position,motion,2f)
                ||Math.Abs(current.fuel-fuel)>.1f||Math.Abs(current.tireHealth-tire)>.05f||Math.Abs(current.bodyHealth-body)>.05f
                ||!CompatibleTrajectory(Nearest(steerTarget,progress,true),steerTarget,steerForward,3f)
                ||!CompatibleTrajectory(Nearest(throttleTarget,progress,true),throttleTarget,throttleForward,3f))return false;
            action=current.brake>.05f?AiCornerAction.Brake:current.throttle<.95f?AiCornerAction.Lift:AiCornerAction.FullThrottle;
            referenceSpeed=AccelerationTarget(current,accelerationPreviewSeconds);
            foreach(var sample in samples)
            {
                float ahead=(sample.routeTime-progress+1)%1;
                if(ahead>.06f)continue;
                if(!sample.onTrack)return false;
                // Euclidean distance underestimates a curved approach and
                // therefore retains extra braking room. Never replay inputs
                // or carry today's speed blindly into a slower future sample.
                float distance=(float)Math.Sqrt(DistanceSquared(position,Position(sample)));
                referenceSpeed=Math.Min(referenceSpeed,(float)Math.Sqrt(sample.speed*sample.speed+2*brakingDeceleration*Math.Max(0,distance-3)));
            }
            return referenceSpeed>5;
        }
        // A close match to the measured motion can support a lift/brake target
        // even when the native controller looks at a different future tangent.
        // Keep this tighter than the full-throttle-only local fallback.
        public bool TryLocalPace(float progress,Point3 position,Point3 heading,Point3 motion,
            float fuel,float tire,float body,float brakingDeceleration,out AiCornerAction action,out float referenceSpeed,float fullThrottleTolerance=2,bool requireCloseMatch=false,float accelerationPreviewSeconds=0,float liftBrakeTolerance=2)
        {
            action=AiCornerAction.Straight;referenceSpeed=0;
            if(!PackageRules.Finite(progress)||progress<0||progress>1||!PackageRules.Finite(brakingDeceleration)||brakingDeceleration<=0
                ||!PackageRules.Finite(fullThrottleTolerance)||fullThrottleTolerance<2||fullThrottleTolerance>3
                ||!PackageRules.Finite(liftBrakeTolerance)||liftBrakeTolerance<2||liftBrakeTolerance>2.5f
                ||!Window(progress,out float unused,false))return false;
            var current=Nearest(position,progress,false);
            bool fullThrottle=current!=null&&current.throttle>=.95f&&current.brake<=.05f;
            bool tight=requireCloseMatch&&!fullThrottle;
            bool widerLift=!fullThrottle&&!tight&&liftBrakeTolerance>2&&current!=null
                &&DistanceSquared(position,Position(current))>4;
            // Indianapolis replay: a matching full-throttle trajectory at
            // 2--3 metres was falling back to the low geometric apex target.
            // Keep the strong motion/heading match and real future brakes;
            // the optional wider match never authorizes brake/lift evidence.
            // Silverstone Vale: an aligned approach just outside two metres
            // otherwise falls back to a slower geometric target. Widen only
            // the position allowance; require near-parallel motion and a
            // settled chassis, preserving the tighter off-line match below.
            if(heading.x*motion.x+heading.z*motion.z<(widerLift?.95f:tight?.9f:.85f)
                ||!CompatibleTrajectory(current,position,motion,fullThrottle?fullThrottleTolerance:tight?1.25f:liftBrakeTolerance,
                    widerLift?.99f:tight?.98f:.95f)
                ||Math.Abs(current.fuel-fuel)>.1f||Math.Abs(current.tireHealth-tire)>.05f||Math.Abs(current.bodyHealth-body)>.05f)return false;
            action=current.brake>.05f?AiCornerAction.Brake:current.throttle<.95f?AiCornerAction.Lift:AiCornerAction.FullThrottle;
            referenceSpeed=AccelerationTarget(current,accelerationPreviewSeconds);
            foreach(var sample in samples)
            {
                float ahead=(sample.routeTime-progress+1)%1;if(ahead>.06f)continue;
                if(!sample.onTrack)return false;
                if(sample.throttle>=.95f&&sample.brake<=.05f)continue;
                float distance=(float)Math.Sqrt(DistanceSquared(position,Position(sample)));
                referenceSpeed=Math.Min(referenceSpeed,(float)Math.Sqrt(sample.speed*sample.speed+2*brakingDeceleration*Math.Max(0,distance-3)));
            }
            return referenceSpeed>5;
        }
        // Local speed evidence for a validated main/passing/defensive route.
        // Native lookahead points can differ from the human line even while
        // both cars are following the same bend. Match the current trajectory
        // and pedal window, then leave the route envelope and traffic ceiling
        // to the caller. This supplies a target, never replayed controls.
        public bool TryLocalFullThrottle(float progress,Point3 position,Point3 heading,Point3 motion,
            float fuel,float tire,float body,float brakingDeceleration,out float referenceSpeed,float accelerationPreviewSeconds=0)
        {
            referenceSpeed=0;
            if(!PackageRules.Finite(progress)||progress<0||progress>1||!PackageRules.Finite(brakingDeceleration)||brakingDeceleration<=0
                ||!Window(progress,out float unused))return false;
            var current=Nearest(position,progress,false);Point3 tangent;
            if(current==null||!current.onTrack||DistanceSquared(position,Position(current))>9
                ||!trajectoryForwards.TryGetValue(current,out tangent)||motion.x*tangent.x+motion.z*tangent.z<.9f
                ||heading.x*motion.x+heading.z*motion.z<.85f
                ||Math.Abs(current.fuel-fuel)>.1f||Math.Abs(current.tireHealth-tire)>.05f||Math.Abs(current.bodyHealth-body)>.05f)return false;
            referenceSpeed=AccelerationTarget(current,accelerationPreviewSeconds);
            foreach(var sample in samples)
            {
                float ahead=(sample.routeTime-progress+1)%1;
                if(ahead>.06f)continue;
                if(!sample.onTrack)return false;
                // Natural speed scrub with full throttle is not a brake point.
                // Actual upcoming lifts/brakes retain measured stopping room.
                if(sample.throttle>=.95f&&sample.brake<=.05f)continue;
                float distance=(float)Math.Sqrt(DistanceSquared(position,Position(sample)));
                referenceSpeed=Math.Min(referenceSpeed,(float)Math.Sqrt(sample.speed*sample.speed+2*brakingDeceleration*Math.Max(0,distance-3)));
            }
            return referenceSpeed>5;
        }
        public TrackData MainLine(TrackData track,AiRaceSettings settings,float blend)
        {
            if(!PackageRules.Finite(blend)||blend<=0||blend>1)throw new ArgumentException("Invalid human line blend.");
            var basis=new AiRacePlan(track,settings,100,4);var points=basis.Positions;
            var regionalWeights=basis.Distance.Take(points.Length).Select(distance=>settings.LearnedLineWeightAt(distance/basis.Length)).ToArray();
            var passing=new AiPassingPlan(track);var offsets=new float[points.Length];
            var forwards=new Point3[points.Length];
            for(int i=0;i<points.Length;i++)
            {
                var a=points[(i+points.Length-1)%points.Length];var c=points[(i+1)%points.Length];
                float length=(float)Math.Sqrt(DistanceSquared(a,c));forwards[i]=new Point3((c.x-a.x)/length,0,(c.z-a.z)/length);
                HumanDrivingSample nearest=null;double best=double.MaxValue;
                float progress=basis.Distance[i]/basis.Length;
                foreach(var sample in samples)
                {
                    float delta=Math.Abs(sample.routeTime-progress);if(!sample.onTrack||Math.Min(delta,1-delta)>.035f)continue;
                    double d=DistanceSquared(points[i],Position(sample));
                    if(d<best){best=d;nearest=sample;}
                }
                if(nearest==null||best>track.roadWidth*track.roadWidth*.5625)continue;
                var p=Position(nearest);float offset=(p.x-points[i].x)*forwards[i].z-(p.z-points[i].z)*forwards[i].x;
                // Leave room for both passing lanes on straights. Tight bends
                // can borrow more of the measured line as the passing taper
                // narrows. The native curve and actual car are checked later.
                float limit=Math.Min(settings.learnedLineOffsetLimit,Math.Max(0,track.roadWidth*.5f-settings.learnedLineRoadReserve-2.8f*passing.Weight(points[i],15)));
                offsets[i]=Math.Max(-limit,Math.Min(limit,offset))*blend;
            }
            var caps=track.ai!=null&&track.ai.racing!=null?new AiSpeedProfile(track.ai):null;
            var knots=new AiKnot[points.Length];
            var smoothedOffsets=new float[points.Length];
            for(int i=0;i<points.Length;i++)
                for(int j=-2;j<=2;j++)smoothedOffsets[i]+=offsets[(i+j+points.Length)%points.Length]*(3-Math.Abs(j))/9;
            for(int i=0;i<points.Length;i++)
            {
                float offset=smoothedOffsets[i];
                float progress=basis.Distance[i]/basis.Length;
                float delay=settings.LearnedLineDelayAt(progress);
                if(delay>0)
                {
                    // Delay the lateral transition without translating the road
                    // stations, so route caps and clearance still belong here.
                    float station=(basis.Distance[i]-delay)%basis.Length;
                    if(station<0)station+=basis.Length;
                    if(station>=basis.Length)station=0;
                    int segment=Array.BinarySearch(basis.Distance,station);
                    if(segment<0)segment=~segment-1;
                    float fraction=(station-basis.Distance[segment])/(basis.Distance[segment+1]-basis.Distance[segment]);
                    float start=smoothedOffsets[segment],end=smoothedOffsets[(segment+1)%points.Length];
                    offset=start+(end-start)*fraction;
                }
                // Apply the taper after filtering so adjacent fitted knots
                // cannot move authored points beyond the selected regions.
                offset*=regionalWeights[i];
                offset*=settings.LearnedLineBlendAt(progress,blend)/blend;
                offset+=settings.LearnedLineOffsetAt(progress)*blend;
                var p=new Point3(points[i].x+forwards[i].z*offset,0,points[i].z-forwards[i].x*offset);
                knots[i]=new AiKnot{position=p,maximumSpeed=caps==null?100:Math.Min(caps.Project(points[i]).maximumSpeed,caps.Project(p).maximumSpeed)};
            }
            if(settings.learnedFullThrottleSmoothing>0)
            {
                // Offsets alone retain every centreline kink. In a measured
                // full-throttle corridor, round the position sequence too.
                // Read an immutable input and taper at evidence boundaries;
                // no smoothing may cross a lift, brake or missing window.
                var source=(AiKnot[])knots.Clone();var eligible=new bool[knots.Length];
                for(int i=0;i<knots.Length;i++)eligible[i]=Window(basis.Distance[i]/basis.Length,out var unused);
                for(int i=0;i<knots.Length;i++)
                {
                    if(!eligible[i]||regionalWeights[i]==0)continue;
                    int reach=0;
                    for(int j=1;j<=3;j++)
                    {
                        if(!eligible[(i+j)%knots.Length]||!eligible[(i-j+knots.Length)%knots.Length])break;
                        reach=j;
                    }
                    if(reach==0)continue;
                    float sum=0,x=0,z=0;
                    for(int j=-reach;j<=reach;j++)
                    {
                        float weight=reach+1-Math.Abs(j);var point=source[(i+j+knots.Length)%knots.Length].position;
                        sum+=weight;x+=point.x*weight;z+=point.z*weight;
                    }
                    float progress=basis.Distance[i]/basis.Length;
                    float amount=settings.learnedFullThrottleSmoothing*settings.LearnedLineBlendAt(progress,blend)*reach/3*regionalWeights[i];
                    var original=source[i].position;
                    var pointSmoothed=new Point3(original.x+(x/sum-original.x)*amount,0,original.z+(z/sum-original.z)*amount);
                    knots[i]=new AiKnot{position=pointSmoothed,maximumSpeed=caps==null?source[i].maximumSpeed:
                        Math.Min(source[i].maximumSpeed,caps.Project(pointSmoothed).maximumSpeed)};
                }
            }
            var candidate=new TrackData{closed=track.closed,roadWidth=track.roadWidth,surfaceId=track.surfaceId,
                centreline=track.centreline,checkpoints=track.checkpoints,spawns=track.spawns,playerCameraYaw=track.playerCameraYaw,
                features=track.features,raceFeatures=track.raceFeatures,
                ai=new AiTrackKnowledge{maximumSpacing=track.ai==null?4:track.ai.maximumSpacing,racing=settings,knots=knots}};
            var errors=new List<string>();AiKnowledgeRules.Validate(candidate,RoadRibbonBuilder.Build(track),errors);
            if(errors.Count!=0)throw new ArgumentException(string.Join("; ",errors));
            return candidate;
        }
        public bool TryCornerEvidence(float progress,float fuel,float tire,float body,out AiCornerAction action,out float observedSpeed)
        {
            action=AiCornerAction.Straight;observedSpeed=0;
            if(!PackageRules.Finite(progress)||progress<0||progress>1||ConservativeCornerAcceleration<=0||!Window(progress,out observedSpeed,false))return false;
            HumanDrivingSample current=null;float best=float.MaxValue;
            foreach(var sample in samples)
            {
                float delta=Math.Abs(sample.routeTime-progress);delta=Math.Min(delta,1-delta);
                if(delta<best){best=delta;current=sample;}
                float ahead=(sample.routeTime-progress+1)%1;
                if(ahead<=.02f&&sample.brake>.05f)return false;
            }
            if(current==null||best>.005f||!current.onTrack||Math.Abs(current.fuel-fuel)>.1f
                ||Math.Abs(current.tireHealth-tire)>.05f||Math.Abs(current.bodyHealth-body)>.05f)return false;
            action=Window(progress,out float unused)?AiCornerAction.FullThrottle:AiCornerAction.Lift;
            observedSpeed=current.speed;return observedSpeed>5;
        }
        // A nearby recorded braking zone can qualify a conservative route-speed
        // floor even when the AI uses a different validated passing/defending
        // line. This is not permission to replay the human's full entry speed.
        public bool TryBrakingCornerEvidence(float progress,float fuel,float tire,float body,out float observedSpeed)
        {
            observedSpeed=0;
            if(!PackageRules.Finite(progress)||progress<0||progress>1||ConservativeCornerAcceleration<=0
                ||!Window(progress,out float unused,false))return false;
            HumanDrivingSample current=null;float best=float.MaxValue;bool braking=false;
            foreach(var sample in samples)
            {
                float delta=(sample.routeTime-progress+1.5f)%1-.5f;
                if(Math.Abs(delta)<best){best=Math.Abs(delta);current=sample;}
                if(delta>=-.035f&&delta<=.02f)
                {
                    if(!sample.onTrack)return false;
                    braking|=sample.brake>.05f;
                }
            }
            if(!braking||current==null||best>.005f||Math.Abs(current.fuel-fuel)>.1f
                ||Math.Abs(current.tireHealth-tire)>.05f||Math.Abs(current.bodyHealth-body)>.05f)return false;
            observedSpeed=current.speed;return observedSpeed>5;
        }
        public object[] FullThrottleSections()
        {
            var sections=new List<object>();int start=-1;
            for(int i=0;i<=BinCount;i++)
            {
                bool eligible=i<BinCount&&Window((i+.5f)/BinCount,out float unused);
                if(eligible&&start<0)start=i;
                if(!eligible&&start>=0){sections.Add(new{beginPercent=start*.5f,endPercent=i*.5f});start=-1;}
            }
            return sections.ToArray();
        }
    }
}
