using System;
using System.Linq;

namespace CircuitSuperExpand.TrackFormat
{
    public enum AiCornerAction { Straight,FullThrottle,Lift,Brake }
    public struct AiCornerApproach
    {
        public int id,insideLane;
        public float distance,apexDistance,radius,minimumSpeed,turnRadians;
        public float entryStation,apexStation,exitStation;
        public AiCornerAction action;
    }
    [Serializable] public sealed class AiSteeringPreviewRegion
    {
        public float start,end,seconds;
        public float maximumDistance;
        public bool continuousTangent;
    }
    [Serializable] public sealed class AiSteeringTangentRegion
    {
        public float start,end,scale;
        public bool clearMainOnly;
    }
    [Serializable] public sealed class AiBrakingMarginRegion
    {
        public float start,end,metres;
    }
    [Serializable] public sealed class AiLateralAccelerationRegion
    {
        public float start,end,acceleration;
    }
    [Serializable] public sealed class AiPlannedSpeedAlignmentRegion
    {
        public float start,end,tolerance;
    }
    [Serializable] public sealed class AiCornerSpeedPlanBlendRegion
    {
        public float start,end,blend;
    }
    [Serializable] public sealed class AiLearnedLineRegion
    {
        public float start,end;
    }
    [Serializable] public sealed class AiLearnedLineBlendBoostRegion
    {
        public float start,end,extraBlend;
    }
    [Serializable] public sealed class AiLearnedLineDelayRegion
    {
        public float start,end,metres;
    }
    [Serializable] public sealed class AiLearnedLineOffsetRegion
    {
        public float start,end,metres;
    }
    [Serializable] public sealed class AiSteeringDerivativeRegion
    {
        public float start,end,scale;
    }
    [Serializable] public sealed class AiApproachLiftRegion
    {
        public float start,end,speed;
    }
    [Serializable] public sealed class AiApproachCoastRegion
    {
        public float start,end,deceleration;
    }
    [Serializable] public sealed class AiDefensiveLaneExclusion
    {
        public float start,end;
        public int side;
    }
    [Serializable] public sealed class AiRaceSettings
    {
        // Percentages describe planned speed, not engine force or a promised lap-time ratio.
        public float[] pacePercent = {70,80,90,95,100};
        public float maximumSpeed = 40;
        public bool allowHigherSpeed;
        public float lateralAcceleration = 18;
        public AiLateralAccelerationRegion[] lateralAccelerationRegions = new AiLateralAccelerationRegion[0];
        public const float DefaultPlannedSpeedAlignmentTolerance = 1.75f;
        // An opt-in route interval may keep the selected braking envelope in
        // charge when a well-aligned car is slightly outside the usual lane gate.
        public AiPlannedSpeedAlignmentRegion[] plannedSpeedAlignmentRegions = new AiPlannedSpeedAlignmentRegion[0];
        public float PlannedSpeedAlignmentAt(float progress)
        {
            if(PackageRules.Finite(progress)&&plannedSpeedAlignmentRegions!=null)
                foreach(var region in plannedSpeedAlignmentRegions)
                    if(progress>region.start&&progress<region.end)
                    {
                        float ramp=Math.Min(.01f,(region.end-region.start)*.25f);
                        float weight=Math.Min(1,Math.Min(progress-region.start,region.end-progress)/ramp);
                        weight=weight*weight*(3-2*weight);
                        return DefaultPlannedSpeedAlignmentTolerance
                            +(region.tolerance-DefaultPlannedSpeedAlignmentTolerance)*weight;
                    }
            return DefaultPlannedSpeedAlignmentTolerance;
        }
        public float LateralAccelerationAt(float progress)
        {
            if(PackageRules.Finite(progress)&&lateralAccelerationRegions!=null)
                foreach(var region in lateralAccelerationRegions)
                    if(progress>region.start&&progress<region.end)
                    {
                        float ramp=Math.Min(.02f,(region.end-region.start)*.25f);
                        float weight=Math.Min(1,Math.Min(progress-region.start,region.end-progress)/ramp);
                        weight=weight*weight*(3-2*weight);
                        return lateralAcceleration+(region.acceleration-lateralAcceleration)*weight;
                    }
            return lateralAcceleration;
        }
        public float brakingDeceleration = 14;
        public float acceleration = 8;
        public float brakingMargin = 1;
        public AiBrakingMarginRegion[] brakingMarginRegions = new AiBrakingMarginRegion[0];
        public float BrakingMarginAt(float progress)
        {
            if(PackageRules.Finite(progress)&&brakingMarginRegions!=null)
                foreach(var region in brakingMarginRegions)
                    if(progress>region.start&&progress<region.end)
                    {
                        float ramp=Math.Min(.006f,(region.end-region.start)*.25f);
                        float weight=Math.Min(1,Math.Min(progress-region.start,region.end-progress)/ramp);
                        return brakingMargin+(region.metres-brakingMargin)*weight;
                    }
            return brakingMargin;
        }
        // Opt-in controller experiment: blend the existing corner target toward
        // the selected route's braking envelope after runtime alignment checks.
        // Zero preserves accepted profiles; this never changes vehicle physics.
        public float cornerSpeedPlanBlend;
        public AiCornerSpeedPlanBlendRegion[] cornerSpeedPlanBlendRegions = new AiCornerSpeedPlanBlendRegion[0];
        public float CornerSpeedPlanBlendAt(float progress)
        {
            if(PackageRules.Finite(progress)&&cornerSpeedPlanBlendRegions!=null)
                foreach(var region in cornerSpeedPlanBlendRegions)
                    if(progress>region.start&&progress<region.end)
                    {
                        float ramp=Math.Min(.008f,(region.end-region.start)*.25f);
                        float weight=Math.Min(1,Math.Min(progress-region.start,region.end-progress)/ramp);
                        return cornerSpeedPlanBlend+(region.blend-cornerSpeedPlanBlend)*weight*weight*(3-2*weight);
                    }
            return cornerSpeedPlanBlend;
        }
        // Opt-in only: use the selected native spline's bounded physical curvature envelope.
        public bool useNativeCurveEnvelope;
        public float coastDeceleration = AiLongitudinalControl.CoastDeceleration;
        public float coastThrottle;
        public AiApproachCoastRegion[] approachCoastRegions = Array.Empty<AiApproachCoastRegion>();
        public float ApproachCoastDecelerationAt(float progress)
        {
            if(approachCoastRegions!=null)
                foreach(var region in approachCoastRegions)
                    if(progress>region.start&&progress<region.end)return region.deceleration;
            return 0;
        }
        // Learned-route steering anticipation. Defaults preserve the accepted
        // shared controller; circuit test settings may tune sharp approaches.
        public float steeringPreviewSeconds = .15f;
        public float steeringPreviewMaximumDistance = 5;
        public bool continuousSteeringPreview;
        public float forceAssistMultiplier = 1;
        public float forceAssistStart;
        public float forceAssistEnd = 1;
        public float ForceAssistAt(float progress,float speed,float humanTarget)
        {
            if(forceAssistMultiplier<=1||!PackageRules.Finite(progress)||!PackageRules.Finite(speed)||!PackageRules.Finite(humanTarget)
                ||progress<=forceAssistStart||progress>=forceAssistEnd||speed<8||humanTarget<=speed)return 1;
            float ramp=Math.Min(.01f,(forceAssistEnd-forceAssistStart)*.25f);
            float region=Math.Min(1,Math.Min(progress-forceAssistStart,forceAssistEnd-progress)/ramp);
            float deficit=Math.Min(1,(humanTarget-speed)/3);
            return 1+(forceAssistMultiplier-1)*region*deficit;
        }
        public bool useRegionalSteeringPreview;
        public float regionalSteeringPreviewStart;
        public float regionalSteeringPreviewEnd = 1;
        public float regionalSteeringPreviewSeconds = .15f;
        public AiSteeringPreviewRegion[] additionalSteeringPreviewRegions = new AiSteeringPreviewRegion[0];
        public float SteeringPreviewAt(float progress)
        {
            if(PackageRules.Finite(progress)&&additionalSteeringPreviewRegions!=null)
                foreach(var region in additionalSteeringPreviewRegions)
                    if(progress>region.start&&progress<region.end)
                    {
                        float regionRamp=Math.Min(.01f,(region.end-region.start)*.25f);
                        float regionWeight=Math.Min(1,Math.Min(progress-region.start,region.end-progress)/regionRamp);
                        return steeringPreviewSeconds+(region.seconds-steeringPreviewSeconds)*regionWeight;
                    }
            if(!useRegionalSteeringPreview||!PackageRules.Finite(progress)||progress<=regionalSteeringPreviewStart||progress>=regionalSteeringPreviewEnd)
                return steeringPreviewSeconds;
            float ramp=Math.Min(.01f,(regionalSteeringPreviewEnd-regionalSteeringPreviewStart)*.25f);
            float weight=Math.Min(1,Math.Min(progress-regionalSteeringPreviewStart,regionalSteeringPreviewEnd-progress)/ramp);
            return steeringPreviewSeconds+(regionalSteeringPreviewSeconds-steeringPreviewSeconds)*weight;
        }
        public float SteeringPreviewMaximumAt(float progress)
        {
            if(PackageRules.Finite(progress)&&additionalSteeringPreviewRegions!=null)
                foreach(var region in additionalSteeringPreviewRegions)
                    if(region.maximumDistance>0&&progress>region.start&&progress<region.end)
                    {
                        float ramp=Math.Min(.01f,(region.end-region.start)*.25f);
                        float weight=Math.Min(1,Math.Min(progress-region.start,region.end-progress)/ramp);
                        return steeringPreviewMaximumDistance+(region.maximumDistance-steeringPreviewMaximumDistance)*weight;
                    }
            return steeringPreviewMaximumDistance;
        }
        public float SteeringPreviewTangentBlendAt(float progress)
        {
            if(continuousSteeringPreview)return 1;
            if(PackageRules.Finite(progress)&&additionalSteeringPreviewRegions!=null)
                foreach(var region in additionalSteeringPreviewRegions)
                    if(region.continuousTangent&&progress>region.start&&progress<region.end)
                    {
                        float ramp=Math.Min(.01f,(region.end-region.start)*.25f);
                        float weight=Math.Min(1,Math.Min(progress-region.start,region.end-progress)/ramp);
                        return weight*weight*(3-2*weight);
                    }
            return 0;
        }
        // Only actual full-throttle samples may use this bounded trajectory
        // tolerance. Brake/lift evidence retains the two-metre match.
        public float humanFullThrottleMatchDistance = 2;
        // A wider lift/brake match requires stronger motion and body alignment.
        // The default preserves all previously published pace behaviour.
        public float humanLiftBrakeMatchDistance = 2;
        // Opt-in tolerance for small PID brake pulses below a matched full-
        // throttle target. The default preserves the accepted native response.
        public float humanFullThrottleBrakeRelease = .01f;
        // Retain the accepted margin by default. A test may match qualified
        // lift/brake pace exactly, never exceed the observed braking envelope.
        public float humanLiftBrakePaceScale = .97f;
        public bool matchHumanBrakingEnvelope;
        public float humanAccelerationPreviewSeconds;
        public float learnedSteeringTangentScale = 1;
        public AiSteeringTangentRegion[] steeringTangentRegions = new AiSteeringTangentRegion[0];
        public float SteeringTangentAt(float progress,bool clearMainLane=false)
        {
            if(PackageRules.Finite(progress)&&steeringTangentRegions!=null)
                foreach(var region in steeringTangentRegions)
                    if(progress>region.start&&progress<region.end&&(!region.clearMainOnly||clearMainLane))
                    {
                        float ramp=Math.Min(.01f,(region.end-region.start)*.25f);
                        float weight=Math.Min(1,Math.Min(progress-region.start,region.end-progress)/ramp);
                        return learnedSteeringTangentScale+(region.scale-learnedSteeringTangentScale)*weight;
                    }
            return learnedSteeringTangentScale;
        }
        // Reduce the native steering response without changing the vehicle's
        // physical steering/grip or its longitudinal controller. Opt-in only.
        public float steeringPidScale = 1;
        public AiSteeringDerivativeRegion[] steeringDerivativeRegions = new AiSteeringDerivativeRegion[0];
        public float SteeringDerivativeAt(float progress)
        {
            if(PackageRules.Finite(progress)&&steeringDerivativeRegions!=null)
                foreach(var region in steeringDerivativeRegions)
                    if(progress>region.start&&progress<region.end)
                    {
                        float ramp=Math.Min(.004f,(region.end-region.start)*.25f);
                        float weight=Math.Min(1,Math.Min(progress-region.start,region.end-progress)/ramp);
                        return 1+(region.scale-1)*weight;
                    }
            return 1;
        }
        // Test the Road Rebel's slide-aware preview on the current selected route.
        public bool useRoadRebelAdaptiveSteering;
        public bool useRoadRebelMotionAlignedPace;
        public bool useRoadRebelLocalBrakeBlend;
        // Opt-in: qualify the local braking blend with the actual body envelope.
        public bool useRoadRebelBodyEnvelopePace;
        public bool useRoadRebelSlideRelease;
        public bool useRoadRebelYawSteering;
        public bool useRoadRebelSmallAngleSteering;
        public bool useRoadRebelApproachCoast;
        public bool useRoadRebelSpatialSteering;
        public AiSteeringTangentRegion[] roadRebelSpatialSteeringRegions = new AiSteeringTangentRegion[0];
        public float RoadRebelSpatialWeightAt(float progress)
        {
            if(PackageRules.Finite(progress)&&roadRebelSpatialSteeringRegions!=null)
                foreach(var region in roadRebelSpatialSteeringRegions)
                    if(progress>region.start&&progress<region.end)
                    {
                        float ramp=Math.Min(.003f,(region.end-region.start)*.25f);
                        return region.scale*Math.Min(1,Math.Min(progress-region.start,region.end-progress)/ramp);
                    }
            return 0;
        }
        public AiApproachLiftRegion[] approachLiftRegions = new AiApproachLiftRegion[0];
        public float ApproachLiftThrottleAt(float progress,float speed)
        {
            if(PackageRules.Finite(progress)&&approachLiftRegions!=null)
                foreach(var region in approachLiftRegions)
                    if(progress>region.start&&progress<region.end)
                    {
                        float ramp=Math.Min(.0035f,(region.end-region.start)*.25f);
                        float weight=Math.Min(1,Math.Min(progress-region.start,region.end-progress)/ramp);
                        float excess=Math.Max(0,Math.Min(1,(speed-region.speed)/1.2f));
                        return 1-weight*excess;
                    }
            return 1;
        }
        // Experimental path-to-yaw controller identified from Conquest motion.
        // It writes only the ordinary native steering input, never car physics.
        public bool useYawRateSteering;
        // Smooth the learned route only inside qualified full-throttle windows.
        // Actual native main/passing/defending curves still require clearance.
        public float learnedFullThrottleSmoothing;
        public bool useQualifiedPaceFallbacks;
        // Explicit Conquest guidance may use the user's recorded wear conditions
        // without claiming equal-condition pace certification. Identity remains strict.
        public bool useConquestHumanPaceGuide;
        public bool useTightOffLineHumanPace;
        // Optional finer search when a traffic route narrowly refuses a learned
        // line. Every candidate still passes the same native footprint checks.
        public bool refineLearnedLineFit;
        public bool extendLearnedLineFit;
        public float[] LearnedLineBlends()
        {
            var standard=refineLearnedLineFit
                ?new[]{.75f,.74f,.7f,.69f,.65f,.6f,.55f,.5f,.25f}
                :new[]{.75f,.74f,.7f,.5f,.25f};
            return extendLearnedLineFit?new[]{.95f,.9f,.85f,.8f}.Concat(standard).ToArray():standard;
        }
        // Extra road reservation can keep auxiliary lanes clear while a stronger
        // human fit is retained through corners. Native hull checks still apply.
        public float learnedLineRoadReserve = 1.35f;
        public float learnedLineOffsetLimit = 2.5f;
        // An empty list preserves the existing whole-lap line fit. Otherwise
        // the measured offset is confined to these authored route stations.
        public AiLearnedLineRegion[] learnedLineRegions = new AiLearnedLineRegion[0];
        // Opt-in local increase to the validated human fit. Tapering keeps the
        // previously accepted line exactly intact outside each selected bend.
        public AiLearnedLineBlendBoostRegion[] learnedLineBlendBoostRegions = new AiLearnedLineBlendBoostRegion[0];
        public AiLearnedLineDelayRegion[] learnedLineDelayRegions = new AiLearnedLineDelayRegion[0];
        public AiLearnedLineOffsetRegion[] learnedLineOffsetRegions = new AiLearnedLineOffsetRegion[0];
        public float LearnedLineOffsetAt(float progress)
        {
            if(PackageRules.Finite(progress)&&learnedLineOffsetRegions!=null)
                foreach(var region in learnedLineOffsetRegions)
                    if(progress>region.start&&progress<region.end)
                    {
                        float phase=(progress-region.start)/(region.end-region.start);
                        float shape=(float)Math.Sin(Math.PI*phase);
                        return region.metres*shape*shape;
                    }
            return 0;
        }
        public float LearnedLineDelayAt(float progress)
        {
            if(PackageRules.Finite(progress)&&learnedLineDelayRegions!=null)
                foreach(var region in learnedLineDelayRegions)
                    if(progress>region.start&&progress<region.end)
                    {
                        float ramp=Math.Min(.02f,(region.end-region.start)*.25f);
                        float weight=Math.Min(1,Math.Min(progress-region.start,region.end-progress)/ramp);
                        return region.metres*weight*weight*(3-2*weight);
                    }
            return 0;
        }
        public float LearnedLineBlendAt(float progress,float baseBlend)
        {
            if(PackageRules.Finite(progress)&&learnedLineBlendBoostRegions!=null)
                foreach(var region in learnedLineBlendBoostRegions)
                    if(progress>region.start&&progress<region.end)
                    {
                        float ramp=Math.Min(.02f,(region.end-region.start)*.25f);
                        float weight=Math.Min(1,Math.Min(progress-region.start,region.end-progress)/ramp);
                        weight=weight*weight*(3-2*weight);
                        return Math.Max(0,Math.Min(1,baseBlend+region.extraBlend*weight));
                    }
            return baseBlend;
        }
        public float LearnedLineWeightAt(float progress)
        {
            if(learnedLineRegions==null||learnedLineRegions.Length==0)return 1;
            if(!PackageRules.Finite(progress))return 0;
            foreach(var region in learnedLineRegions)
            {
                if(progress<=region.start||progress>=region.end)continue;
                float taper=Math.Min(.02f,(region.end-region.start)*.25f);
                float edgeDistance=Math.Min(progress-region.start,region.end-progress);
                float weight=Math.Min(1,edgeDistance/taper);
                return weight*weight*(3-2*weight);
            }
            return 0;
        }
        public float trafficCaution = 0;
        // Zero uses the automatic speed- and draft-dependent passing distance.
        public float passPullOutMetres;
        public const float MaxPassPullOutMetres = 60;
        public float trafficLaneScale = 1;
        public bool overrideTrafficAggression;
        public float trafficAggression = 1;
        // False in existing assets/packages keeps defensive driving on.
        public bool disableDefensiveLine;
        public AiDefensiveLaneExclusion[] defensiveLaneExclusions = Array.Empty<AiDefensiveLaneExclusion>();
        public int DefensiveLaneMaskAt(float progress,int validatedMask)
        {
            if(defensiveLaneExclusions!=null)
                foreach(var exclusion in defensiveLaneExclusions)
                    if(progress>=exclusion.start&&progress<exclusion.end)
                        return validatedMask&~(1<<(exclusion.side+1));
            return validatedMask;
        }
        public float ResolvedTrafficAggression { get { return overrideTrafficAggression ? trafficAggression : 1; } }
        public string referenceVehicle;
        public float referenceLapSeconds;

        public float ResolveVehicleCeiling(float nativeReference,int level)
        {
            Check(nativeReference,5,100,"native vehicle AI reference");
            if(level<0||level>4)throw new ArgumentException("Invalid AI level.");
            return allowHigherSpeed?100:nativeReference;
        }

        public static void Validate(AiRaceSettings s)
        {
            if(s==null || s.pacePercent==null || s.pacePercent.Length!=5)
                throw new ArgumentException("Racing AI needs five ordered pace percentages (Amateur through Superstar).");
            float previous=0;
            foreach(float p in s.pacePercent)
            { if(!PackageRules.Finite(p)||p<30||p>100||p<previous)throw new ArgumentException("AI pace percentages must increase within 30–100%.");previous=p; }
            if(s.pacePercent[4]!=100)throw new ArgumentException("Superstar is the 100% reference pace.");
            Check(s.maximumSpeed,5,100,"maximum speed");Check(s.lateralAcceleration,1,60,"lateral acceleration");
            if(s.lateralAccelerationRegions!=null)
            {
                if(s.lateralAccelerationRegions.Length>8)throw new ArgumentException("Too many lateral acceleration regions.");
                float previousEnd=-1;
                foreach(var region in s.lateralAccelerationRegions)
                {
                    if(region==null)throw new ArgumentException("Missing lateral acceleration region.");
                    Check(region.start,0,1,"lateral acceleration region start");
                    Check(region.end,0,1,"lateral acceleration region end");
                    Check(region.acceleration,1,60,"regional lateral acceleration");
                    if(region.start<previousEnd||region.end<=region.start)
                        throw new ArgumentException("Lateral acceleration regions must be ordered and disjoint.");
                    previousEnd=region.end;
                }
            }
            if(s.plannedSpeedAlignmentRegions!=null)
            {
                if(s.plannedSpeedAlignmentRegions.Length>8)throw new ArgumentException("Too many planned-speed alignment regions.");
                float previousEnd=-1;
                foreach(var region in s.plannedSpeedAlignmentRegions)
                {
                    if(region==null)throw new ArgumentException("Missing planned-speed alignment region.");
                    Check(region.start,0,1,"planned-speed alignment region start");
                    Check(region.end,0,1,"planned-speed alignment region end");
                    Check(region.tolerance,DefaultPlannedSpeedAlignmentTolerance,2.5f,"regional planned-speed alignment tolerance");
                    if(region.start<previousEnd||region.end<=region.start)
                        throw new ArgumentException("Planned-speed alignment regions must be ordered and disjoint.");
                    previousEnd=region.end;
                }
            }
            Check(s.brakingDeceleration,1,60,"braking deceleration");Check(s.acceleration,1,40,"acceleration");
            Check(s.brakingMargin,0,30,"braking margin");Check(s.trafficCaution,0,3,"traffic caution");
            if(s.brakingMarginRegions!=null)
            {
                if(s.brakingMarginRegions.Length>8)throw new ArgumentException("Too many braking margin regions.");
                float previousEnd=-1;
                foreach(var region in s.brakingMarginRegions)
                {
                    if(region==null)throw new ArgumentException("Missing braking margin region.");
                    Check(region.start,0,1,"braking margin region start");
                    Check(region.end,0,1,"braking margin region end");
                    Check(region.metres,0,30,"regional braking margin");
                    if(region.start<previousEnd||region.end<=region.start)
                        throw new ArgumentException("Braking margin regions must be ordered and disjoint.");
                    previousEnd=region.end;
                }
            }
            Check(s.cornerSpeedPlanBlend,0,1,"corner speed plan blend");
            if(s.cornerSpeedPlanBlendRegions!=null)
            {
                if(s.cornerSpeedPlanBlendRegions.Length>8)throw new ArgumentException("Too many corner speed plan blend regions.");
                float previousEnd=-1;
                foreach(var region in s.cornerSpeedPlanBlendRegions)
                {
                    if(region==null)throw new ArgumentException("Missing corner speed plan blend region.");
                    Check(region.start,0,1,"corner speed plan blend region start");
                    Check(region.end,0,1,"corner speed plan blend region end");
                    Check(region.blend,0,1,"regional corner speed plan blend");
                    if(region.start<previousEnd||region.end<=region.start)
                        throw new ArgumentException("Corner speed plan blend regions must be ordered and disjoint.");
                    previousEnd=region.end;
                }
            }
            Check(s.trafficLaneScale,.8f,1,"traffic lane spacing scale");
            if(s.defensiveLaneExclusions!=null)
            {
                if(s.defensiveLaneExclusions.Length>8)throw new ArgumentException("Too many defensive lane exclusions.");
                float previousEnd=0;
                foreach(var exclusion in s.defensiveLaneExclusions)
                {
                    if(exclusion==null)throw new ArgumentException("Missing defensive lane exclusion.");
                    Check(exclusion.start,0,1,"defensive lane exclusion start");
                    Check(exclusion.end,0,1,"defensive lane exclusion end");
                    if(exclusion.start<previousEnd||exclusion.end<=exclusion.start||Math.Abs((long)exclusion.side)!=1)
                        throw new ArgumentException("Defensive lane exclusions must be ordered, disjoint, and identify one side.");
                    previousEnd=exclusion.end;
                }
            }
            Check(s.coastDeceleration,0,40,"coast deceleration");
            Check(s.coastThrottle,0,.35f,"coast throttle");
            if(s.approachCoastRegions!=null)
            {
                if(s.approachCoastRegions.Length>8)throw new ArgumentException("Too many approach coast regions.");
                float previousEnd=0;
                foreach(var region in s.approachCoastRegions)
                {
                    if(region==null)throw new ArgumentException("Missing approach coast region.");
                    Check(region.start,0,1,"approach coast start");
                    Check(region.end,0,1,"approach coast end");
                    Check(region.deceleration,AiLongitudinalControl.CoastDeceleration,40,"approach coast deceleration");
                    if(region.start<previousEnd||region.end<=region.start)
                        throw new ArgumentException("Approach coast regions must be ordered and disjoint.");
                    previousEnd=region.end;
                }
            }
            Check(s.steeringPreviewSeconds,0,.35f,"steering preview time");
            Check(s.steeringPreviewMaximumDistance,0,10,"steering preview distance");
            Check(s.forceAssistMultiplier,1,1.15f,"AI force assist");
            Check(s.forceAssistStart,0,1,"AI force assist start");
            Check(s.forceAssistEnd,0,1,"AI force assist end");
            if(s.forceAssistEnd<=s.forceAssistStart)throw new ArgumentException("AI force assist interval must be ordered.");
            Check(s.regionalSteeringPreviewStart,0,1,"regional steering start");
            Check(s.regionalSteeringPreviewEnd,0,1,"regional steering end");
            Check(s.regionalSteeringPreviewSeconds,0,.35f,"regional steering preview");
            if(s.regionalSteeringPreviewEnd<=s.regionalSteeringPreviewStart)throw new ArgumentException("Regional steering interval must be ordered.");
            if(s.additionalSteeringPreviewRegions!=null)
            {
                if(s.additionalSteeringPreviewRegions.Length>8)throw new ArgumentException("Too many steering regions.");
                float previousEnd=-1;
                foreach(var region in s.additionalSteeringPreviewRegions)
                {
                    if(region==null)throw new ArgumentException("Missing steering region.");
                    Check(region.start,0,1,"steering region start");Check(region.end,0,1,"steering region end");Check(region.seconds,0,.35f,"steering region preview");
                    Check(region.maximumDistance,0,10,"steering region maximum distance");
                    if(region.end<=region.start||region.start<previousEnd||(s.useRegionalSteeringPreview&&region.start<s.regionalSteeringPreviewEnd&&region.end>s.regionalSteeringPreviewStart))
                        throw new ArgumentException("Steering regions must be ordered and disjoint.");
                    previousEnd=region.end;
                }
            }
            Check(s.humanFullThrottleMatchDistance,2,3,"human full-throttle trajectory distance");
            Check(s.humanLiftBrakeMatchDistance,2,2.5f,"human lift/brake trajectory distance");
            Check(s.humanFullThrottleBrakeRelease,.01f,.2f,"human full-throttle brake release");
            Check(s.humanLiftBrakePaceScale,.9f,1,"human lift/brake pace scale");
            Check(s.humanAccelerationPreviewSeconds,0,.2f,"human acceleration preview");
            Check(s.learnedSteeringTangentScale,0,1,"learned steering tangent scale");
            if(s.steeringTangentRegions!=null)
            {
                if(s.steeringTangentRegions.Length>16)throw new ArgumentException("Too many steering tangent regions.");
                float previousEnd=-1;
                foreach(var region in s.steeringTangentRegions)
                {
                    if(region==null)throw new ArgumentException("Missing steering tangent region.");
                    Check(region.start,0,1,"steering tangent start");Check(region.end,0,1,"steering tangent end");Check(region.scale,0,1,"steering tangent scale");
                    if(region.end<=region.start||region.start<previousEnd)throw new ArgumentException("Steering tangent regions must be ordered and disjoint.");
                    previousEnd=region.end;
                }
            }
            Check(s.steeringPidScale,.1f,1,"steering PID scale");
            CheckSteeringRegions(s.roadRebelSpatialSteeringRegions,.65f,"spatial steering");
            if(s.approachLiftRegions!=null)
            {
                if(s.approachLiftRegions.Length>8)throw new ArgumentException("Too many approach lift regions.");
                float previousEnd=0;
                foreach(var region in s.approachLiftRegions)
                {
                    if(region==null)throw new ArgumentException("Missing approach lift region.");
                    Check(region.start,0,1,"approach lift start");
                    Check(region.end,0,1,"approach lift end");
                    Check(region.speed,12,40,"approach lift speed");
                    if(region.start<previousEnd||region.end<=region.start)
                        throw new ArgumentException("Approach lift regions must be ordered and disjoint.");
                    previousEnd=region.end;
                }
            }
            if(s.steeringDerivativeRegions!=null)
            {
                if(s.steeringDerivativeRegions.Length>8)throw new ArgumentException("Too many steering derivative regions.");
                float previousEnd=0;
                foreach(var region in s.steeringDerivativeRegions)
                {
                    if(region==null)throw new ArgumentException("Missing steering derivative region.");
                    Check(region.start,0,1,"steering derivative start");
                    Check(region.end,0,1,"steering derivative end");
                    Check(region.scale,0,1,"steering derivative scale");
                    if(region.start<previousEnd||region.end<=region.start)
                        throw new ArgumentException("Steering derivative regions must be ordered and disjoint.");
                    previousEnd=region.end;
                }
            }
            Check(s.learnedFullThrottleSmoothing,0,1,"learned full-throttle smoothing");
            Check(s.learnedLineRoadReserve,1.35f,2.5f,"learned line road reserve");
            Check(s.learnedLineOffsetLimit,1,2.5f,"learned line offset limit");
            if(s.learnedLineDelayRegions!=null)
            {
                if(s.learnedLineDelayRegions.Length>8)throw new ArgumentException("Too many learned line delay regions.");
                float previousEnd=-1;
                foreach(var region in s.learnedLineDelayRegions)
                {
                    if(region==null)throw new ArgumentException("Missing learned line delay region.");
                    Check(region.start,0,1,"learned line delay start");Check(region.end,0,1,"learned line delay end");
                    Check(region.metres,0,10,"learned line delay");
                    if(region.start<previousEnd||region.end<=region.start)
                        throw new ArgumentException("Learned line delay regions must be ordered and disjoint.");
                    previousEnd=region.end;
                }
            }
            if(s.learnedLineRegions!=null)
            {
                if(s.learnedLineRegions.Length>8)throw new ArgumentException("Too many learned line regions.");
                float previousEnd=0;
                foreach(var region in s.learnedLineRegions)
                {
                    if(region==null)throw new ArgumentException("Missing learned line region.");
                    Check(region.start,0,1,"learned line region start");
                    Check(region.end,0,1,"learned line region end");
                    if(region.start<previousEnd||region.end<=region.start)
                        throw new ArgumentException("Learned line regions must be ordered and disjoint.");
                    previousEnd=region.end;
                }
            }
            if(s.learnedLineOffsetRegions!=null)
            {
                if(s.learnedLineOffsetRegions.Length>8)throw new ArgumentException("Too many learned line offset regions.");
                float previousEnd=0;
                foreach(var region in s.learnedLineOffsetRegions)
                {
                    if(region==null)throw new ArgumentException("Missing learned line offset region.");
                    Check(region.start,0,1,"learned line offset start");
                    Check(region.end,0,1,"learned line offset end");
                    Check(region.metres,-2,2,"learned line offset");
                    if(region.start<previousEnd||region.end-region.start<.015f)
                        throw new ArgumentException("Learned line offset regions must be ordered, disjoint and at least 1.5 percent of a lap wide.");
                    previousEnd=region.end;
                }
            }
            if(s.learnedLineBlendBoostRegions!=null)
            {
                if(s.learnedLineBlendBoostRegions.Length>8)throw new ArgumentException("Too many learned line blend regions.");
                float previousEnd=0;
                foreach(var region in s.learnedLineBlendBoostRegions)
                {
                    if(region==null)throw new ArgumentException("Missing learned line blend region.");
                    Check(region.start,0,1,"learned line blend start");
                    Check(region.end,0,1,"learned line blend end");
                    Check(region.extraBlend,-.25f,.25f,"learned line blend adjustment");
                    if(region.start<previousEnd||region.end<=region.start)
                        throw new ArgumentException("Learned line blend regions must be ordered and disjoint.");
                    previousEnd=region.end;
                }
            }
            Check(s.passPullOutMetres,0,MaxPassPullOutMetres,"pass pull-out distance");
            Check(s.trafficAggression,0,1,"traffic aggression");
            Check(s.referenceLapSeconds,0,3600,"reference lap time");
            if(s.referenceLapSeconds>0&&string.IsNullOrEmpty(s.referenceVehicle))throw new ArgumentException("A reference lap must identify its vehicle.");
        }
        private static void CheckSteeringRegions(AiSteeringTangentRegion[] regions,float maxWeight,string name)
        {
            if(regions==null)return;
            if(regions.Length>8)throw new ArgumentException("Too many "+name+" regions.");
            float previousEnd=0;
            foreach(var region in regions)
            {
                if(region==null)throw new ArgumentException("Missing "+name+" region.");
                Check(region.start,0,1,name+" start");
                Check(region.end,0,1,name+" end");
                Check(region.scale,0,maxWeight,name+" weight");
                if(region.start<previousEnd||region.end<=region.start)
                    throw new ArgumentException(name+" regions must be ordered and disjoint.");
                previousEnd=region.end;
            }
        }
        private static void Check(float v,float lo,float hi,string name)
        { if(!PackageRules.Finite(v)||v<lo||v>hi)throw new ArgumentException("Invalid AI "+name+"."); }
    }

