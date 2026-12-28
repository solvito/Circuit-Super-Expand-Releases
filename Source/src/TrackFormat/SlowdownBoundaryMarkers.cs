using System;
using System.Collections.Generic;
using System.Linq;

namespace CircuitSuperExpand.TrackFormat
{
    // Presentation only. Derive the visible limit from the UNION of the actual
    // area and post triggers; never move, enlarge or add a penalty collider.
    public static class SlowdownBoundaryMarkers
    {
        public const float MaximumSpacing = 4;
        private const double MinimumGroupSpacing = 2;
        // The upright spring pole has a 0.175 m radius. Leave another
        // 0.125 m behind it so a brush can tip it before trigger contact.
        public const float PoleOffset = .30f;
        public sealed class Boundary
        {
            public Point3 begin, end;
            public string sourceId;
            public float stripeWidth = StripeWidth;
        }
        public sealed class Layout
        {
            public Point3[] poles;
            public Boundary[] boundaries;
        }
        private struct V
        {
            internal double x, z;
            internal V(double x, double z) { this.x=x; this.z=z; }
            public static V operator +(V a,V b) { return new V(a.x+b.x,a.z+b.z); }
            public static V operator -(V a,V b) { return new V(a.x-b.x,a.z-b.z); }
            public static V operator *(V a,double b) { return new V(a.x*b,a.z*b); }
            internal double Length { get { return Math.Sqrt(x*x+z*z); } }
            internal Point3 Point { get { return new Point3((float)x,0,(float)z); } }
        }
        private sealed class Shape { internal string id; internal V[] p; }
        private struct Edge { internal V a,b; internal Edge(V a,V b) { this.a=a;this.b=b; } }
        private static V Vec(Point3 p) { return new V(p.x,p.z); }
        private static double Dot(V a,V b) { return a.x*b.x+a.z*b.z; }
        private static double Cross(V a,V b) { return a.x*b.z-a.z*b.x; }
        private static Shape Footprint(PrimitivePlacement p)
        {
            var points=BarrierGeometry.Footprint(p).Select(Vec).ToArray();
            double area=0;for(int i=0;i<points.Length;i++)area+=Cross(points[i],points[(i+1)%points.Length]);
            if(area<0)Array.Reverse(points);
            return new Shape { id=p.id,p=points };
        }
        private static bool Inside(Shape shape,V p)
        {
            for(int i=0;i<shape.p.Length;i++)
                if(Cross(shape.p[(i+1)%shape.p.Length]-shape.p[i],p-shape.p[i]) < -1e-8)return false;
            return true;
        }
        // Convex segment clipping, also used for line-of-sight through triggers
        // and barriers. Tangencies have zero length and do not hide a boundary.
        private static bool Clip(Shape s,V a,V b,out double lo,out double hi)
        {
            lo=0;hi=1;var d=b-a;
            for(int i=0;i<s.p.Length;i++)
            {
                var e=s.p[(i+1)%s.p.Length]-s.p[i];double c=Cross(e,a-s.p[i]),v=Cross(e,d);
                if(Math.Abs(v)<1e-12) { if(c < -1e-8)return false;continue; }
                double t=-c/v;if(v>0)lo=Math.Max(lo,t);else hi=Math.Min(hi,t);
                if(lo>hi+1e-9)return false;
            }
            return hi>=lo && hi>=0 && lo<=1;
        }
        private static V Project(V p,V a,V b)
        {
            var d=b-a;
            double length=Dot(d,d);
            return length<1e-12 ? a : a+d*Math.Max(0,Math.Min(1,Dot(p-a,d)/length));
        }

