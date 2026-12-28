using System;
using System.Collections.Generic;

namespace CircuitSuperExpand.TrackFormat
{
    // One joined, open ribbon: adjoining segments share their edge vertices.
    public static class PitRoadBuilder
    {
        // Allow one metre beyond the racing asphalt/kerbs, plus the diagonal
        // reach of a 2.5 by 4.5 metre car footprint and a small contact margin.
        public const float LimiterRoadClearance = 3.7f;

        public readonly struct EntryTriggerArea
        {
            public readonly Point3 Center;
            public readonly float Width, Length, Yaw;

            public EntryTriggerArea(Point3 center, float width, float length, float yaw)
            {
                Center = center;
                Width = width;
                Length = length;
                Yaw = yaw;
            }
        }

        public static IEnumerable<EntryTriggerArea> AiEntryTriggerAreas(TrackData track, PitLane pit, int firstServiceSegment)
        {
            return AiEntryTriggerAreas(track, pit, firstServiceSegment, new PitAiApproach(track, pit, firstServiceSegment));
        }

        public static IEnumerable<EntryTriggerArea> AiEntryTriggerAreas(TrackData track, PitLane pit, int firstServiceSegment, PitAiApproach approach)
        {
            var main = approach.MainApproach;
            for (int i = 1; i < main.Length; i++)
                yield return TriggerSegment(main[i - 1], main[i], track.roadWidth + 2, 3);

            // The native AI stays committed while it belongs to the entry trigger.
            // Overlap adjacent pieces and hand off at the start of the service zone.
            var widths = Widths(pit);
            for (int i = 1; i < firstServiceSegment; i++)
                yield return TriggerSegment(pit.points[i - 1], pit.points[i], Math.Max(widths[i - 1], widths[i]) + 1, 3);
        }

        public static EntryTriggerArea[] LimiterAreas(TrackData track, PitLane pit, RoadRibbonMesh road, out int first)
        {
            ServiceSegments(pit, out first, out int last);
            var kerbVertices = new List<Point3>();
            var kerbTriangles = new List<int>();
            foreach (var kerb in track.features?.objects ?? Array.Empty<PrimitivePlacement>())
            {
                if (kerb.kind != "kerb") continue;
                var footprint = BarrierGeometry.Footprint(kerb);
                int start = kerbVertices.Count;
                kerbVertices.AddRange(footprint);
                for (int i = 1; i < footprint.Length - 1; i++)
                {
                    kerbTriangles.Add(start);
                    kerbTriangles.Add(start + i);
                    kerbTriangles.Add(start + i + 1);
                }
            }
            var kerbs = new RoadRibbonMesh(kerbVertices.ToArray(), kerbTriangles.ToArray());
            var spans = new EntryTriggerArea[pit.points.Length - 1];
            for (int i = 0; i < spans.Length; i++)
                spans[i] = TriggerSegment(pit.points[i], pit.points[i + 1], pit.width, .25f);

            // Keep the native service area continuous. Extend it on each side
            // until the next section could catch a car using the racing road.
            while (first > 1 && ClearsRacingSurface(spans[first - 2], road, kerbs)) first--;
            while (last < spans.Length && ClearsRacingSurface(spans[last], road, kerbs)) last++;
            var areas = new EntryTriggerArea[last - first + 1];
            Array.Copy(spans, first - 1, areas, 0, areas.Length);
            return areas;
        }

        private static bool ClearsRacingSurface(EntryTriggerArea area, RoadRibbonMesh road, RoadRibbonMesh kerbs)
        {
            float width = area.Width + 2 * LimiterRoadClearance;
            float length = area.Length + 2 * LimiterRoadClearance;
            return !RaceFeatureRules.OverlapsRoad(road, area.Center, width, length, area.Yaw)
                && !RaceFeatureRules.OverlapsRoad(kerbs, area.Center, width, length, area.Yaw);
        }