    public static class AiLongitudinalControl
    {
        // The route envelope limits motion speed, not its projection onto the
        // car's heading. During a racing slide that projection can hide several
        // metres/second of overspeed and make a traffic push cancel braking.
        // Keep the existing signed-forward walking/reverse branch unchanged.
        public static float NudgeSpeed(float forwardSpeed,float motionSpeed)
        {return forwardSpeed>=4?motionSpeed:forwardSpeed;}

        // A fixed brake strip assumes a clean entry. In a pack a slower car
        // spends longer on the same strip, compounding any speed lost in traffic.
        public static float SilverstonePackBrake(bool brusso,float progress,float speed,float planned,float cap,float trafficLimit)
        {
            bool hairpin=progress>=.315f && progress<=.345f;
            if(!hairpin && !(brusso && progress>=.10f && progress<=.12f))return 1;
            if(!PackageRules.Finite(speed)||speed<=0||!(speed<trafficLimit))return 1;
            // The Brusso lifts after both brake strips. Allow for that coast
            // using its current route plan. Preserve the other cars' release.
            float release=brusso ? .85f*Math.Min(planned,cap) : Math.Min(12f,.7f*cap);
            if(!PackageRules.Finite(release)||release<=0)return 1;
            return Math.Max(0,Math.Min(1,(speed-release)*.5f));
        }