        // Check complete visible segments, including the corners. A visibility
        // sample at the centre of a 25 cm interval can miss a close kerb tip.
        private static bool NearLegal(Boundary face,List<Edge> legal)
        {
            var a=Vec(face.begin);var b=Vec(face.end);
            double x0=Math.Min(a.x,b.x)-1,x1=Math.Max(a.x,b.x)+1;
            double z0=Math.Min(a.z,b.z)-1,z1=Math.Max(a.z,b.z)+1;
            foreach(var e in legal)
            {
                if((e.a.x<x0 && e.b.x<x0) || (e.a.x>x1 && e.b.x>x1) ||
                    (e.a.z<z0 && e.b.z<z0) || (e.a.z>z1 && e.b.z>z1))continue;
                // Legal surfaces and triggers are disjoint. Their closest pair
                // always includes an endpoint of one of the two segments.
                if((Project(a,e.a,e.b)-a).Length<1 || (Project(b,e.a,e.b)-b).Length<1 ||
                    (Project(e.a,a,b)-e.a).Length<1 || (Project(e.b,a,b)-e.b).Length<1)return true;
            }
            return false;
        }

        private static V Nearest(V p,List<Edge> edges,int roadEdges,out V asphalt)
        {
            double best=double.MaxValue;var nearest=p;
            asphalt=p;
            for(int i=0;i<edges.Count;i++)
            {
                var e=edges[i];var q=Project(p,e.a,e.b);
                double distance=Dot(q-p,q-p);
                if(distance<best)
                {
                    best=distance;
                    nearest=q;
                    if(i<roadEdges)asphalt=q;
                }
            }
            return nearest;
        }
        private static void AddRoad(List<Edge> edges,RoadRibbonMesh mesh)
        {
            for(int i=0;i<mesh.Triangles.Length;i+=3)for(int j=0;j<3;j++)
                edges.Add(new Edge(Vec(mesh.Vertices[mesh.Triangles[i+j]]),Vec(mesh.Vertices[mesh.Triangles[i+(j+1)%3]])));
        }
        private static bool Visible(V start,V normal,V target,Shape[] triggers,Shape[] walls)
        {
            var toward=target-start;
            if(toward.Length<.01 || Dot(toward,normal)<toward.Length*.08)return false;
            double lo,hi;
            foreach(var shape in triggers)
                if(Clip(shape,start,target,out lo,out hi) && hi-lo>1e-5)return false;
            foreach(var wall in walls)
                if(Clip(wall,start,target,out lo,out hi) && hi-lo>1e-5)return false;
            return true;
        }
        private static bool Clears(V centre, V normal, Shape[] shapes)
        {
            const double clearance = PoleOffset - .00001;
            // Reject pockets where another trigger crosses the width of a
            // passing car. Check a narrow strip out from the pole toward
            // the road, leaving room to graze it with a front or rear corner.
            var across=centre+normal*2.5;
            foreach (var shape in shapes)
            {
                double lo,hi;
                if (Clip(shape,centre,across,out lo,out hi)) return false;
                for (int i=0;i<shape.p.Length;i++)
                {
                    var a=shape.p[i];
                    var nearest=centre+normal*Math.Max(0,Math.Min(2.5,Dot(a-centre,normal)));
                    if (Dot(a-nearest,a-nearest)<clearance*clearance) return false;
                    var edge=shape.p[(i+1)%shape.p.Length]-a;
                    double length2=Dot(edge,edge);
                    if (length2<1e-12) continue;
                    for(int end=0;end<2;end++)
                    {
                        var delta=(end==0?centre:across)-a;
                        var gap=delta-edge*Math.Max(0,Math.Min(1,Dot(delta,edge)/length2));
                        if (Dot(gap,gap)<clearance*clearance) return false;
                    }
                }
            }
            return true;
        }

        public const float StripeWidth = .09f;
        public const float CloseStripeWidth = .20f;

        private static string Group(Boundary face)
        {
            return PenaltyContactRules.TryGroup(face.sourceId,out var group) ? group : face.sourceId ?? "";
        }

