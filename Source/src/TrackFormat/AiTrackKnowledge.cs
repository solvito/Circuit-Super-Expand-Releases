using System;
using System.Collections.Generic;

namespace CircuitSuperExpand.TrackFormat
{
    public enum AiWaypointAction { Automatic, Accelerate, Brake, Lift }

    [Serializable] public struct AiKnot
    {
        public Point3 position;
        public float maximumSpeed;
        public AiWaypointAction waypointAction;
        // Zero selects the action colour. Other values encode RGB + 1, including black.
        public int waypointColor;
        // Zero follows the automatic plan. A positive target applies to the outgoing segment.
        public int waypointTargetKmh;
        public bool passingArea;
    }
    public static class AiWaypointPedals
    {
        // Commands belong to outgoing segments. The terminal point of an open start line has none.
        public static int Resolve(AiKnot[] knots, int segment, float fraction, bool closed,
            float advanceMetres, bool inDraft, ref int committed)
        {
            int count = closed ? knots.Length : knots.Length - 1;
            if (fraction >= 1 && (closed || segment + 1 < count))
            {
                segment = (segment + 1) % knots.Length;
                fraction = 0;
            }
            int previous = committed;
            committed = -1;
            var action = knots[segment].waypointAction;
            if (advanceMetres <= 0 || (!inDraft && previous < 0) || action == AiWaypointAction.Brake)
                return segment;

            int index = segment;
            double remaining = advanceMetres;
            for (int step = 1; step < count; step++)
            {
                int next = (index + 1) % knots.Length;
                if (next >= count) break;
                double length = Math.Sqrt(AiSpeedProfile.DistanceSquared(knots[index].position, knots[next].position));
                remaining -= length * (1 - fraction);
                if (remaining < 0) break;
                fraction = 0;
                index = next;
                // Leaving the wake can finish a command already started, but cannot start another.
                if (!inDraft && index != previous) continue;
                var upcoming = knots[index].waypointAction;
                if (upcoming == AiWaypointAction.Brake)
                {
                    committed = index;
                    break;
                }
                if (upcoming == AiWaypointAction.Lift && committed < 0 && action != AiWaypointAction.Lift)
                    committed = index;
            }
            return committed >= 0 ? committed : segment;
        }
    }

    [Serializable] public sealed class AiTrackKnowledge
    {
        public float maximumSpacing;
        public AiKnot[] knots;
        public AiRaceSettings racing;
    }
    public struct AiProfileSample
    {
        public int segment;
        public float fraction, maximumSpeed;
        public double distanceSquared;
    }

