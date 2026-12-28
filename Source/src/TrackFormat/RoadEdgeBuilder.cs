using System;
using System.Collections.Generic;
using System.Linq;

namespace CircuitSuperExpand.TrackFormat
{
    public sealed class RoadDetailMesh
    {public Point3[] vertices;public int[] triangles;}
    public sealed class RoadEdgeDetails
    {public RoadDetailMesh lines,shoulders;public Point3[][] loops;}

    // Outline the actual union of racing and clipped/flared pit tarmac. Splitting
    // T junctions removes internal merge edges rather than painting across them.
    public static class RoadEdgeBuilder
    {
        private const float ShoulderHeight = -.012f;
        private sealed class Edge {internal Point3 a,b;internal bool used;}
        public static RoadEdgeDetails Build(TrackData data)
        {
            var appearance=data.features==null?null:data.features.roadAppearance;
            if(appearance==null||!appearance.enabled)return null;
            var meshes=new List<RoadRibbonMesh> {RoadRibbonBuilder.Build(data)};
            if(data.raceFeatures!=null&&data.raceFeatures.pitLane!=null&&data.raceFeatures.pitLane.enabled)meshes.Add(PitRoadBuilder.Build(data.raceFeatures.pitLane,data));
            var raw=meshes.SelectMany(Boundaries).ToArray();var edges=new List<Edge>();var unique=new HashSet<string>();
            foreach(var edge in raw)
            {
                var cuts=new List<double> {0,1};foreach(var other in raw)Split(edge,other,cuts);
                cuts=cuts.OrderBy(t=>t).ToList();
                for(int i=1;i<cuts.Count;i++)
                {
                    if(cuts[i]-cuts[i-1]<.000001)continue;
                    var a=Lerp(edge.a,edge.b,cuts[i-1]);var b=Lerp(edge.a,edge.b,cuts[i]);
                    double dx=b.x-a.x,dz=b.z-a.z,length=Math.Sqrt(dx*dx+dz*dz);if(length<.001)continue;
                    var mid=Lerp(a,b,.5);double probe=Math.Min(.001,length*.02);float nx=(float)(-dz/length*probe),nz=(float)(dx/length*probe);
                    bool left=Inside(meshes,new Point3(mid.x+nx,0,mid.z+nz)),right=Inside(meshes,new Point3(mid.x-nx,0,mid.z-nz));
                    if(left==right)continue;if(!left){var swap=a;a=b;b=swap;}
                    a=Snap(a);b=Snap(b);string key=Key(a)+">"+Key(b);
                    if(Key(a)!=Key(b)&&unique.Add(key))edges.Add(new Edge {a=a,b=b});
                }
            }
            var outgoing=edges.GroupBy(e=>Key(e.a)).ToDictionary(g=>g.Key,g=>g.ToList());var loops=new List<Point3[]>();
            foreach(var start in edges)
            {
                if(start.used)continue;var loop=new List<Point3>();var current=start;
                do
                {
                    if(current.used||loop.Count>10000)throw new InvalidOperationException("Tarmac outline has an ambiguous join.");
                    current.used=true;loop.Add(current.a);if(Key(current.b)==Key(start.a))break;
                    var endpoint=current.b;string end=Key(endpoint);List<Edge> next;if(!outgoing.TryGetValue(end,out next)||(current=next.FirstOrDefault(e=>!e.used))==null)throw new InvalidOperationException("Tarmac outline has an open merge edge at "+end+".");
                }while(true);
                if(loop.Count>=3)loops.Add(loop.ToArray());
            }
            var shoulders=Strip(loops,-.01f,appearance.shoulderWidth,ShoulderHeight,true);
            // An acute union corner can fold an offset strip across a merge.
            // The asphalt owns its entire footprint, including below Y=0.
            var clipped=new RoadRibbonMesh(shoulders.vertices,shoulders.triangles);
            foreach(var road in meshes)clipped=PitRoadBuilder.SubtractSurface(clipped,road);
            clipped=PitRoadBuilder.RemoveVisualOverdraw(clipped);
            if (KerbRampBuilder.HasSinglePlaneRoofs(data))
                clipped = ClearKerbTips(clipped, data.features.objects);
            shoulders.vertices=clipped.Vertices.Select(p=>new Point3(p.x,ShoulderHeight,p.z)).ToArray();shoulders.triangles=clipped.Triangles;
            var lines = Strip(loops,-.10f-appearance.edgeLineWidth,-.10f,.025f,false);
            var profile = RoadElevation.Create(data);
            if (profile != null)
            {
                profile.LiftAll(lines.vertices);
                profile.LiftAll(shoulders.vertices);
                foreach (var loop in loops) profile.LiftAll(loop);
            }
            return new RoadEdgeDetails {loops=loops.ToArray(),lines=lines,shoulders=shoulders};
        }