        public static Layout Build(TrackData data)
        {
            var empty=new Layout { poles=new Point3[0],boundaries=new Boundary[0] };
            if(data==null||data.features==null)return empty;
            var placements=new List<PrimitivePlacement>();
            foreach(var z in data.raceFeatures==null?new CutZone[0]:data.raceFeatures.cutZones??new CutZone[0])
                placements.Add(new PrimitivePlacement {id=z.id,position=z.position,size=new Point3(z.width,8,z.length),yaw=z.yaw});
            placements.AddRange(data.features.objects.Where(o=>o.kind=="limit-post"));
            if(placements.Count==0)return empty;
            var triggers=placements.Select(Footprint).ToArray();
            var walls=data.features.objects.Where(o=>o.kind=="barrier").Select(Footprint).ToArray();
            var legal=new List<Edge>();AddRoad(legal,RoadRibbonBuilder.Build(data));
            var pit=data.raceFeatures==null?null:data.raceFeatures.pitLane;
            if(pit!=null&&pit.enabled)AddRoad(legal,PitRoadBuilder.Build(pit,data));
            int roadEdges=legal.Count;
            foreach(var kerb in data.features.objects.Where(o=>o.kind=="kerb"))
            {
                var s=Footprint(kerb);for(int i=0;i<s.p.Length;i++)legal.Add(new Edge(s.p[i],s.p[(i+1)%s.p.Length]));
            }
            var poleFaces=new List<Boundary>();var poles=new List<V>();
            var paint=new List<Boundary>();
            var rows=new List<Edge>();
            var candidates=new List<(V point,string group,bool seam)>();
            for(int owner=0;owner<triggers.Length;owner++)
            {
                var shape=triggers[owner];
                int firstPaint=paint.Count;
                for(int i=0;i<shape.p.Length;i++)
                {
                    var a=shape.p[i];var d=shape.p[(i+1)%shape.p.Length]-a;double length=d.Length;
                    var normal=new V(d.z/length,-d.x/length);var cuts=new List<double>{0,1};
                    for(int j=0;j<triggers.Length;j++)
                    {
                        if(j==owner)continue;double lo,hi;
                        if(Clip(triggers[j],a,a+d,out lo,out hi)){cuts.Add(Math.Max(0,lo));cuts.Add(Math.Min(1,hi));}
                    }
                    cuts=cuts.OrderBy(t=>t).ToList();
                    // Also subdivide for visibility changes along a long straight
                    // face, then merge visible intervals before spacing poles.
                    var pieces=new List<double>();
                    for(int j=0;j<cuts.Count-1;j++)
                    {
                        int count=Math.Max(1,(int)Math.Ceiling((cuts[j+1]-cuts[j])*length/.25));
                        for(int k=0;k<count;k++)pieces.Add(cuts[j]+(cuts[j+1]-cuts[j])*k/count);
                    }
                    pieces.Add(1);double run=-1,paintRun=-1;
                    for(int j=0;j<pieces.Count;j++)
                    {
                        bool visible=false,paintVisible=false;
                        if(j<pieces.Count-1 && (pieces[j+1]-pieces[j])*length>.001)
                        {
                            var mid=a+d*((pieces[j]+pieces[j+1])*.5);
                            bool hidden=triggers.Any(s=>Inside(s,mid+normal*.001));
                            // Coincident outward faces are represented once.
                            if(!hidden)for(int k=0;k<owner;k++)if(Inside(triggers[k],mid-normal*.001)){hidden=true;break;}
                            if(!hidden)
                            {
                                var start=mid+normal*.002;
                                var nearest=Nearest(start,legal,roadEdges,out var asphalt);
                                visible=Visible(start,normal,nearest,triggers,walls);
                                // At the end of a kerb the nearest legal point can be beside
                                // or behind this face even though it faces the approach road.
                                // Paint that exposed stretch without moving the spring poles.
                                paintVisible=visible || ((asphalt-nearest).Length>.001 &&
                                    Visible(start,normal,asphalt,triggers,walls));
                            }
                        }
                        if(paintVisible&&paintRun<0)paintRun=pieces[j];
                        if(!paintVisible&&paintRun>=0)
                        {
                            if((pieces[j]-paintRun)*length>.02)
                                paint.Add(new Boundary {begin=(a+d*paintRun).Point,end=(a+d*pieces[j]).Point,sourceId=shape.id});
                            paintRun=-1;
                        }
                        if(visible&&run<0)run=pieces[j];
                        if(!visible&&run>=0)
                        {
                            double end=pieces[j],span=(end-run)*length;
                            if(span>.02)
                            {
                                var first=a+d*run;var last=a+d*end;
                                rows.Add(new Edge(first,last));
                                poleFaces.Add(new Boundary {begin=first.Point,end=last.Point,sourceId=shape.id});
                            }
                            run=-1;
                        }
                    }
                }
                // Make the warning legible where a car can brush the trigger
                // from a kerb. Widen inward only, never beyond the source box.
                bool close=false;
                for(int i=firstPaint;i<paint.Count && !close;i++)close=NearLegal(paint[i],legal);
                var size=placements[owner].size;
                float width=Math.Min(Math.Min(size.x,size.z),close ? CloseStripeWidth : StripeWidth);
                for(int i=firstPaint;i<paint.Count;i++)paint[i].stripeWidth=width;
            }
            // Keep every exposed edge for paint. On elongated zones a short
            // return at the end of a longer row only needs the paint.
            for(int row=0;row<rows.Count;row++)
            {
                var face=poleFaces[row];var first=rows[row].a;var last=rows[row].b;
                var d=last-first;double span=d.Length;
                var normal=new V(d.z/span,-d.x/span);
                if(span<=2.51 && poleFaces.Any(other =>
                    other.sourceId==face.sourceId &&
                    (Vec(other.end)-Vec(other.begin)).Length>=Math.Max(3.5,span*1.75) &&
                    ((Vec(other.end)-first).Length<.001 || (Vec(other.begin)-last).Length<.001)))
                    continue;
                // Allow a millimetre of roundoff at four-metre multiples.
                int intervals=Math.Max(1,(int)Math.Ceiling(span/(MaximumSpacing+.001)));
                // Curved limits can be made of many small overlapping pieces.
                // Keep their full stripe but avoid repeating posts at every seam.
                var group=Group(face);
                int count=span<.7?1:intervals+1;
                for(int k=0;k<count;k++)
                {
                    double station=count==1?span*.5:span*k/(count-1);
                    // At a concave join the adjacent trigger can cover the
                    // offset endpoint. Slide along this same visible face.
                    // Search up to 1.5 m in either direction, nearest first.
                    for(int step=0;step<=60;step++)
                    {
                        double along=station+(step%2==0?1:-1)*((step+1)/2)*.05;
                        if(along<0||along>span)continue;
                        var p=first+d*(along/span)+normal*PoleOffset;
                        if(!Clears(p,normal,triggers)||!Clears(p,normal,walls))continue;
                        var anchor=first+d*(along/span);
                        bool seam=poleFaces.Any(other => other.sourceId!=face.sourceId &&
                            ((Vec(other.end)-anchor).Length<.001 || (Vec(other.begin)-anchor).Length<.001) &&
                            Group(other)==group);
                        candidates.Add((p,group,seam));
                        break;
                    }
                }
            }
            // Outer ends take priority over shared seams, regardless of zone order.
            var groups=new Dictionary<string,List<V>>();
            foreach(var candidate in candidates.OrderBy(c=>c.seam))
            {
                if(!groups.TryGetValue(candidate.group,out var nearby))
                    groups[candidate.group]=nearby=new List<V>();
                var p=candidate.point;
                if(nearby.Any(q=>(p-q).Length<MinimumGroupSpacing-.001) ||
                    poles.Any(q=>(p-q).Length<.55))continue;
                poles.Add(p);
                nearby.Add(p);
            }
            return new Layout {poles=poles.Select(p=>p.Point).ToArray(),boundaries=paint.ToArray()};
        }
    }
}