        private static EntryTriggerArea TriggerSegment(Point3 a, Point3 b, float width, float overlap)
        {
            var center = new Point3((a.x + b.x) * .5f, 0, (a.z + b.z) * .5f);
            return new EntryTriggerArea(center, width, RaceFeatureRules.Distance(a, b) + overlap,
                (float)(Math.Atan2(b.x - a.x, b.z - a.z) * 180 / Math.PI));
        }

        // The main ribbon owns merge triangles. Keep Build's full footprint
        // for outlining/validation; render and collide only this difference.
        public static RoadRibbonMesh BuildSurface(PitLane pit,TrackData main)
        {
            var source=Build(pit,main);if(main==null)return source;
            var surface = SubtractSurface(source,RoadRibbonBuilder.Build(main));
            // Clipping adds new vertices at the merge. Sample those positions
            // on the same profile so both colliders meet at the same height.
            RoadElevation.Create(main)?.LiftAll(surface.Vertices);
            return surface;
        }

        // The leading edge is the limiter's actual upstream edge. Clip the paint
        // to the exclusive pit asphalt so it cannot extend into the racing lane.
        public static RoadDetailMesh BuildEntryLine(RoadRibbonMesh pitSurface, Point3 left, Point3 right)
        {
            const double depth = .5;
            const float paintHeight = .045f;
            double dx = right.x - left.x, dz = right.z - left.z;
            double scale = depth / Math.Sqrt(dx * dx + dz * dz);
            double forwardX = -dz * scale, forwardZ = dx * scale;
            var stripe = new List<DPoint> {
                D(left),
                new DPoint { x = left.x + forwardX, z = left.z + forwardZ },
                new DPoint { x = right.x + forwardX, z = right.z + forwardZ },
                D(right)
            };
            var vertices = new List<Point3>();
            var indices = new List<int>();
            for (int i = 0; i < pitSurface.Triangles.Length; i += 3)
            {
                var a = D(pitSurface.Vertices[pitSurface.Triangles[i]]);
                var b = D(pitSurface.Vertices[pitSurface.Triangles[i + 1]]);
                var c = D(pitSurface.Vertices[pitSurface.Triangles[i + 2]]);
                if (!BoundsOverlap(stripe, a, b, c)) continue;

                // Pit surface faces have upward normals and clockwise XZ winding.
                var clipped = Half(Half(Half(stripe, a, b, -1), b, c, -1), c, a, -1);
                for (int j = 1; j + 1 < clipped.Count; j++)
                {
                    var first = new Point3((float)clipped[0].x, paintHeight, (float)clipped[0].z);
                    var second = new Point3((float)clipped[j].x, paintHeight, (float)clipped[j].z);
                    var third = new Point3((float)clipped[j + 1].x, paintHeight, (float)clipped[j + 1].z);
                    // A sliver along a mesh seam can collapse when rounded to Unity vertices.
                    if (Cross(D(first), D(second), D(third)) >= -1e-8) continue;
                    // The clipped stripe sits on the containing triangle's plane.
                    var va = pitSurface.Vertices[pitSurface.Triangles[i]];
                    var vb = pitSurface.Vertices[pitSurface.Triangles[i + 1]];
                    var vc = pitSurface.Vertices[pitSurface.Triangles[i + 2]];
                    if (va.y != 0 || vb.y != 0 || vc.y != 0)
                    {
                        first.y += RoadElevation.Plane(va, vb, vc, first.x, first.z);
                        second.y += RoadElevation.Plane(va, vb, vc, second.x, second.z);
                        third.y += RoadElevation.Plane(va, vb, vc, third.x, third.z);
                    }
                    int start = vertices.Count;
                    vertices.Add(first);
                    vertices.Add(second);
                    vertices.Add(third);
                    indices.Add(start);
                    indices.Add(start + 1);
                    indices.Add(start + 2);
                }
            }
            return new RoadDetailMesh { vertices = vertices.ToArray(), triangles = indices.ToArray() };
        }

