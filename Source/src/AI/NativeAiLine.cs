using System;
using System.Globalization;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using CircuitSuperExpand.TrackFormat;
using CircuitSuperExpand.RuntimeIntegration;
using CircuitSuperstars;
using CircuitSuperstars.TrackData;
using Unity.Mathematics;
using UnityEngine;

namespace CircuitSuperExpand.AI
{
    // Own line samples only. Native spline/controller/vehicle physics remain in use.
    internal sealed class NativeAiLine
    {
        internal readonly CCRSpline2D Spline;
        internal readonly string Sha256, Algorithm;
        internal readonly int PointCount, ValidationSamples;
        internal readonly float Spacing;
        internal readonly double MinimumClearance;
        internal readonly TrackData Track;
        private readonly RoadQuery road;
        private readonly Point3[] planningPoints;
        private AiNativeCurveEnvelope nativeCurveEnvelope;
        private MantraCurvatureTracking mantraCurvatureTracking;
        private readonly Vector3 worldOrigin;
        private readonly bool usesKnowledge;
        private readonly bool manualEdgeLine;
        private readonly List<Point3> actualPoints=new List<Point3>(),actualForwards=new List<Point3>();
        private readonly Dictionary<string,double> footprintClearances=new Dictionary<string,double>();
        private readonly Dictionary<Vector3,string> featureClearance=new Dictionary<Vector3,string>();
        private string checkpointError;
        private bool checkpointsChecked;
        internal string VehicleValidation {get;private set;}
        internal double? AlignedFootprintClearance {get;private set;}
        internal bool StraightCorridor(Point3 begin,Point3 end,float halfWidth,float halfLength)
        {return road.StraightBodyCorridor(begin,end,halfWidth,halfLength);}
        // Query the current vehicle centre against the actual road ribbon,
        // using the same signed clearance as route validation.
        internal double RoadClearanceAt(Point3 localPosition)
        {return road.Clearance(localPosition);}
        internal double RoadFootprintClearanceAt(Point3 localPosition,Point3 forward,float halfWidth,float halfLength)
        {return road.FootprintClearance(localPosition,forward,halfWidth,halfLength);}
        internal MantraCurvatureTracking MantraCurvatureController()
        {return mantraCurvatureTracking??(mantraCurvatureTracking=new MantraCurvatureTracking(actualPoints));}

        internal bool HasSharedJoinAhead(NativeAiLine other,Point3 position,float reach)
        {
            int count=actualPoints.Count;
            if(count!=other.actualPoints.Count)return false;
            int nearest=0;
            double closest=double.MaxValue;
            var origin=new float2(position.x,position.z);
            for(int i=0;i<count;i++)
            {
                var candidate=actualPoints[i];
                double distance=math.distancesq(origin,new float2(candidate.x,candidate.z));
                if(distance<closest){closest=distance;nearest=i;}
            }
            if(closest>4)return false;
            // The neighbouring samples bracket the projected pose. Verify the
            // actual native curves, including tangents, throughout the sweep.
            int index=(nearest+count-1)%count;
            double checkedDistance=0;
            for(int i=0;i<count;i++)
            {
                if(!actualPoints[index].Equals(other.actualPoints[index])||!actualForwards[index].Equals(other.actualForwards[index]))return false;
                if(checkedDistance>=reach+.25f)return true;
                int next=(index+1)%count;
                var a=actualPoints[index];var b=actualPoints[next];
                checkedDistance+=math.length(new float2(b.x-a.x,b.z-a.z));
                index=next;
            }
            return false;
        }