        public static float OnlinePushSpeedTarget(float target, AiCornerApproach corner, float deceleration, float brakingMargin)
        {
            if (corner.action != AiCornerAction.Brake || !(corner.radius > 0 && corner.radius <= AiRacePlan.TightCornerRadius)
                || !(corner.turnRadians >= .85f) || !(corner.minimumSpeed > 0) || !PackageRules.Finite(corner.minimumSpeed)
                || !(corner.apexDistance >= 0) || !PackageRules.Finite(corner.apexDistance)
                || !(deceleration > 0) || !PackageRules.Finite(deceleration)
                || !(brakingMargin >= 0) || !PackageRules.Finite(brakingMargin))
                return target;
            // Close traffic can disable the native proximity radar without
            // removing the tight corner's braking envelope. Use the remaining
            // distance so the pack can still carry speed down the approach.
            double apexSpeed = corner.minimumSpeed + Math.Max(2, corner.minimumSpeed * .15f);
            float distance = Math.Max(0, corner.apexDistance - brakingMargin);
            return (float)Math.Min(target, Math.Sqrt(apexSpeed * apexSpeed + 2d * deceleration * distance));
        }

        public static float BlendCornerSpeedTarget(float existingTarget,float plannedTarget,float blend)
        {
            if(!PackageRules.Finite(existingTarget)||!PackageRules.Finite(plannedTarget)||!PackageRules.Finite(blend)
                ||existingTarget<0||plannedTarget<0||blend<0||blend>1||blend==0)return existingTarget;
            if(blend==1)return plannedTarget;
            // Keep interpolation inside both valid endpoints, including when a
            // stricter route cap is selected. Double arithmetic avoids overflow
            // from valid large float inputs and preserves exact endpoint policy.
            double target=(double)existingTarget+((double)plannedTarget-existingTarget)*blend;
            return (float)Math.Max(Math.Min(existingTarget,plannedTarget),Math.Min(Math.Max(existingTarget,plannedTarget),target));
        }
        public static float HumanCornerFloor(float nativeTarget,float maximum,float planned,float radius,float measuredAcceleration,float observedSpeed)
        {
            if(!PackageRules.Finite(nativeTarget)||!PackageRules.Finite(maximum)||!PackageRules.Finite(planned)
                ||!PackageRules.Finite(radius)||!PackageRules.Finite(measuredAcceleration)||!PackageRules.Finite(observedSpeed)
                ||radius<=0||measuredAcceleration<=0)return nativeTarget;
            float physical=(float)Math.Sqrt(radius*measuredAcceleration);
            return Math.Max(nativeTarget,Math.Min(nativeTarget+2,Math.Min(maximum,Math.Min(planned,Math.Min(physical,observedSpeed*.97f)))));
        }
        public const float CoastDeceleration=8;
        public static bool ShouldCommitHumanThrottle(float speed,float target,float brake,bool trafficThreat,float brakeTolerance=.01f)
        {
            return !trafficThreat&&PackageRules.Finite(speed)&&PackageRules.Finite(target)&&PackageRules.Finite(brake)
                &&PackageRules.Finite(brakeTolerance)&&brakeTolerance>=.01f&&brakeTolerance<=.2f
                &&speed>8&&target>speed&&brake>=0&&brake<=brakeTolerance;
        }
        public static float HumanBrakingCornerFloor(float nativeTarget,float maximum,float planned,float radius,float measuredAcceleration,float observedSpeed)
        {
            if(!PackageRules.Finite(nativeTarget)||!PackageRules.Finite(maximum)||!PackageRules.Finite(planned)
                ||!PackageRules.Finite(radius)||!PackageRules.Finite(measuredAcceleration)||!PackageRules.Finite(observedSpeed)
                ||radius<=0||measuredAcceleration<=0)return nativeTarget;
            // Remove duplicate angle-based braking only up to the conservative
            // selected-route envelope and measured cornering capacity.
            float physical=(float)Math.Sqrt(radius*measuredAcceleration);
            return Math.Max(nativeTarget,Math.Min(maximum,Math.Min(planned,Math.Min(physical,observedSpeed*.97f))));
        }
        public static bool ShouldLiftForCorner(float speed,float cornerSpeed,float apexDistance,bool trafficThreat,bool wallThreat,bool measuredCurrentPace=false,float coastDeceleration=CoastDeceleration)
        {
            if(trafficThreat||wallThreat||!PackageRules.Finite(speed)||!PackageRules.Finite(cornerSpeed)
                ||!PackageRules.Finite(apexDistance)||speed<=5||cornerSpeed<=0||apexDistance<0)return false;
            // A qualified local pace target already contains the human's
            // future braking envelope. It is due at the current position;
            // projecting another coast-down to the apex delays braking twice.
            if(measuredCurrentPace)return speed<=cornerSpeed+Math.Max(.5f,cornerSpeed*.02f);
            // Barcelona's qualified Vost lap loses roughly 10..16 units/s^2
            // while lifting. Use 8 for a conservative forecast, retaining a
            // short distance reserve and braking for a significant apex excess.
            float distance=Math.Max(0,apexDistance-3);
            float predictedSquared=Math.Max(0,speed*speed-2*coastDeceleration*distance);
            float acceptable=cornerSpeed+Math.Max(2,cornerSpeed*.15f);
            return predictedSquared<=acceptable*acceptable;
        }
        public static float CornerEntryGain(float minimumSpeed,float referenceSpeed,bool fighting)
        {
            if(fighting||!PackageRules.Finite(minimumSpeed)||!PackageRules.Finite(referenceSpeed)||referenceSpeed<=0)return 0;
            // Hairpins retain the native approach. Apply progressively more
            // entry recovery only as the bend's safe pace approaches cruise.
            return Math.Max(0,Math.Min(1,(minimumSpeed/referenceSpeed-.45f)/.25f));
        }
        public static float CornerEntryTarget(float plannedTarget,float nativeTarget,float distanceToCorner)
        {
            if(!PackageRules.Finite(plannedTarget)||!PackageRules.Finite(nativeTarget)||!PackageRules.Finite(distanceToCorner))return nativeTarget;
            if(plannedTarget<=nativeTarget)return plannedTarget;
            if(distanceToCorner<=2)return nativeTarget;
            // Recover a bounded part of the duplicate lookahead slowdown on
            // entry. Keep the calibrated native apex speed: the authored lateral
            // limit alone is not a measured tyre-grip guarantee for every car.
            float entry=Math.Min(1,(distanceToCorner-2)/12);
            return nativeTarget+Math.Min(2,(plannedTarget-nativeTarget)*.25f)*entry;
        }
        public static bool ShouldCoast(float speed,float plannedTarget,float nativeTarget,bool trafficThreat,bool wallThreat)
        {
            return !trafficThreat&&!wallThreat&&PackageRules.Finite(speed)&&PackageRules.Finite(plannedTarget)
                &&PackageRules.Finite(nativeTarget)&&speed>5&&nativeTarget<speed-.25f
                &&speed-nativeTarget<=6&&plannedTarget>=speed-2;
        }
    }