        // Shared exact triangle subtraction for joined pit asphalt and visual
        // shoulders at acute merge mouths. No driving geometry is mutated.
        internal static RoadRibbonMesh SubtractSurface(RoadRibbonMesh source,RoadRibbonMesh road)
        {
            var vertices=new List<Point3>();var triangles=new List<int>();
            var clips = new FaceIndex(road);
            for(int t=0;t<source.Triangles.Length;t+=3)
            {
                var pieces=new List<List<DPoint>>{new List<DPoint>{D(source.Vertices[source.Triangles[t]]),D(source.Vertices[source.Triangles[t+1]]),D(source.Vertices[source.Triangles[t+2]])}};
                var bounds = new ClipBounds(pieces);
                int cursor = 0;
                while (clips.Next(ref cursor, clips.Faces.Length, bounds, out var face))
                {
                    var clip = face.points;
                    double sign = face.winding > 0 ? 1 : -1;
                    var next=new List<List<DPoint>>();
                    foreach(var piece in pieces)
                    {
                        if(!BoundsOverlap(piece,clip[0],clip[1],clip[2])){next.Add(piece);continue;}
                        var inside=piece;
                        for(int edge=0;edge<3&&inside.Count>=3;edge++)
                        {
                            var outside=Half(inside,clip[edge],clip[(edge+1)%3],-sign);
                            if(Area(outside)>1e-10)next.Add(outside);
                            inside=Half(inside,clip[edge],clip[(edge+1)%3],sign);
                        }
                    }
                    pieces=next;
                    if (pieces.Count == 0) break;
                    // Test the actual rounded vertices after each cut, including shared seams.
                    bounds = new ClipBounds(pieces);
                }
                foreach(var piece in pieces)for(int i=1;i+1<piece.Count;i++)
                {
                    var a=P(piece[0]);var b=P(piece[i]);var c=P(piece[i+1]);
                    double cross=Cross(D(a),D(b),D(c));if(Math.Abs(cross)<1e-9)continue;
                    if(cross>0){var swap=b;b=c;c=swap;}
                    int first=vertices.Count;vertices.Add(a);vertices.Add(b);vertices.Add(c);triangles.Add(first);triangles.Add(first+1);triangles.Add(first+2);
                }
            }
            return new RoadRibbonMesh(vertices.ToArray(),triangles.ToArray());
        }

        // The visual verge can fold back across itself where the road and pit
        // outlines meet. Keep the union, with one triangle layer per point.
        internal static RoadRibbonMesh RemoveVisualOverdraw(RoadRibbonMesh source)
        {
            const double minimumOverlap = 1e-7;
            var vertices = new List<Point3>();
            var triangles = new List<int>();
            var clips = new FaceIndex(source);
            for (int i = 0; i < clips.Faces.Length; i++)
            {
                var face = clips.Faces[i];
                if (Math.Abs(face.winding) < 1e-9) continue;
                var pieces = new List<List<DPoint>> { new List<DPoint>(face.points) };
                int cursor = 0;
                while (pieces.Count != 0 && clips.Next(ref cursor, i, face.bounds, out var other))
                {
                    if (Math.Abs(other.winding) < 1e-9 ||
                        face.bounds.maxX <= other.bounds.minX || face.bounds.minX >= other.bounds.maxX ||
                        face.bounds.maxZ <= other.bounds.minZ || face.bounds.minZ >= other.bounds.maxZ) continue;
                    var clip = other.points;
                    double sign = other.winding > 0 ? 1 : -1;
                    var next = new List<List<DPoint>>();
                    foreach (var piece in pieces)
                    {
                        var intersection = piece;
                        for (int j = 0; j < 3 && intersection.Count >= 3; j++)
                            intersection = Half(intersection,clip[j],clip[(j+1)%3],sign);
                        if (Area(intersection) <= minimumOverlap) { next.Add(piece); continue; }
                        var remaining = piece;
                        for (int j = 0; j < 3 && remaining.Count >= 3; j++)
                        {
                            var outside = Half(remaining,clip[j],clip[(j+1)%3],-sign);
                            if (Area(outside) > 1e-10) next.Add(outside);
                            remaining = Half(remaining,clip[j],clip[(j+1)%3],sign);
                        }
                    }
                    pieces = next;
                }
                foreach (var piece in pieces)
                    for (int j = 1; j+1 < piece.Count; j++)
                    {
                        var a=P(piece[0]);var b=P(piece[j]);var c=P(piece[j+1]);
                        double winding=Cross(D(a),D(b),D(c));
                        if (Math.Abs(winding)<1e-9) continue;
                        if (winding>0) { var swap=b;b=c;c=swap; }
                        int first=vertices.Count;
                        vertices.Add(a);vertices.Add(b);vertices.Add(c);
                        triangles.Add(first);triangles.Add(first+1);triangles.Add(first+2);
                    }
            }
            return new RoadRibbonMesh(vertices.ToArray(),triangles.ToArray());
        }