    // Immutable local-XZ authoring metric, independent of Unity/game types.
    // Caps interpolate continuously around the closed polyline, including its seam.
    public sealed class AiSpeedProfile
    {
        private readonly AiKnot[] knots;
        private const int BlockSize=16;
        private struct Bounds {internal double minX,maxX,minZ,maxZ;}
        private readonly Bounds[] blocks;
        public AiSpeedProfile(AiTrackKnowledge knowledge)
            :this(knowledge,false){}
        internal AiSpeedProfile(AiTrackKnowledge knowledge,bool generatedRacingPlan)
        {
            if(knowledge==null || knowledge.knots==null || knowledge.knots.Length<4 || knowledge.knots.Length>(knowledge.racing==null?256:generatedRacingPlan?AiLineBuilder.RacingMaximumPoints:2048))
                throw new ArgumentException("AI knowledge needs 4–256 cruise knots or 4–2048 racing knots.");
            if(knowledge.racing!=null) AiRaceSettings.Validate(knowledge.racing);
            knots=(AiKnot[])knowledge.knots.Clone();
            foreach(var k in knots)
            {
                if (k.waypointTargetKmh != 0 && (k.waypointTargetKmh < 18 || k.waypointTargetKmh > 360))
                    throw new ArgumentException("Waypoint target speed must be automatic or 18–360 km/h.");
                if ((uint)k.waypointAction > (uint)AiWaypointAction.Lift || k.waypointColor < 0 || k.waypointColor > 0x1000000)
                    throw new ArgumentException("Invalid AI waypoint action or colour.");
                if(!FeatureRules.Point(k.position) || Math.Abs(k.position.y)>.001f || !PackageRules.Finite(k.maximumSpeed) || k.maximumSpeed<5 || k.maximumSpeed>(knowledge.racing==null ? 15 : 100))
                    throw new ArgumentException("AI knots must be flat/finite; cruise speeds are 5–15 and racing speeds 5–100 units/s.");
            }
            for(int i=0;i<knots.Length;i++)
                if(DistanceSquared(knots[i].position,knots[(i+1)%knots.Length].position)<.01)
                    throw new ArgumentException("Degenerate AI edge.");
            blocks=new Bounds[(knots.Length+BlockSize-1)/BlockSize];
            for(int block=0;block<blocks.Length;block++)
            {
                var bounds=new Bounds{minX=double.PositiveInfinity,minZ=double.PositiveInfinity,maxX=double.NegativeInfinity,maxZ=double.NegativeInfinity};
                int end=Math.Min(knots.Length,(block+1)*BlockSize);
                for(int i=block*BlockSize;i<end;i++)
                    for(int endpoint=0;endpoint<2;endpoint++)
                    {
                        var p=knots[(i+endpoint)%knots.Length].position;
                        bounds.minX=Math.Min(bounds.minX,p.x);bounds.maxX=Math.Max(bounds.maxX,p.x);
                        bounds.minZ=Math.Min(bounds.minZ,p.z);bounds.maxZ=Math.Max(bounds.maxZ,p.z);
                    }
                // Expand conservatively beyond double interpolation roundoff.
                // A rejected block cannot contain a nearer segment. Keep the
                // original ascending segment order and exact tie behaviour.
                double pad=1e-7*(1+Math.Max(Math.Max(Math.Abs(bounds.minX),Math.Abs(bounds.maxX)),Math.Max(Math.Abs(bounds.minZ),Math.Abs(bounds.maxZ))));
                bounds.minX-=pad;bounds.maxX+=pad;bounds.minZ-=pad;bounds.maxZ+=pad;
                blocks[block]=bounds;
            }
        }
        public AiProfileSample Project(Point3 p)
        {
            if(!FeatureRules.Point(p)) throw new ArgumentException("AI profile projection needs a finite local position.");
            var result=new AiProfileSample {distanceSquared=double.MaxValue};
            for(int block=0;block<blocks.Length;block++)
            {
                var bounds=blocks[block];
                double dx=Math.Max(0,Math.Max(bounds.minX-p.x,p.x-bounds.maxX));
                double dz=Math.Max(0,Math.Max(bounds.minZ-p.z,p.z-bounds.maxZ));
                if(dx*dx+dz*dz>result.distanceSquared)continue;
                int end=Math.Min(knots.Length,(block+1)*BlockSize);
                for(int i=block*BlockSize;i<end;i++)
                {
                    var a=knots[i]; var b=knots[(i+1)%knots.Length];
                    double t, distance=PointSegmentDistance(p,a.position,b.position,out t);
                    if(distance>=result.distanceSquared) continue;
                    result=new AiProfileSample {segment=i,fraction=(float)t,distanceSquared=distance,
                        maximumSpeed=(float)(a.maximumSpeed+(b.maximumSpeed-a.maximumSpeed)*t)};
                }
            }
            return result;
        }
        internal static double DistanceSquared(Point3 a,Point3 b)
        { double x=a.x-(double)b.x,z=a.z-(double)b.z;return x*x+z*z; }
        internal static double PointSegmentDistance(Point3 p,Point3 a,Point3 b,out double t)
        {
            double x=b.x-(double)a.x,z=b.z-(double)a.z;
            t=Math.Max(0,Math.Min(1,((p.x-a.x)*x+(p.z-a.z)*z)/(x*x+z*z)));
            double dx=p.x-(a.x+t*x),dz=p.z-(a.z+t*z);return dx*dx+dz*dz;
        }
    }