    // Spatial passing geometry must remain stable when pace settings change.
    // Reuse the proven conservative envelope only to taper offsets at bends;
    // each actual racing/passing speed plan still uses the edited pace values.
    public sealed class AiPassingPlan
    {
        public readonly AiRacePlan Geometry;
        private readonly float maximum;
        public AiPassingPlan(TrackData track)
        {
            Geometry=new AiRacePlan(track,new AiRaceSettings{maximumSpeed=45,allowHigherSpeed=true,
                lateralAcceleration=26,brakingDeceleration=18,acceleration=10},100,4);
            maximum=Geometry.Speed.Max();
        }
        public float Weight(Point3 position,float lookahead)
        {return Math.Max(0,Math.Min(1,(Geometry.Target(position,lookahead)/maximum-.6f)/.3f));}

        public TrackData BuildLane(TrackData track, AiRaceSettings settings, int lane, bool defensive)
        {
            var source = Geometry.Positions;
            var caps = track.ai?.racing == null ? null : new AiSpeedProfile(track.ai);
            float offset = lane * (defensive ? AiTrafficPlanner.DefensiveLaneOffset : AiTrafficPlanner.LaneOffset) * settings.trafficLaneScale;
            var points = AiLineBuilder.Offset(source, offset);
            var knots = new AiKnot[points.Length];
            for (int i = 0; i < points.Length; i++)
            {
                float weight = defensive ? 1 : Weight(source[i], 15);
                knots[i] = new AiKnot
                {
                    position = new Point3(source[i].x + (points[i].x - source[i].x) * weight,
                        0, source[i].z + (points[i].z - source[i].z) * weight),
                    maximumSpeed = caps == null ? 100 : caps.Project(source[i]).maximumSpeed
                };
            }
            return track.WithAi(new AiTrackKnowledge { maximumSpacing = track.ai?.maximumSpacing ?? 4, racing = settings, knots = knots });
        }
    }