        // Consecutive faces follow the road. Group adjacent ranges without sorting:
        // changing the clipping order can change the triangulation at a pit merge.
        // Each range points past its descendants so disjoint ranges cost one test.
        private sealed class FaceIndex
        {
            private struct Range
            {
                internal ClipBounds bounds;
                internal int first, next;
            }
            private readonly Range[] ranges;
            internal readonly ClipFace[] Faces;

            internal FaceIndex(RoadRibbonMesh mesh)
            {
                Faces = new ClipFace[mesh.Triangles.Length / 3];
                for (int i = 0; i < Faces.Length; ++i)
                    Faces[i] = new ClipFace(new[] {
                        D(mesh.Vertices[mesh.Triangles[3*i]]),
                        D(mesh.Vertices[mesh.Triangles[3*i+1]]),
                        D(mesh.Vertices[mesh.Triangles[3*i+2]])
                    });
                ranges = new Range[Math.Max(0, 2 * Faces.Length - 1)];
                if (Faces.Length > 0) Build(0, 0, Faces.Length);
            }

            private int Build(int index, int first, int count)
            {
                int next = index + 1;
                ClipBounds bounds;
                if (count == 1) bounds = Faces[first].bounds;
                else
                {
                    int half = count / 2;
                    int right = Build(index + 1, first, half);
                    next = Build(right, first + half, count - half);
                    bounds = new ClipBounds(ranges[index + 1].bounds, ranges[right].bounds);
                }
                ranges[index] = new Range { bounds = bounds, first = first, next = next };
                return next;
            }

            internal bool Next(ref int cursor, int limit, ClipBounds bounds, out ClipFace face)
            {
                while (cursor < ranges.Length)
                {
                    var range = ranges[cursor++];
                    if (range.first >= limit) break;
                    if (bounds.maxX < range.bounds.minX || bounds.minX > range.bounds.maxX ||
                        bounds.maxZ < range.bounds.minZ || bounds.minZ > range.bounds.maxZ)
                        cursor = range.next;
                    else if (cursor == range.next)
                    {
                        face = Faces[range.first];
                        return true;
                    }
                }
                face = default;
                return false;
            }
        }