    public static class AiKnowledgeRules
    {
        public static void Validate(TrackData track,RoadRibbonMesh road,List<string> errors)
        {
            var knowledge=track.ai;
            try { new AiSpeedProfile(knowledge); }
            catch(ArgumentException e) { errors.Add(e.Message);return; }
            if(!PackageRules.Finite(knowledge.maximumSpacing) || knowledge.maximumSpacing<1 || knowledge.maximumSpacing>8)
            { errors.Add("AI maximum spacing must be within 1–8 units.");return; }
            var points=new Point3[knowledge.knots.Length];
            for(int i=0;i<points.Length;i++) points[i]=knowledge.knots[i].position;
            try { AiLineBuilder.Densify(points,knowledge.maximumSpacing,knowledge.racing==null?AiLineBuilder.MaximumPoints:AiLineBuilder.RacingMaximumPoints); }
            catch(ArgumentException e) { errors.Add(e.Message);return; }
            for(int i=0;i<points.Length;i++)
            {
                Point3 a=points[i],b=points[(i+1)%points.Length];
                if(AiLineBuilder.RoadEdgeClearance(road,a)<.25) { errors.Add("AI knot is outside the road or within .25 units of an edge: "+i);return; }
                for(int j=0;j<road.Vertices.Length;j++)
                    if(SegmentDistanceSquared(a,b,road.Vertices[j],road.Vertices[(j+2)%road.Vertices.Length])<.25*.25)
                    { errors.Add("AI edge leaves/approaches the road boundary: "+i);return; }
                for(int j=i+2;j<points.Length;j++)
                    if(!(i==0 && j==points.Length-1) && SegmentDistanceSquared(a,b,points[j],points[(j+1)%points.Length])<.0001)
                    { errors.Add("AI polyline intersects or touches a nonadjacent edge.");return; }
            }
            ValidateCheckpointCrossings(track,points,errors);
        }

        public static void ValidateCheckpointCrossings(TrackData track,IReadOnlyList<Point3> points,List<string> errors)
        {
            // Every native checkpoint must be crossed once, forward and in order.
            // Knot-end intersections are deduplicated, including the closed seam.
            double start=0,previous=0;int count=points.Count;
            for(int c=0;c<track.checkpoints.Length;c++)
            {
                var cp=track.checkpoints[c];var hits=new List<double>();
                var before=track.centreline[(cp.pointIndex+track.centreline.Length-1)%track.centreline.Length];
                var after=track.centreline[(cp.pointIndex+1)%track.centreline.Length];
                for(int i=0;i<count;i++)
                {
                    var a=points[i];var b=points[(i+1)%count];double t,u;
                    if(!Intersection(a,b,cp.begin,cp.end,out t,out u)) continue;
                    if((b.x-a.x)*(after.x-before.x)+(b.z-a.z)*(after.z-before.z)<=0)
                    { errors.Add("AI line crosses checkpoint backwards: "+c);return; }
                    double position=(i+t)%count;
                    if(!hits.Exists(v=>Math.Min(Math.Abs(v-position),count-Math.Abs(v-position))<.00001)) hits.Add(position);
                }
                if(hits.Count!=1) { errors.Add("AI line must cross each checkpoint exactly once: "+c);return; }
                if(c==0) start=hits[0];
                else
                {
                    double ordered=(hits[0]-start+count)%count;
                    if(ordered<=previous+.00001) { errors.Add("AI checkpoint crossings are out of order.");return; }
                    previous=ordered;
                }
            }
        }
        private static double Cross(double ax,double az,double bx,double bz) { return ax*bz-az*bx; }
        private static bool Intersection(Point3 a,Point3 b,Point3 c,Point3 d,out double t,out double u)
        {
            double x=b.x-(double)a.x,z=b.z-(double)a.z,vx=d.x-(double)c.x,vz=d.z-(double)c.z;
            double den=Cross(x,z,vx,vz);t=u=0;if(Math.Abs(den)<1e-10) return false;
            t=Cross(c.x-(double)a.x,c.z-(double)a.z,vx,vz)/den;
            u=Cross(c.x-(double)a.x,c.z-(double)a.z,x,z)/den;
            return t>=-1e-7 && t<=1+1e-7 && u>=-1e-7 && u<=1+1e-7;
        }
        private static double SegmentDistanceSquared(Point3 a,Point3 b,Point3 c,Point3 d)
        {
            double t,u;if(Intersection(a,b,c,d,out t,out u)) return 0;
            return Math.Min(Math.Min(AiSpeedProfile.PointSegmentDistance(a,c,d,out t),AiSpeedProfile.PointSegmentDistance(b,c,d,out t)),
                Math.Min(AiSpeedProfile.PointSegmentDistance(c,a,b,out t),AiSpeedProfile.PointSegmentDistance(d,a,b,out t)));
        }
    }
}