    // Closed-loop kinematic envelope. Reuses the existing authored polyline and
    // speed projection; native steering, traffic radars and physics still drive.
    public sealed class AiRacePlan
    {
        internal const float TightCornerRadius = 18;
        public const string Algorithm="closed-distance-envelope-v2";
        public const int Superstar=4;
        public static readonly string[] LevelNames={"Amateur","Pro-Am","Pro","Master","Superstar"};

        public static bool MatchesDifficulty(string[] required,string[] disallowed,string[] expected,string[] excluded)
        {
            return ((required?.Length??0)>0||(disallowed?.Length??0)>0)
                &&SameDifficultyTags(required,expected)&&SameDifficultyTags(disallowed,excluded);
        }
        private static bool SameDifficultyTags(string[] a,string[] b)
        {
            if((a?.Length??0)!=(b?.Length??0))return false;
            return a==null||a.Length==0||!a.Except(b).Any()&&!b.Except(a).Any();
        }

        // Percentage below the Superstar straight reference at which drive
        // is released. No change to throttle strength or corner targets.
        private static readonly int[] StraightReductions={16,8,4,2,0};
        public static int StraightReductionPercent(int level)
        {
            if(level<0||level>Superstar)throw new ArgumentOutOfRangeException(nameof(level));
            return StraightReductions[level];
        }
        public static float StraightLimit(int level,float reference)
        {
            return level==Superstar?float.PositiveInfinity:reference*(100-StraightReductionPercent(level))/100f;
        }