        private static RoadRibbonMesh ClearKerbTips(RoadRibbonMesh shoulder, PrimitivePlacement[] objects)
        {
            // The dirt is elevated paint. Trim it away where the taper drops
            // underneath it, so the painted kerb keeps its full visible width.
            var vertices = new List<Point3>();
            var triangles = new List<int>();
            foreach (var placement in objects)
            {
                if (!KerbRampBuilder.RoofDipsBelow(placement, ShoulderHeight)) continue;
                var outline = BarrierGeometry.Footprint(placement);
                int start = vertices.Count;
                vertices.AddRange(outline);
                for (int i = 1; i < outline.Length - 1; ++i)
                    Triangle(vertices, triangles, start, start + i, start + i + 1);
            }
            return triangles.Count == 0 ? shoulder :
                PitRoadBuilder.SubtractSurface(shoulder, new RoadRibbonMesh(vertices.ToArray(), triangles.ToArray()));
        }
        private static RoadDetailMesh Strip(List<Point3[]> loops,float inner,float outer,float y,bool irregular)
        {
            var vertices=new List<Point3>();var triangles=new List<int>();
            foreach(var loop in loops)
            {
                int start=vertices.Count,n=loop.Length;
                for(int i=0;i<n;i++)
                {
                    var p=loop[i];var prev=loop[(i+n-1)%n];var next=loop[(i+1)%n];
                    double ax=p.x-prev.x,az=p.z-prev.z,bx=next.x-p.x,bz=next.z-p.z;
                    double al=Math.Sqrt(ax*ax+az*az),bl=Math.Sqrt(bx*bx+bz*bz);ax/=al;az/=al;bx/=bl;bz/=bl;
                    double nx=az+bz,nz=-ax-bx,nl=Math.Sqrt(nx*nx+nz*nz);
                    if(nl<.001){nx=bz;nz=-bx;nl=1;}nx/=nl;nz/=nl;double miter=Math.Min(3,1/Math.Max(.333,nx*bz-nz*bx));
                    vertices.Add(new Point3(p.x+(float)(nx*miter*inner),y,p.z+(float)(nz*miter*inner)));
                    vertices.Add(new Point3(p.x+(float)(nx*miter*outer),y,p.z+(float)(nz*miter*outer)));
                }
                if(irregular)
                {
                    // Sample the verge independently of centreline point density, before
                    // clipping to asphalt and kerb tips. Keep the inner seam continuous.
                    var pairs=vertices.GetRange(start,2*n);
                    vertices.RemoveRange(start,2*n);
                    for(int i=0;i<n;i++)
                    {
                        int a=2*i,b=2*((i+1)%n);
                        int steps=Math.Min(128,Math.Max(1,(int)Math.Ceiling(RaceFeatureRules.Distance(pairs[a],pairs[b])/1.35)));
                        for(int j=0;j<steps;j++)
                        {
                            double t=(double)j/steps;
                            var p=Lerp(pairs[a],pairs[b],t);
                            var q=Lerp(pairs[a+1],pairs[b+1],t);
                            double wave=.24*Math.Sin(p.x*.74+p.z*.49)+.19*Math.Sin(p.z*1.23-p.x*.86)
                                +.14*Math.Sin(p.x*2.27+p.z*2.02);
                            var edge=Lerp(p,q,.94+wave);
                            vertices.Add(new Point3(p.x,y,p.z));
                            vertices.Add(new Point3(edge.x,y,edge.z));
                        }
                    }
                    n=(vertices.Count-start)/2;
                }
                for(int i=0;i<n;i++)
                {
                    int a=start+2*i,b=start+2*((i+1)%n),c=b+1,d=a+1;
                    Triangle(vertices,triangles,a,b,c);Triangle(vertices,triangles,a,c,d);
                }
            }
            return new RoadDetailMesh {vertices=vertices.ToArray(),triangles=triangles.ToArray()};
        }
        private static void Triangle(List<Point3> v,List<int> t,int a,int b,int c)
        {if(Cross(v[b].x-v[a].x,v[b].z-v[a].z,v[c].x-v[a].x,v[c].z-v[a].z)>0){int s=b;b=c;c=s;}t.Add(a);t.Add(b);t.Add(c);}
        private static IEnumerable<Edge> Boundaries(RoadRibbonMesh mesh)
        {
            var counts=new Dictionary<string,int>();var edges=new Dictionary<string,Edge>();
            for(int i=0;i<mesh.Triangles.Length;i+=3)for(int j=0;j<3;j++)
            {
                var a=mesh.Vertices[mesh.Triangles[i+j]];var b=mesh.Vertices[mesh.Triangles[i+(j+1)%3]];string ka=Key(a),kb=Key(b),key=string.CompareOrdinal(ka,kb)<0?ka+":"+kb:kb+":"+ka;
                int count;counts.TryGetValue(key,out count);counts[key]=count+1;edges[key]=new Edge {a=a,b=b};
            }
            return counts.Where(p=>p.Value==1).Select(p=>edges[p.Key]);
        }
        private static void Split(Edge a,Edge b,List<double> cuts)
        {
            double ax=a.b.x-a.a.x,az=a.b.z-a.a.z,bx=b.b.x-b.a.x,bz=b.b.z-b.a.z,dx=b.a.x-a.a.x,dz=b.a.z-a.a.z;
            double length=ax*ax+az*az;if(length<.000001)return;
            // Pit clipping produces the same collinear edge through independent
            // float calculations. Compare perpendicular distance, not raw cross
            // products, before splitting overlapping boundary intervals.
            if(Math.Abs(Cross(dx,dz,ax,az))/Math.Sqrt(length)<.0003&&Math.Abs(Cross(b.b.x-a.a.x,b.b.z-a.a.z,ax,az))/Math.Sqrt(length)<.0003)
            {foreach(var p in new[]{b.a,b.b}){double t=((p.x-a.a.x)*ax+(p.z-a.a.z)*az)/length;if(t>0&&t<1)cuts.Add(t);}return;}
            double denominator=Cross(ax,az,bx,bz);
            if(Math.Abs(denominator)>.0000001)
            {double t=Cross(dx,dz,bx,bz)/denominator,u=Cross(dx,dz,ax,az)/denominator;if(t>0&&t<1&&u>=-.00001&&u<=1.00001)cuts.Add(t);}
        }
        private static bool Inside(List<RoadRibbonMesh> meshes,Point3 p)
        {
            foreach(var m in meshes)for(int i=0;i<m.Triangles.Length;i+=3)
            {
                var a=m.Vertices[m.Triangles[i]];var b=m.Vertices[m.Triangles[i+1]];var c=m.Vertices[m.Triangles[i+2]];
                if(Cross(b.x-a.x,b.z-a.z,p.x-a.x,p.z-a.z)<=.000000001&&Cross(c.x-b.x,c.z-b.z,p.x-b.x,p.z-b.z)<=.000000001&&Cross(a.x-c.x,a.z-c.z,p.x-c.x,p.z-c.z)<=.000000001)return true;
            }
            return false;
        }
        private static double Cross(double ax,double az,double bx,double bz){return ax*bz-az*bx;}
        private static Point3 Lerp(Point3 a,Point3 b,double t){return new Point3((float)(a.x+(b.x-a.x)*t),0,(float)(a.z+(b.z-a.z)*t));}
        private static Point3 Snap(Point3 p){return new Point3((float)(Math.Round(p.x*1000)/1000),0,(float)(Math.Round(p.z*1000)/1000));}
        private static string Key(Point3 p){return Math.Round(p.x*1000)+","+Math.Round(p.z*1000);}
    }
}