        internal NativeAiLine(TrackData track, Vector3 origin, float spacing, bool useKnowledge=false, bool manualEdgeLine=false)
        {
            usesKnowledge=useKnowledge;
            this.manualEdgeLine=manualEdgeLine;
            Track=track;
            worldOrigin=origin;
            Algorithm=useKnowledge ? "authored-polyline-v1" : AiLineBuilder.Algorithm;
            using (var construction = LoadingPhases.Begin("native-line",detail: Algorithm))
            {
            int bound=track.ai!=null&&track.ai.racing==null?AiLineBuilder.MaximumPoints:AiLineBuilder.RacingMaximumPoints;
            var samples = useKnowledge ? AiLineBuilder.Densify(track.ai.knots.Select(k=>k.position).ToArray(),track.ai.maximumSpacing,bound)
                : AiLineBuilder.Densify(track.centreline,spacing,bound);
            if(useKnowledge) spacing=track.ai.maximumSpacing;
            Spacing = spacing; PointCount = samples.Length; Spline = new CCRSpline2D();
            planningPoints=(Point3[])samples.Clone();
            Action<Point3> append = p => Spline.AddPoint(new Vector2(origin.x + p.x, origin.z + p.z), Spline.NumPoints);
            append(samples[samples.Length - 1]);
            foreach (var point in samples) append(point);
            append(samples[0]); append(samples[1]);
            road = new RoadQuery(RoadRibbonBuilder.Build(track));
            MinimumClearance = double.MaxValue;
            // Evaluate the ACTUAL native curve (not a reconstructed spline).
            // 32 steps per <=8-unit chord; finite samples cannot prove all points.
            for (int i = 0; i < PointCount; i++)
            for (int j = 0; j <= 32; j++)
            {
                float2 p, derivative;
                CCRSpline2DUtil.EvaluateSegmentPositionAndDerivativeAt(Spline, i, j / 32f, out p, out derivative);
                double clearance = road.Clearance(new Point3(p.x - origin.x, 0, p.y - origin.z));
                if (double.IsNaN(clearance) || double.IsInfinity(clearance) || !PackageRules.Finite(derivative.x) || !PackageRules.Finite(derivative.y))
                    throw new InvalidOperationException("Generated native AI line has nonfinite evaluation data.");
                MinimumClearance = Math.Min(MinimumClearance, clearance); ValidationSamples++;
                float length=math.length(derivative);
                if(length<.0001f)throw new InvalidOperationException("Native AI line has a degenerate tangent.");
                actualPoints.Add(new Point3(p.x-origin.x,0,p.y-origin.z));
                actualForwards.Add(new Point3(derivative.x/length,0,derivative.y/length));
            }
            string identity = Algorithm + "\n" + spacing.ToString("R", CultureInfo.InvariantCulture) + "\n"
                + string.Join("\n", samples.Select(p => p.x.ToString("R", CultureInfo.InvariantCulture) + "," + p.z.ToString("R", CultureInfo.InvariantCulture)));
            using (var hash = SHA256.Create()) Sha256 = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(identity))).Replace("-", "").ToLowerInvariant();
                construction.Complete();
            }
        }

        // Cache by the authored selection and the measured body. The main line is scene-scoped.
        private readonly Dictionary<Tuple<VehicleAiSetup,int,int,float,int>,NativeAiLine> markedLanes =
            new Dictionary<Tuple<VehicleAiSetup,int,int,float,int>,NativeAiLine>();
        private float[] markedWeights;
        private float[] markedLengths;
        internal bool SustainedOpening(Point3 point,float speed,float preview)
        {
            var sample=markedProjection.Project(point);
            return AiTrafficPlanner.SustainedOpening(markedWeights,markedLengths,sample.segment,sample.fraction,speed,preview);
        }
        private AiSpeedProfile markedProjection;
        internal float MarkedWeight(Point3 point)
        {
            var sample=markedProjection.Project(point);
            return Mathf.Lerp(markedWeights[sample.segment],markedWeights[(sample.segment+1)%markedWeights.Length],sample.fraction);
        }

        internal NativeAiLine MarkedLane(VehicleAiSetup selection,AiRaceSettings settings,int side,float width,float length,CircuitCautionMap cautionMap=null)
        {
            int cmWidth=Mathf.CeilToInt(width*100),cmLength=Mathf.CeilToInt(length*100);
            var key=Tuple.Create(selection,cmWidth,cmLength,settings.trafficLaneScale,side);
            if(!markedLanes.TryGetValue(key,out var lane))
            {
                lane=BuildMarkedLane(selection,settings,side,cmWidth*.01f,cmLength*.01f,cautionMap);
                markedLanes.Add(key,lane);
            }
            return lane;
        }

        private NativeAiLine BuildMarkedLane(VehicleAiSetup selection,AiRaceSettings settings,int side,float width,float length,CircuitCautionMap cautionMap)
        {
            var knowledge=usesKnowledge?Track.ai:new AiTrackKnowledge{maximumSpacing=Spacing,racing=settings,
                knots=Track.centreline.Select(p=>new AiKnot{position=p,maximumSpeed=100}).ToArray()};
            var projection=new AiSpeedProfile(knowledge);
            var marked=selection==null?null:new AiSpeedProfile(selection.Line());
            var points=knowledge.knots.Select(k=>k.position).ToArray();
            int count=points.Length;
            var shifted=AiLineBuilder.Offset(points,side*settings.trafficLaneScale*AiTrafficPlanner.LaneOffset);
            var allowed=new bool[count];
            var distance=new float[count];
            for(int i=0;i<count;i++)
            {
                int next=(i+1)%count,previous=(i+count-1)%count;
                var a=points[i];var b=points[next];
                distance[i]=Vector2.Distance(new Vector2(a.x,a.z),new Vector2(b.x,b.z));
                var direction=new Vector2(b.x-points[previous].x,b.z-points[previous].z).normalized;
                var axis=new Point3(direction.x,0,direction.y);
                var midpoint=new Point3((a.x+b.x)*.5f,0,(a.z+b.z)*.5f);
                bool open=marked!=null?selection.lineKnots[marked.Project(midpoint).segment].passingArea:
                    CircuitCautionMap.Contains(Track.cautionAreas,cautionMap.Progress(midpoint));
                allowed[i]=open
                    &&road.FootprintClearance(a,axis,width,length)>=.35
                    &&road.FootprintClearance(shifted[i],axis,width,length)>=.35;
            }
            var mainIndices=new Dictionary<Point3,int>();
            for(int i=0;i<planningPoints.Length;i++)mainIndices[planningPoints[i]]=i;
            // Remove individually unsafe stretches, then recompute both joins.
            for(int attempt=0;attempt<12;attempt++)
            {
                var weights=new float[count];
                for(int i=0;i<count;i++)
                    weights[i]=allowed[i]&&allowed[(i+count-1)%count]&&allowed[(i+count-2)%count]&&allowed[(i+1)%count]?1:0;
                for(int k=0;k<2*count;k++)
                {
                    int i=k%count,next=(i+1)%count;
                    weights[next]=Math.Min(weights[next],weights[i]+distance[i]/14f);
                }
                for(int k=2*count-1;k>=0;k--)
                {
                    int i=k%count,next=(i+1)%count;
                    weights[i]=Math.Min(weights[i],weights[next]+distance[i]/14f);
                }
                if(weights.Max()<.95f)return null;
                var knots=(AiKnot[])knowledge.knots.Clone();
                for(int i=0;i<count;i++)
                {
                    float t=weights[i];t=t*t*(3-2*t);weights[i]=t;
                    knots[i].position=new Point3(Mathf.Lerp(points[i].x,shifted[i].x,t),0,Mathf.Lerp(points[i].z,shifted[i].z,t));
                }
                var data=Track.WithAi(new AiTrackKnowledge{maximumSpacing=Spacing,knots=knots,racing=settings});
                var lane=new NativeAiLine(data,worldOrigin,Spacing,true);
                int bad=-1;
                for(int i=0;i<lane.planningPoints.Length && bad<0;i++)
                {
                    bool shared=mainIndices.TryGetValue(lane.planningPoints[i],out int original);
                    for(int j=0;j<=32;j++)
                    {
                        int index=i*33+j;
                        Point3 p=lane.actualPoints[index],axis=lane.actualForwards[index];
                        if(shared && p.Equals(actualPoints[original*33+j]) && axis.Equals(actualForwards[original*33+j]))continue;
                        if(road.FootprintClearance(p,axis,width,length)<.25)
                        {bad=projection.Project(p).segment;break;}
                    }
                }
                if(bad<0)
                {
                    lane.CheckCheckpointOrder();
                    lane.markedWeights=weights;lane.markedLengths=distance;lane.markedProjection=projection;
                    return lane;
                }
                for(int j=-2;j<=2;j++)allowed[(bad+j+count)%count]=false;
            }
            return null;
        }

        internal AiRacePlan RacePlan(AiRaceSettings settings,float maximum,int level,float cornerFactor=1,float lateralAccelerationCeiling=float.MaxValue)
        {
            if(!settings.useNativeCurveEnvelope)return new AiRacePlan(Track,settings,maximum,level,cornerFactor,null,lateralAccelerationCeiling);
            if(nativeCurveEnvelope==null)
                nativeCurveEnvelope=new AiNativeCurveEnvelope(planningPoints,actualPoints,actualForwards,32);
            return new AiRacePlan(Track,settings,maximum,level,cornerFactor,nativeCurveEnvelope,lateralAccelerationCeiling);
        }

        internal string FeatureOverlap(Vector3 halfEnvelope)
        {
            string obstacle;
            if(featureClearance.TryGetValue(halfEnvelope,out obstacle))return obstacle;
            int raceLayer=LayerMask.NameToLayer("RaceSystems");
            int mask=LayerMask.GetMask("Static Environment","Dynamic Environment","RaceSystems");
            var buffer=new Collider[64];
            // Expand the full solid-car envelope between native spline samples.
            var extents=halfEnvelope+new Vector3(.15f,.05f,.15f);
            for(int i=0;i<actualPoints.Count&&obstacle==null;i++)
            {
                var p=actualPoints[i];var f=actualForwards[i];
                var rotation=Quaternion.LookRotation(new Vector3(f.x,0,f.z));
                int count=Physics.OverlapBoxNonAlloc(worldOrigin+new Vector3(p.x,0,p.z),extents,buffer,rotation,mask,QueryTriggerInteraction.Collide);
                if(count==buffer.Length){obstacle="overlap query saturated";break;}
                for(int j=0;j<count;j++)
                {
                    var hit=buffer[j];
                    if(hit.GetComponent<PenaltyTrigger>()!=null||hit.GetComponentInParent<PitLaneArea>()!=null
                        ||!hit.isTrigger&&hit.gameObject.layer!=raceLayer&&hit.GetComponentInParent<AutomobilePipeline>()==null)
                    {obstacle=hit.name;break;}
                }
            }
            featureClearance.Add(halfEnvelope,obstacle);
            return obstacle;
        }

        internal void CheckCheckpointOrder()
        {
            if(!checkpointsChecked)
            {
                var points=new List<Point3>(PointCount*32);
                for(int i=0;i<actualPoints.Count;i++)
                    if(i%33!=32)points.Add(actualPoints[i]); // Each segment's end repeats the next segment's start.
                var errors=new List<string>();
                AiKnowledgeRules.ValidateCheckpointCrossings(Track,points,errors);
                checkpointError=errors.FirstOrDefault();
                checkpointsChecked=true;
            }
            if(checkpointError!=null)throw new InvalidOperationException(checkpointError);
        }

        internal float CheckVehicle(AutomobilePipeline car,bool allowAlignedFootprint=false)
        {
            return LoadingPhases.Run("vehicle-clearance", null, null, "line="+Sha256+";car="+car.name+";aligned="+allowAlignedFootprint,
                ()=>CheckVehicleCore(car,allowAlignedFootprint));
        }
        private float CheckVehicleCore(AutomobilePipeline car,bool allowAlignedFootprint)
        {
            Vector3 center = car.cachedTransform.position;
            var solid = car.GetComponentsInChildren<Collider>(true).Where(c => c.enabled && !c.isTrigger && c.gameObject.activeInHierarchy).ToArray();
            if (solid.Length == 0) throw new InvalidOperationException("No actual solid vehicle collider for AI line clearance validation.");
            float radius = 0;
            foreach (var collider in solid)
            {
                Bounds bounds = collider.bounds;
                float x = Mathf.Abs(bounds.center.x - center.x) + bounds.extents.x;
                float z = Mathf.Abs(bounds.center.z - center.z) + bounds.extents.z;
                radius = Mathf.Max(radius, Mathf.Sqrt(x * x + z * z));
            }
            // Circumscribed horizontal disk is conservative for the observed pose;
            // runtime driving still decides tracking error/road contact behavior.
            if (!PackageRules.Finite(radius) || radius <= 0)
                throw new InvalidOperationException("Vehicle has no finite positive collider radius.");
            VehicleValidation="circumscribed-disk";AlignedFootprintClearance=null;
            if(markedWeights!=null && allowAlignedFootprint)
            {
                VehicleValidation="marked-area-sampled-footprint";
                return radius;
            }
            if(MinimumClearance>=radius+.25f)return radius;
            // Explicit car lines may put a wheel on the kerb. The native spline centre
            // still has to stay on the road. Generated passing lanes use the full footprint.
            if(manualEdgeLine && MinimumClearance>=0) { VehicleValidation="manual-road-centre";return radius; }
            if(allowAlignedFootprint)
            {
                float width=0,length=0;var root=car.cachedTransform;
                foreach(var collider in solid)
                {
                    var box=collider as BoxCollider;var c=box!=null?box.center:collider.bounds.center;
                    var size=box!=null?box.size*.5f:collider.bounds.extents;
                    for(int x=-1;x<=1;x+=2)for(int y=-1;y<=1;y+=2)for(int z=-1;z<=1;z+=2)
                    {
                        var p=c+Vector3.Scale(size,new Vector3(x,y,z));if(box!=null)p=box.transform.TransformPoint(p);
                        p=root.InverseTransformPoint(p);width=Mathf.Max(width,Mathf.Abs(p.x));length=Mathf.Max(length,Mathf.Abs(p.z));
                    }
                }
                // Round outward so equal vehicle prefabs share a conservative cache.
                width=Mathf.Ceil(width*Mathf.Abs(root.lossyScale.x)*100)/100;
                length=Mathf.Ceil(length*Mathf.Abs(root.lossyScale.z)*100)/100;
                string key=width.ToString("R",CultureInfo.InvariantCulture)+","+length.ToString("R",CultureInfo.InvariantCulture);
                double clearance;
                if(!footprintClearances.TryGetValue(key,out clearance))
                {
                    clearance=double.MaxValue;
                    for(int i=0;i<actualPoints.Count;i++)
                    {
                        clearance=Math.Min(clearance,road.FootprintClearance(actualPoints[i],actualForwards[i],width,length));
                        if(clearance<.25)break;
                    }
                    footprintClearances.Add(key,clearance);
                }
                AlignedFootprintClearance=clearance;
                if(clearance>=.25){VehicleValidation="sampled-aligned-footprint";return radius;}
            }
            if (MinimumClearance < radius + .25f)
                throw new InvalidOperationException("Generated AI line has insufficient sampled road clearance: " + MinimumClearance
                    + "; observed collider radius=" + radius + "; aligned footprint clearance="+AlignedFootprintClearance+"; required extra margin=.25.");
            return radius;
        }
    }
}