        public static bool ShouldLiftOnStraight(float speed,float limit,float steer,float target,float cornerDistance)
        {
            return speed>=limit && Math.Abs(steer)<.1f && target>=limit
                && cornerDistance>speed;
        }

        // Native config also contains Any and Custom. Bind by its untranslated
        // name, never by an array offset that can select one of those entries.
        public static int NativeDifficultyIndex(string[] nativeNames,int customIndex,int level)
        {
            if(nativeNames==null||level<0||level>=LevelNames.Length)throw new ArgumentException("Invalid AI level.");
            int selected=-1;
            for(int i=0;i<nativeNames.Length;i++)
            {
                if(i==customIndex||nativeNames[i]!=LevelNames[level])continue;
                if(selected>=0)throw new ArgumentException("Ambiguous native AI difficulty: "+LevelNames[level]);
                selected=i;
            }
            if(selected<0)throw new ArgumentException("Missing native AI difficulty: "+LevelNames[level]);
            return selected;
        }
        private readonly AiTrackKnowledge knowledge;
        public readonly float[] Distance, Speed;
        public readonly float Length, EstimatedLapSeconds;
        public readonly float CornerFactor;
        public readonly bool UsesNativeCurveEnvelope;
        private readonly Point3[] points;
        private readonly float[] signedCurvature;
        private readonly TrackData track;
        private readonly float conservativeLateral;
        private readonly AiSpeedProfile projection;
        public Point3[] Positions {get{return (Point3[])points.Clone();}}