        private readonly struct ClipFace
        {
            public readonly DPoint[] points;
            public readonly ClipBounds bounds;
            public readonly double winding;
            public ClipFace(DPoint[] points)
            {
                this.points=points;
                bounds = new ClipBounds(points[0], points[1], points[2]);
                winding = Cross(points[0], points[1], points[2]);
            }
        }
        private readonly struct ClipBounds
        {
            public readonly double minX,maxX,minZ,maxZ;
            public ClipBounds(DPoint a, DPoint b, DPoint c)
            {
                minX=Math.Min(a.x,Math.Min(b.x,c.x));maxX=Math.Max(a.x,Math.Max(b.x,c.x));
                minZ=Math.Min(a.z,Math.Min(b.z,c.z));maxZ=Math.Max(a.z,Math.Max(b.z,c.z));
            }
            public ClipBounds(ClipBounds a, ClipBounds b)
            {
                minX = Math.Min(a.minX, b.minX); maxX = Math.Max(a.maxX, b.maxX);
                minZ = Math.Min(a.minZ, b.minZ); maxZ = Math.Max(a.maxZ, b.maxZ);
            }
            public ClipBounds(List<List<DPoint>> pieces)
            {
                minX = minZ = double.MaxValue;
                maxX = maxZ = double.MinValue;
                foreach (var piece in pieces)
                    foreach (var p in piece)
                    {
                        minX = Math.Min(minX, p.x); maxX = Math.Max(maxX, p.x);
                        minZ = Math.Min(minZ, p.z); maxZ = Math.Max(maxZ, p.z);
                    }
            }
        }
        private struct DPoint {public double x,z;public DPoint(double x,double z){this.x=x;this.z=z;}}
        private static DPoint D(Point3 p){return new DPoint(p.x,p.z);}
        private static Point3 P(DPoint p){return new Point3((float)p.x,0,(float)p.z);}
        private static double Cross(DPoint a,DPoint b,DPoint p){return (b.x-a.x)*(p.z-a.z)-(b.z-a.z)*(p.x-a.x);}
        private static double Area(List<DPoint> p){double area=0;for(int i=0;i<p.Count;i++)area+=p[i].x*p[(i+1)%p.Count].z-p[(i+1)%p.Count].x*p[i].z;return Math.Abs(area)*.5;}
        private static bool BoundsOverlap(List<DPoint> p,DPoint a,DPoint b,DPoint c)
        {
            double minX=double.MaxValue,minZ=minX,maxX=double.MinValue,maxZ=maxX;
            foreach(var v in p){minX=Math.Min(minX,v.x);maxX=Math.Max(maxX,v.x);minZ=Math.Min(minZ,v.z);maxZ=Math.Max(maxZ,v.z);}
            return maxX>=Math.Min(a.x,Math.Min(b.x,c.x))&&minX<=Math.Max(a.x,Math.Max(b.x,c.x))&&maxZ>=Math.Min(a.z,Math.Min(b.z,c.z))&&minZ<=Math.Max(a.z,Math.Max(b.z,c.z));
        }
        private static List<DPoint> Half(List<DPoint> p,DPoint a,DPoint b,double sign)
        {
            var result=new List<DPoint>();if(p.Count==0)return result;
            var previous=p[p.Count-1];double pd=Cross(a,b,previous)*sign;
            foreach(var current in p)
            {
                double cd=Cross(a,b,current)*sign;bool pi=pd>=0,ci=cd>=0;
                if(pi!=ci){double t=pd/(pd-cd);result.Add(new DPoint(previous.x+(current.x-previous.x)*t,previous.z+(current.z-previous.z)*t));}
                if(ci)result.Add(current);previous=current;pd=cd;
            }
            return result;
        }
        public static float[] Widths(PitLane pit)
        {
            if(pit==null||pit.points==null||pit.points.Length<2)throw new ArgumentException("Pit road needs an open centreline.");
            var distances=new float[pit.points.Length];
            for(int i=1;i<distances.Length;i++)distances[i]=distances[i-1]+RaceFeatureRules.Distance(pit.points[i-1],pit.points[i]);
            var widths=new float[distances.Length];
            for(int i=0;i<widths.Length;i++)
            {
                float endDistance=Math.Min(distances[i],distances[distances.Length-1]-distances[i]);
                float t=Math.Min(1,endDistance/18);
                // Cap inside the main road, flare through the merge, then settle
                // to the service width. A broad end cap leaves asphalt spurs.
                widths[i]=pit.width*(.95f+.05f*t+.4f*(float)Math.Sin(Math.PI*t));
            }
            return widths;
        }
        public static RoadRibbonMesh Build(PitLane pit,TrackData main=null)
        {
            var widths=Widths(pit);int count=pit.points.Length;
            var directions=new Point3[count-1];
            for(int i=0;i<count-1;i++)
            {
                float length=RaceFeatureRules.Distance(pit.points[i],pit.points[i+1]);
                if(length<.1f)throw new ArgumentException("Degenerate pit road segment.");
                directions[i]=new Point3((pit.points[i+1].x-pit.points[i].x)/length,0,(pit.points[i+1].z-pit.points[i].z)/length);
            }
            var vertices=new Point3[count*2];
            for(int i=0;i<count;i++)
            {
                var before=directions[Math.Max(0,i-1)];var after=directions[Math.Min(count-2,i)];
                float nx=-before.z-after.z,nz=before.x+after.x;
                float length=(float)Math.Sqrt(nx*nx+nz*nz);
                if(length<.01f)throw new ArgumentException("Reversing pit road join.");
                nx/=length;nz/=length;float dot=-nx*after.z+nz*after.x;
                if(dot<.5f)throw new ArgumentException("Pit road join is too sharp.");
                float offset=widths[i]/2/dot;var p=pit.points[i];
                vertices[2*i]=new Point3(p.x+nx*offset,0,p.z+nz*offset);
                vertices[2*i+1]=new Point3(p.x-nx*offset,0,p.z-nz*offset);
            }
            if(main!=null)
            {
                var road=RoadRibbonBuilder.Build(main);
                var service=pit.stalls[pit.stalls.Length/2].position;
                bool pitInside=InsideLoop(main.centreline,service);
                for(int i=0;i<vertices.Length;i++)
                {
                    var p=vertices[i];
                    if(RaceFeatureRules.Distance(p,pit.points[0])>30&&RaceFeatureRules.Distance(p,pit.points[count-1])>30)continue;
                    // A flared merge may overlap the racing surface, but must not
                    // spill out through its opposite verge as an asphalt spur.
                    if(InsideLoop(main.centreline,p)==pitInside||FeatureRules.InsideRoad(road,p))continue;
                    float best=float.MaxValue;var nearest=p;
                    for(int j=0;j<main.centreline.Length;j++)for(int side=0;side<2;side++)
                    {
                        var a=road.Vertices[2*j+side];var b=road.Vertices[2*((j+1)%main.centreline.Length)+side];
                        float dx=b.x-a.x,dz=b.z-a.z;
                        float t=Math.Max(0,Math.Min(1,((p.x-a.x)*dx+(p.z-a.z)*dz)/(dx*dx+dz*dz)));
                        var q=new Point3(a.x+dx*t,0,a.z+dz*t);float distance=RaceFeatureRules.Distance(p,q);
                        if(distance<best){best=distance;nearest=q;}
                    }
                    vertices[i]=nearest;
                }
            }
            var triangles=new int[(count-1)*6];
            for(int i=0;i<count-1;i++)
            {
                int t=6*i;triangles[t]=2*i;triangles[t+1]=2*i+2;triangles[t+2]=2*i+1;
                triangles[t+3]=2*i+1;triangles[t+4]=2*i+2;triangles[t+5]=2*i+3;
            }
            RoadElevation.Create(main)?.LiftAll(vertices);
            return new RoadRibbonMesh(vertices,triangles);
        }
        private static bool InsideLoop(Point3[] points,Point3 p)
        {
            bool inside=false;
            for(int i=0,j=points.Length-1;i<points.Length;j=i++)
            {
                var a=points[i];var b=points[j];
                if((a.z>p.z)!=(b.z>p.z)&&p.x<(b.x-a.x)*(p.z-a.z)/(b.z-a.z)+a.x)inside=!inside;
            }
            return inside;
        }
        public static void ServiceSegments(PitLane pit,out int first,out int last)
        {
            first=pit.points.Length-1;last=1;
            foreach(var stall in pit.stalls)
            {
                float closest=float.MaxValue;int selected=1;
                for(int i=1;i<pit.points.Length;i++)
                {
                    float distance=RaceFeatureRules.DistanceToLane(stall.position,new[]{pit.points[i-1],pit.points[i]});
                    if(distance<closest){closest=distance;selected=i;}
                }
                first=Math.Min(first,selected);last=Math.Max(last,selected);
            }
        }
    }
}