        public AiRacePlan(TrackData track,AiRaceSettings settings,float vehicleMaximum,int level)
            :this(track,settings,vehicleMaximum,level,1){}
        public AiRacePlan(TrackData track,AiRaceSettings settings,float vehicleMaximum,int level,float cornerFactor)
            :this(track,settings,vehicleMaximum,level,cornerFactor,null){}
        public AiRacePlan(TrackData track,AiRaceSettings settings,float vehicleMaximum,int level,float cornerFactor,AiNativeCurveEnvelope nativeCurve,float lateralAccelerationCeiling=float.MaxValue)
        {
            AiRaceSettings.Validate(settings);
            if(level<0||level>4||!PackageRules.Finite(vehicleMaximum)||vehicleMaximum<5||vehicleMaximum>100)
                throw new ArgumentException("Invalid AI level or native vehicle maximum.");
            if(!PackageRules.Finite(cornerFactor)||cornerFactor<.25f||cornerFactor>1)throw new ArgumentException("Invalid AI corner margin.");
            if(!PackageRules.Finite(lateralAccelerationCeiling)||lateralAccelerationCeiling<=0)
                throw new ArgumentException("Invalid AI lateral acceleration ceiling.");
            CornerFactor=cornerFactor;
            this.track=track;conservativeLateral=Math.Min(26,settings.lateralAcceleration*cornerFactor);
            var authored=track.ai!=null ? track.ai.knots.Select(k=>k.position).ToArray() : track.centreline;
            if(authored==null||authored.Length<4||authored.Length>2048)throw new ArgumentException("AI plan needs a bounded closed route.");
            points=AiLineBuilder.Densify(authored,track.ai==null?4:track.ai.maximumSpacing,AiLineBuilder.RacingMaximumPoints);
            if(nativeCurve!=null&&!settings.useNativeCurveEnvelope)throw new ArgumentException("Native curve envelope requires explicit opt-in.");
            float[] nativeMaximum=null;
            var nativeCurvature=nativeCurve==null?null:nativeCurve.ForPoints(points,out nativeMaximum);
            UsesNativeCurveEnvelope=nativeCurvature!=null;
            var authoredCaps=track.ai!=null&&track.ai.racing!=null?new AiSpeedProfile(track.ai):null;
            int n=points.Length;Distance=new float[n+1];Speed=new float[n];signedCurvature=new float[n];
            float maximum=Math.Min(settings.maximumSpeed,vehicleMaximum);
            for(int i=0;i<n;i++)
                Distance[i+1]=Distance[i]+(float)Math.Sqrt(AiSpeedProfile.DistanceSquared(points[i],points[(i+1)%n]));
            Length=Distance[n];
            for(int i=0;i<n;i++)
            {
                // Use a physical neighbourhood rather than a single tiny
                // densification edge. This avoids fictitious curvature spikes
                // while keeping braking stations close enough on long straights.
                int previous=(i+n-1)%n,next=(i+1)%n;double behind=0,ahead=0;
                for(int k=0;k<n-2;k++){int j=(previous+n-1)%n;behind+=Math.Sqrt(AiSpeedProfile.DistanceSquared(points[previous],points[(previous+1)%n]));if(behind>=8)break;previous=j;}
                for(int k=0;k<n-2;k++){int j=(next+1)%n;ahead+=Math.Sqrt(AiSpeedProfile.DistanceSquared(points[(next+n-1)%n],points[next]));if(ahead>=8)break;next=j;}
                var a=points[previous];var b=points[i];var c=points[next];
                double ab=Math.Sqrt(AiSpeedProfile.DistanceSquared(a,b)),bc=Math.Sqrt(AiSpeedProfile.DistanceSquared(b,c)),ac=Math.Sqrt(AiSpeedProfile.DistanceSquared(a,c));
                if(ab<.1||bc<.1)throw new ArgumentException("Degenerate racing AI route.");
                double cross=Math.Abs((b.x-a.x)*(double)(c.z-b.z)-(b.z-a.z)*(double)(c.x-b.x));
                double curvature=ac<.001 ? 1 : 2*cross/(ab*bc*ac);
                signedCurvature[i]=(float)(curvature*Math.Sign((b.x-a.x)*(double)(c.z-b.z)-(b.z-a.z)*(double)(c.x-b.x)));
                if(nativeCurvature!=null){signedCurvature[i]=nativeCurvature[i];curvature=nativeMaximum[i];}
                float localLateral=settings.LateralAccelerationAt(Distance[i]/Length);
                float lateral=localLateral*cornerFactor;
                // The conservative plan keeps its established corner ceiling;
                // regional race pace must not raise its traffic safety target.
                if(localLateral>settings.lateralAcceleration)
                    lateral=Math.Min(lateral,lateralAccelerationCeiling);
                float cap=(float)Math.Sqrt(lateral/Math.Max(curvature,.00001));
                // Legacy 15-unit cruise metadata is never promoted into a racing cap.
                if(authoredCaps!=null)cap=Math.Min(cap,authoredCaps.Project(b).maximumSpeed);
                Speed[i]=Math.Max(5,Math.Min(maximum,cap));
            }
            // A full reverse/forward relaxation covers braking/acceleration over
            // the seam and multiple short segments, including very short loops.
            for(int pass=0;pass<2;pass++)
            {
                for(int k=2*n-1;k>=0;k--)
                {int i=k%n,j=(i+1)%n;float ds=Distance[i+1]-Distance[i];Speed[i]=Math.Min(Speed[i],(float)Math.Sqrt(Speed[j]*Speed[j]+2*settings.brakingDeceleration*ds));}
                for(int k=0;k<2*n;k++)
                {int i=k%n,j=(i+1)%n;float ds=Distance[i+1]-Distance[i];Speed[j]=Math.Min(Speed[j],(float)Math.Sqrt(Speed[i]*Speed[i]+2*settings.acceleration*ds));}
            }
            if(level<Superstar)
            {
                float limit=Math.Max(5,StraightLimit(level,maximum));
                for(int i=0;i<n;i++)Speed[i]=Math.Min(Speed[i],limit);
            }
            knowledge=new AiTrackKnowledge {maximumSpacing=track.ai==null?4:track.ai.maximumSpacing,racing=settings,
                knots=points.Select((p,i)=>new AiKnot {position=p,maximumSpeed=Speed[i]}).ToArray()};
            projection=new AiSpeedProfile(knowledge,true);
            for(int i=0;i<n;i++)EstimatedLapSeconds+=2*(Distance[i+1]-Distance[i])/(Speed[i]+Speed[(i+1)%n]);
        }
        public AiProfileSample Project(Point3 position) {return projection.Project(position);}
        public void Ahead(Point3 position,float advance,out Point3 target,out Point3 forward,bool continuousForward=false)
        {Ahead(position,advance,out target,out forward,continuousForward?1f:0f);}

        public void Ahead(Point3 position,float advance,out Point3 target,out Point3 forward,float tangentBlend)
        {
            Point3 axis;float lateral,distance;RoadFrame(position,out axis,out lateral,out distance);
            float station=(distance+advance)%Length;if(station<0)station+=Length;
            int i=Array.BinarySearch(Distance,station);if(i<0)i=~i-1;i=Math.Min(points.Length-1,Math.Max(0,i));
            float ds=Distance[i+1]-Distance[i],t=(station-Distance[i])/ds;var a=points[i];var b=points[(i+1)%points.Length];
            target=new Point3(a.x+(b.x-a.x)*t,0,a.z+(b.z-a.z)*t);forward=new Point3((b.x-a.x)/ds,0,(b.z-a.z)/ds);
            if(tangentBlend>0)
            {
                // Interpolate shared knot directions, so crossing a planning
                // segment cannot abruptly change the steering preview angle.
                // The target remains on the same validated route segment.
                var before=points[(i+points.Length-1)%points.Length];
                var after=points[(i+2)%points.Length];
                float ax=b.x-before.x,az=b.z-before.z,bx=after.x-a.x,bz=after.z-a.z;
                float al=(float)Math.Sqrt(ax*ax+az*az),bl=(float)Math.Sqrt(bx*bx+bz*bz);
                if(al>.0001f&&bl>.0001f)
                {
                    float x=ax/al*(1-t)+bx/bl*t,z=az/al*(1-t)+bz/bl*t;
                    float length=(float)Math.Sqrt(x*x+z*z);
                    if(length>.0001f)
                    {
                        x/=length;z/=length;
                        if(tangentBlend<1)
                        {
                            x=forward.x+(x-forward.x)*tangentBlend;
                            z=forward.z+(z-forward.z)*tangentBlend;
                            length=(float)Math.Sqrt(x*x+z*z);
                            if(length>.0001f){x/=length;z/=length;}
                            else return;
                        }
                        forward=new Point3(x,0,z);
                    }
                }
            }
        }
        public AiCornerApproach DescribeCorner(Point3 position,float lookahead,float referenceSpeed)
        {return DescribeCorner(projection.Project(position),lookahead,referenceSpeed,0);}

        public AiCornerApproach DescribeCorner(AiProfileSample sample,float lookahead,float referenceSpeed)
        {return DescribeCorner(sample,lookahead,referenceSpeed,0);}

        public AiCornerApproach DescribeTightApproach(Point3 position,float lookahead,float referenceSpeed)
        {return DescribeCorner(projection.Project(position),lookahead,referenceSpeed,TightCornerRadius);}

        private AiCornerApproach DescribeCorner(AiProfileSample sample,float lookahead,float referenceSpeed,float tightRadius)
        {
            int start=sample.segment;float travelled=0;
            float station=Distance[start]+sample.fraction*(Distance[start+1]-Distance[start]);
            var result=new AiCornerApproach{id=-1,distance=float.MaxValue,radius=float.MaxValue,minimumSpeed=referenceSpeed,action=AiCornerAction.Straight};
            for(int k=0;k<points.Length&&travelled<=Math.Min(lookahead,Length*.45f);k++)
            {
                int i=(start+k)%points.Length;
                if(Math.Abs(signedCurvature[i])>=.0025f)
                {
                    int sign=Math.Sign(signedCurvature[i]),first=i;
                    for(int j=0;j<points.Length-1;j++)
                    {int previous=(first+points.Length-1)%points.Length;if(Math.Abs(signedCurvature[previous])<.0025f||Math.Sign(signedCurvature[previous])!=sign)break;first=previous;}
                    float maximum=0,turn=0,minimum=referenceSpeed;int apex=i;
                    int groupPoints=0;
                    for(int j=0;j<points.Length;j++)
                    {
                        int q=(first+j)%points.Length;
                        if(Math.Abs(signedCurvature[q])<.0025f||Math.Sign(signedCurvature[q])!=sign)break;
                        groupPoints++;
                        float curvature=Math.Abs(signedCurvature[q]);turn+=curvature*(Distance[q+1]-Distance[q]);minimum=Math.Min(minimum,Speed[q]);
                        if(curvature>maximum||curvature==maximum&&q<apex){maximum=curvature;apex=q;}
                    }
                    if(turn>=.06f&&maximum>0)
                    {
                        float safe=Math.Min(minimum,(float)Math.Sqrt(conservativeLateral/maximum));
                        float toApex=(Distance[apex]-station+Length)%Length;
                        if(toApex>Length*.5f)toApex=0;
                        if(tightRadius<=0||toApex>0&&toApex<=lookahead&&turn>=.85f&&1/maximum<=tightRadius)
                            return new AiCornerApproach{id=apex,insideLane=-sign,distance=travelled,apexDistance=toApex,radius=1/maximum,minimumSpeed=safe,turnRadians=turn,
                                entryStation=Distance[first],apexStation=Distance[apex],exitStation=Distance[(first+groupPoints)%points.Length],
                                action=safe>=referenceSpeed*.98f?AiCornerAction.FullThrottle:safe>=referenceSpeed*.82f?AiCornerAction.Lift:AiCornerAction.Brake};
                    }
                    if(tightRadius>0)
                    {
                        // Skip the rejected bend in one step, including the seam.
                        int remaining=groupPoints-(i-first+points.Length)%points.Length;
                        int next=(i+remaining)%points.Length;
                        float span=Distance[next]-Distance[i];
                        if(span<=0)span+=Length;
                        travelled+=span-(k==0?station-Distance[start]:0);
                        k+=remaining-1;
                        continue;
                    }
                }
                travelled+=(Distance[i+1]-Distance[i])*(k==0?1-sample.fraction:1);
            }
            return result;
        }
        public AiCornerApproach[] CornerCatalogue(float referenceSpeed)
        {
            var result=new System.Collections.Generic.Dictionary<int,AiCornerApproach>();
            foreach(var point in points){var corner=DescribeCorner(point,0,referenceSpeed);if(corner.id>=0&&!result.ContainsKey(corner.id))result.Add(corner.id,corner);}
            return result.Values.OrderBy(v=>v.id).ToArray();
        }
        public bool CanStraighten(Point3 begin,Point3 end)
        {return CanStraighten(begin,end,45);}

        internal bool CanStraighten(Point3 begin,Point3 end,float maximumLength)
        {
            if(track.checkpoints==null||track.checkpoints.Length==0)return false;
            Point3 axis;float lateral,start,finish;RoadFrame(begin,out axis,out lateral,out start);RoadFrame(end,out axis,out lateral,out finish);
            float arc=(finish-start+Length)%Length;double length=Math.Sqrt(AiSpeedProfile.DistanceSquared(begin,end));
            if(length<8||length>maximumLength||arc<length*.95||arc>length*1.2||arc>Length*.25f)return false;
            foreach(var cp in track.checkpoints)
            {
                float station;RoadFrame(new Point3((cp.begin.x+cp.end.x)*.5f,0,(cp.begin.z+cp.end.z)*.5f),out axis,out lateral,out station);
                float ahead=(station-start+Length)%Length;
                double dx=end.x-(double)begin.x,dz=end.z-(double)begin.z,gx=cp.end.x-(double)cp.begin.x,gz=cp.end.z-(double)cp.begin.z;
                double denominator=dx*gz-dz*gx;
                bool intersects=false;
                if(Math.Abs(denominator)>.00001)
                {
                    double x=cp.begin.x-(double)begin.x,z=cp.begin.z-(double)begin.z;
                    double t=(x*gz-z*gx)/denominator,u=(x*dz-z*dx)/denominator;
                    intersects=t>=0&&t<=1&&u>=0&&u<=1;
                }
                bool required=ahead>.05f&&ahead<arc-.05f;
                if(required&&!intersects||intersects&&!required&&ahead>.25f&&Math.Abs(ahead-arc)>.25f)return false;
            }
            return true;
        }
        public void CornerAhead(Point3 position,float lookahead,out int insideLane,out float distance)
        {
            if(!PackageRules.Finite(lookahead)||lookahead<0)throw new ArgumentException("Invalid corner lookahead.");
            var sample=projection.Project(position);int start=sample.segment;
            float travelled=0;insideLane=0;distance=float.MaxValue;
            // Require a sustained bend, rather than reacting to one sampling
            // wrinkle. Positive lane offsets are to the road's right.
            for(int k=0;k<points.Length&&travelled<=Math.Min(lookahead,Length*.45f);k++)
            {
                int i=(start+k)%points.Length;
                if(Math.Abs(signedCurvature[i])>=.0125f)
                {
                    float turn=0,span=0;int sign=Math.Sign(signedCurvature[i]);
                    for(int j=0;j<points.Length&&span<12;j++)
                    {
                        int q=(i+j)%points.Length;
                        if(Math.Sign(signedCurvature[q])!=sign)break;
                        float ds=Distance[q+1]-Distance[q];turn+=Math.Abs(signedCurvature[q])*ds;span+=ds;
                    }
                    if(turn>=.12f){insideLane=-sign;distance=travelled;return;}
                }
                travelled+=(Distance[i+1]-Distance[i])*(k==0?1-sample.fraction:1);
            }
        }
        public Point3 Forward(Point3 position)
        {Point3 forward;float lateral,distance;RoadFrame(position,out forward,out lateral,out distance);return forward;}
        public float Lateral(Point3 position)
        {Point3 forward;float lateral,distance;RoadFrame(position,out forward,out lateral,out distance);return lateral;}
        public void RoadFrame(Point3 position,out Point3 forward,out float lateral,out float distance)
        { RoadFrame(position,projection.Project(position),out forward,out lateral,out distance); }
        public void RoadFrame(Point3 position,AiProfileSample s,out Point3 forward,out float lateral,out float distance)
        {
            var a=points[s.segment];var b=points[(s.segment+1)%points.Length];
            double length=Math.Sqrt(AiSpeedProfile.DistanceSquared(a,b));forward=new Point3((float)((b.x-a.x)/length),0,(float)((b.z-a.z)/length));
            lateral=(position.x-a.x-(b.x-a.x)*s.fraction)*forward.z-(position.z-a.z-(b.z-a.z)*s.fraction)*forward.x;
            distance=Distance[s.segment]+s.fraction*(Distance[s.segment+1]-Distance[s.segment]);
        }
        public float Target(Point3 position,float forwardMargin)
        { return Target(projection.Project(position),forwardMargin); }
        public float Target(AiProfileSample sample,float forwardMargin)
        {
            int i=sample.segment;
            float remaining=(Distance[i+1]-Distance[i])*(1-sample.fraction);
            float result=sample.maximumSpeed;
            // Include the configured extra braking margin in the same route metric.
            for(int k=1;k<=points.Length&&remaining<=forwardMargin;k++)
            {int j=(i+k)%points.Length;result=Math.Min(result,Speed[j]);remaining+=Distance[j+1]-Distance[j];}
            return result;
        }
    }
}
