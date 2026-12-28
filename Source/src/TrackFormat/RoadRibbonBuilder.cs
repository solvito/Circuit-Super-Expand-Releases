using System;

namespace CircuitSuperExpand.TrackFormat
{
    /// <summary>Normalised distance around the closed XZ plan and height in metres.</summary>
    [Serializable]
    public sealed class ElevationKey
    {
        public float fraction, height;
    }

    /// <summary>
    /// Periodic monotone cubic height profile. Surface queries use the actual
    /// two triangles per section, including their mitered joins. The XZ plan
    /// remains the shared parameter for timing, AI and placement.
    /// </summary>
    public sealed class RoadElevation
    {
        public const int MaximumKeys = 256;
        public const float MaximumGrade = .35f, MaximumHeight = 150f;
        public float HalfWidth { get; }
        public float Length => (float)length;

        private readonly double length;
        private readonly double[] stations, heights, slope;
        private readonly Point3[] axis, edges;
        private readonly Node[] nodes;
        private readonly VergePoint[] verge;

        public static RoadElevation Create(TrackData data)
        {
            if (!(data?.elevation?.Length > 0)) return null;
            var outline = RoadRibbonBuilder.Sections(data, false, out _, out _, out _);
            return new RoadElevation(data, outline, true);
        }

        internal static void Raise(TrackData data, Point3[] vertices)
        {
            // Builder already owns these vertices. No index needed just to
            // evaluate a height at each pair of edge points.
            new RoadElevation(data, vertices, false);
        }

        private RoadElevation(TrackData data, Point3[] vertices, bool spatial)
        {
            var keys = data.elevation;
            if (keys.Length < 2 || keys.Length > MaximumKeys)
                throw new InvalidOperationException("Provide 2 to 256 elevation keys, or disable the profile.");
            HalfWidth = data.roadWidth * .5f;
            axis = spatial ? (Point3[])data.centreline.Clone() : data.centreline;
            edges = vertices;
            var distance = new double[axis.Length + 1];
            for (int i = 0; i < axis.Length; i++)
            {
                var a = axis[i]; var b = axis[(i+1)%axis.Length];
                double dx = b.x-a.x, dz = b.z-a.z;
                distance[i+1] = distance[i] + Math.Sqrt(dx*dx + dz*dz);
            }
            length = distance[axis.Length];
            int n = keys.Length;
            stations = new double[n+1]; heights = new double[n+1]; slope = new double[n+1];
            for (int i = 0; i < n; i++)
            {
                var k = keys[i];
                if (k == null || !PackageRules.Finite(k.fraction) || k.fraction < 0 || k.fraction >= 1 ||
                    !PackageRules.Finite(k.height) || Math.Abs(k.height) > MaximumHeight)
                    throw new InvalidOperationException("Invalid elevation key " + i + ". Use a fraction in [0,1) and height within Â±150 m.");
                stations[i] = length * k.fraction;
                heights[i] = k.height;
            }
            stations[n] = stations[0] + length;
            heights[n] = heights[0];
            var width = new double[n]; var secant = new double[n];
            for (int i = 0; i < n; i++)
            {
                width[i] = stations[i+1] - stations[i];
                if (width[i] < .49999)
                    throw new InvalidOperationException("Elevation keys must increase by at least 0.5 m, including the lap seam.");
                secant[i] = (heights[i+1] - heights[i]) / width[i];
            }
            for (int i = 0; i < n; i++)
            {
                // Weighted harmonic mean of the neighbouring grades. Crest
                // and trough tangents are horizontal to prevent overshoot.
                int j = (i+n-1)%n;
                if (secant[i]*secant[j] <= 0) continue;
                double a = 2*width[i]+width[j], b = width[i]+2*width[j];
                slope[i] = (a+b)/(a/secant[j] + b/secant[i]);
            }
            slope[n] = slope[0];
            for (int i = 0; i < n; i++)
            {
                // The derivative is quadratic. Check its interior extremum
                // too, as safe key-to-key slopes alone are insufficient.
                double a = 3*(slope[i]+slope[i+1]-2*secant[i]);
                double b = 6*secant[i]-4*slope[i]-2*slope[i+1];
                double t = a == 0 ? 0 : -b/(2*a);
                double peak = Math.Max(Math.Abs(slope[i]), Math.Abs(slope[i+1]));
                if (t>0 && t<1) peak = Math.Max(peak,Math.Abs(slope[i]+t*(b+t*a)));
                if (peak > MaximumGrade + 1e-6)
                    throw new InvalidOperationException("Grade exceeds 35% after elevation key " + i + ". Increase spacing or reduce the height change.");
            }
            for (int i = 0; i < axis.Length; i++)
            {
                float h = Sample(distance[i], false);
                edges[2*i].y = edges[2*i+1].y = h;
            }
            if (!spatial) return;
            nodes = new Node[axis.Length*2-1];
            var samples = new System.Collections.Generic.List<VergePoint>(axis.Length * 4);
            Index(0, 0, axis.Length, samples);
            verge = samples.ToArray();
        }

        public float At(float fraction) => Sample(Wrap(fraction), false);
        public float Grade(float fraction) => Sample(Wrap(fraction), true);
        private double Wrap(float f)
        {
            if (!PackageRules.Finite(f)) throw new ArgumentOutOfRangeException(nameof(f));
            return (f-Math.Floor(f))*length;
        }

        private float Sample(double s, bool grade)
        {
            if (s < stations[0]) s += length;
            int i = Array.BinarySearch(stations,s);
            if (i >= 0) return (float)(grade ? slope[i] : heights[i]);
            i = ~i-1;
            double width = stations[i+1]-stations[i];
            double t = (s-stations[i])/width;
            double secant = (heights[i+1]-heights[i])/width;
            double b = 3*secant-2*slope[i]-slope[i+1], a = slope[i]+slope[i+1]-2*secant;
            return (float)(grade ? slope[i]+t*(2*b+t*3*a) :
                heights[i]+width*t*(slope[i]+t*(b+t*a)));
        }

        public Point3 Lift(Point3 p) => new Point3(p.x,p.y+Height(p.x,p.z),p.z);
        public float Height(Point3 p) => Height(p.x,p.z);
        internal void LiftAll(Point3[] points)
        {
            for (int i=0; i<points.Length; i++) points[i].y += Height(points[i]);
        }

        // Ordered bounding-volume hierarchy. Both queries are read-only
        // and allocation-free for terrain generation and runtime placement.
        private struct Node
        {
            public int right, segment, start, end;
            public float minX, minZ, maxX, maxZ;
            public void Extend(Point3 p)
            {
                minX = Math.Min(minX,p.x); maxX = Math.Max(maxX,p.x);
                minZ = Math.Min(minZ,p.z); maxZ = Math.Max(maxZ,p.z);
            }
            public double LowerBound(float x,float z)
            {
                double dx = x<minX ? minX-x : x>maxX ? x-maxX : 0;
                double dz = z<minZ ? minZ-z : z>maxZ ? z-maxZ : 0;
                return dx*dx + dz*dz;
            }
        }

        private struct VergePoint
        {
            public float x, z, height, weight;
        }

        private void Index(int index,int first,int count,System.Collections.Generic.List<VergePoint> samples)
        {
            if (count == 1)
            {
                var p = axis[first];
                var n = new Node { segment=first, minX=p.x, maxX=p.x, minZ=p.z, maxZ=p.z };
                n.Extend(axis[(first+1)%axis.Length]);
                for (int i=0;i<4;i++) n.Extend(edges[(2*first+i)%edges.Length]);
                // Integrate along the actual edges. A dense turn and a sparsely
                // sampled straight must contribute by length, not vertex count.
                n.start=samples.Count;
                for (int k=0;k<2;k++)
                {
                    int a=2*first+k, b=(a+2)%edges.Length;
                    float dx=edges[b].x-edges[a].x, dz=edges[b].z-edges[a].z;
                    double span=Math.Sqrt(dx*dx+dz*dz);
                    int steps=Math.Max(1,(int)Math.Ceiling(span/Math.Max(2.5,length/12000)));
                    for (int t=0;t<steps;t++)
                    {
                        float u=(t+.5f)/steps;
                        samples.Add(new VergePoint {
                            x=edges[a].x+dx*u, z=edges[a].z+dz*u,
                            height=edges[a].y+(edges[b].y-edges[a].y)*u, weight=(float)(span/steps) });
                    }
                }
                n.end=samples.Count;
                nodes[index]=n;
                return;
            }
            int split = count/2, right = index+2*split;
            Index(index+1,first,split,samples);
            Index(right,first+split,count-split,samples);
            var left=nodes[index+1]; var rightNode=nodes[right];
            nodes[index] = new Node { right=right,
                minX=Math.Min(left.minX,rightNode.minX), minZ=Math.Min(left.minZ,rightNode.minZ),
                maxX=Math.Max(left.maxX,rightNode.maxX), maxZ=Math.Max(left.maxZ,rightNode.maxZ) };
        }

        private static double Project(Point3 a,Point3 b,float x,float z,out double h)
        {
            double dx=(double)b.x-a.x, dz=(double)b.z-a.z;
            double px=(double)x-a.x, pz=(double)z-a.z;
            double squared = dx*dx + dz*dz;
            double t = squared==0 ? 0 : Math.Max(0,Math.Min(1,(px*dx+pz*dz)/squared));
            h = a.y + ((double)b.y-a.y)*t;
            px-=t*dx; pz-=t*dz;
            return px*px+pz*pz;
        }

        private static bool Triangle(Point3 a,Point3 b,Point3 c,float x,float z,out double h)
        {
            double ux=(double)b.x-a.x, uz=(double)b.z-a.z;
            double vx=(double)c.x-a.x, vz=(double)c.z-a.z;
            double dx=(double)x-a.x, dz=(double)z-a.z;
            double det = ux*vz-uz*vx;
            if (det==0) { h=a.y; return false; }
            double u=(dx*vz-dz*vx)/det, v=(ux*dz-uz*dx)/det;
            h=a.y+u*(b.y-a.y)+v*(c.y-a.y);
            return u>=-1e-7 && v>=-1e-7 && u+v<=1.0000001;
        }

        internal static float Plane(Point3 a,Point3 b,Point3 c,float x,float z)
        {
            Triangle(a,b,c,x,z,out double h);
            return (float)h;
        }

        private void Nearest(int index,float x,float z,bool center,ref double best,ref double h)
        {
            var n=nodes[index];
            if (n.right!=0)
            {
                int a=index+1,b=n.right;
                double da=nodes[a].LowerBound(x,z),db=nodes[b].LowerBound(x,z);
                if (db<da)
                {
                    if (db<best) Nearest(b,x,z,center,ref best,ref h);
                    if (da<best) Nearest(a,x,z,center,ref best,ref h);
                }
                else
                {
                    if (da<best) Nearest(a,x,z,center,ref best,ref h);
                    if (db<best) Nearest(b,x,z,center,ref best,ref h);
                }
                return;
            }
            int i=n.segment, j=(i+1)%axis.Length;
            if (center)
            {
                best=Math.Min(best,Project(axis[i],axis[j],x,z,out _));
                return;
            }
            i*=2; j*=2;
            if (n.LowerBound(x,z)==0 &&
                (Triangle(edges[i],edges[j],edges[i+1],x,z,out double y) ||
                 Triangle(edges[i+1],edges[j],edges[j+1],x,z,out y)))
            {
                best=0; h=y; return;
            }
            for (int k=0;k<2;k++)
            {
                double d=Project(edges[i+k],edges[j+k],x,z,out double edgeHeight);
                if (d<best) { best=d; h=edgeHeight; }
            }
        }

        private void Blend(int index,float x,float z,double limit,ref double weight,ref double sum)
        {
            var n=nodes[index];
            if (n.LowerBound(x,z)>=limit) return;
            if (n.right!=0)
            {
                Blend(index+1,x,z,limit,ref weight,ref sum);
                Blend(n.right,x,z,limit,ref weight,ref sum);
                return;
            }
            for (int i=n.start;i<n.end;i++)
            {
                var q=verge[i];
                double dx=x-q.x,dz=z-q.z;
                double d=dx*dx+dz*dz;
                if (d>=limit) continue;
                double u=1-d/limit;
                double w=q.weight*u*u*u/(d+4);
                weight+=w; sum+=w*q.height;
            }
        }

        private void Join(int index,float x,float z,double limit,ref double weight,ref double sum)
        {
            var n=nodes[index];
            if (n.LowerBound(x,z)>=limit) return;
            if (n.right!=0)
            {
                Join(index+1,x,z,limit,ref weight,ref sum);
                Join(n.right,x,z,limit,ref weight,ref sum);
                return;
            }
            int i=2*n.segment, j=(i+2)%edges.Length;
            for (int k=0;k<2;k++)
            {
                double d=Project(edges[i+k],edges[j+k],x,z,out double h);
                if (d>=limit) continue;
                double u=1-d/limit;
                double w=u*u*u;
                weight+=w; sum+=w*h;
            }
        }

        public float Distance(float x,float z)
        {
            double best=double.PositiveInfinity,h=0;
            Nearest(0,x,z,true,ref best,ref h);
            return (float)Math.Sqrt(best);
        }

        public float Height(float x,float z)
        {
            double best=double.PositiveInfinity,h=0;
            Nearest(0,x,z,false,ref best,ref h);
            if (best<1e-8) return (float)h;
            if (best<5.6*5.6)
            {
                // Blend adjacent projections only at miter joins. A hard
                // nearest-edge switch leaves visible sub-centimetre steps.
                double nearWeight=0, nearSum=0;
                Join(0,x,z,best*1.5,ref nearWeight,ref nearSum);
                if (nearWeight>0) h=nearSum/nearWeight;
                if (best<=9) return (float)h;
            }
            if (best>=110*110) return 0;
            // Keep the first 3 m of runoff on the nearest road edge. Across
            // a narrow hairpin, blend both opposing slopes before the median,
            // using a smooth compact support wider than the gap between lanes.
            double d=Math.Sqrt(best), radius=Math.Max(24, d*1.5);
            double weight=0, sum=0;
            Blend(0,x,z,radius*radius,ref weight,ref sum);
            if (weight>0)
            {
                double a=Math.Min(1,(d-3)/2.6);
                h+=(sum/weight-h)*a*a*(3-2*a);
            }
            if (best>100)
            {
                double t=(d-10)/100;
                h*=1-t*t*(3-2*t);
            }
            return (float)h;
        }
    }



    /// <summary>Positions and upward-facing triangle indices, with no Unity or game dependencies.</summary>
    public sealed class RoadRibbonMesh
    {
        public Point3[] Vertices { get; private set; }
        public int[] Triangles { get; private set; }

        internal RoadRibbonMesh(Point3[] vertices, int[] triangles)
        {
            Vertices = vertices;
            Triangles = triangles;
        }
    }

    /// <summary>
    /// Builds a constant-width strip with optional longitudinal elevation around a simple closed polyline, using
    /// intersections of adjacent offset lines (miter joins). It does not smooth
    /// corners, generate terrain, support banking/bridges, or repair bad layouts.
    ///
    /// This deliberately conservative proof supports well-spaced ovals and
    /// rectangles: miter distance is limited to twice the half-width, both sides
    /// of each edge must retain at least 2% of road width, and non-neighbouring
    /// strips may neither overlap nor touch. Dense samples on an otherwise
    /// valid curve can therefore be rejected. Intersection checking is O(n^2),
    /// bounded by the existing schema's 2048-point limit. No repeated closing
    /// point is required; the final segment closes to the first pair of vertices.
    /// Full package/checkpoint/surface validation remains PackageRules' job.
    /// </summary>
    public static class RoadRibbonBuilder
    {
        private const double ContactTolerance = 0.0001;
        private const double MaximumMiterRatio = 2.0;

        internal static Point3[] Sections(TrackData data, bool check,
            out V2[] left, out V2[] right, out V2[] tangents)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (!data.closed) throw Invalid("Road ribbon requires a closed centreline.");
            if (!PackageRules.Finite(data.roadWidth) || data.roadWidth < 4 || data.roadWidth > 40)
                throw Invalid("Road width must be finite and between 4 and 40 units.");
            var input = data.centreline;
            if (input == null || input.Length < 4 || input.Length > 2048)
                throw Invalid("Road ribbon requires 4-2048 centreline points without a repeated closing point.");

            int count = input.Length;
            var points = new V2[count];
            tangents = new V2[count];
            var lengths = new double[count];
            for (int i = 0; i < count; i++)
            {
                var p = input[i];
                if (!PackageRules.Finite(p.x) || !PackageRules.Finite(p.y) || !PackageRules.Finite(p.z)
                    || Math.Abs(p.x) > 10000 || Math.Abs(p.z) > 10000)
                    throw Invalid("Nonfinite or out-of-range centreline point " + i + ".");
                if (Math.Abs(p.y) > 0.001)
                    throw Invalid("Centreline point " + i + " is not flat at y=0. Use elevation keys to set height.");
                points[i] = new V2(p.x, p.z);
            }
            for (int i = 0; i < count; i++)
            {
                var edge = points[(i + 1) % count] - points[i];
                lengths[i] = Math.Sqrt(edge.LengthSquared);
                if (lengths[i] < 0.1)
                    throw Invalid("Degenerate centreline edge " + i + "; do not repeat the closing point.");
                tangents[i] = edge / lengths[i];
                var previousEdge = points[i] - points[(i + count - 1) % count];
                double previousLength = Math.Sqrt(previousEdge.LengthSquared);
                if (previousLength >= 0.1 && Dot(previousEdge / previousLength, tangents[i]) <= -0.95)
                    throw Invalid("Reversing centreline join at point " + i + ".");
            }
            // Spatial queries reuse the same section geometry without repeating
            // the package validator's quadratic intersection pass.
            for (int i = 0; check && i < count; i++)
                for (int j = i + 2; j < count; j++)
                {
                    if (i == 0 && j == count - 1) continue;
                    if (SegmentsTouch(points[i], points[(i + 1) % count], points[j], points[(j + 1) % count]))
                        throw Invalid("Centreline edges " + i + " and " + j + " intersect or touch.");
                }

            double halfWidth = data.roadWidth * 0.5;
            var vertices = new Point3[count * 2];
            left = new V2[count];
            right = new V2[count];
            for (int i = 0; i < count; i++)
            {
                var previous = tangents[(i + count - 1) % count];
                var next = tangents[i];
                var normalSum = LeftNormal(previous) + LeftNormal(next);
                double sumLength = Math.Sqrt(normalSum.LengthSquared);
                if (sumLength <= ContactTolerance)
                    throw Invalid("Reversing centreline join at point " + i + ".");
                var miterDirection = normalSum / sumLength;
                double denominator = Dot(miterDirection, LeftNormal(next));
                if (denominator <= 0 || 1.0 / denominator > MaximumMiterRatio)
                    throw Invalid("Tight join at point " + i + ": miter exceeds twice the half-width.");
                var offset = miterDirection * (halfWidth / denominator);
                vertices[2 * i] = new Point3((float)(points[i].X + offset.X), 0, (float)(points[i].Z + offset.Z));
                vertices[2 * i + 1] = new Point3((float)(points[i].X - offset.X), 0, (float)(points[i].Z - offset.Z));
                // Validate the actual float positions consumers will receive.
                left[i] = new V2(vertices[2 * i].x, vertices[2 * i].z);
                right[i] = new V2(vertices[2 * i + 1].x, vertices[2 * i + 1].z);
            }

            return vertices;
        }

        public static RoadRibbonMesh Build(TrackData data)
        {
            var vertices = Sections(data, true, out var left, out var right, out var tangents);
            int count = left.Length;
            if (data.elevation?.Length > 0) RoadElevation.Raise(data, vertices);
            var triangles = new int[count * 6];
            var strips = new Strip[count];
            for (int i = 0; i < count; i++)
            {
                int next = (i + 1) % count;
                double clearance = Math.Max(0.01, data.roadWidth * 0.02);
                if (Dot(left[next] - left[i], tangents[i]) <= clearance
                    || Dot(right[next] - right[i], tangents[i]) <= clearance)
                    throw Invalid("Tight or overlapping joins consume road edge " + i + "; increase spacing or reduce width.");
                if (UpArea(left[i], left[next], right[i]) <= ContactTolerance
                    || UpArea(right[i], left[next], right[next]) <= ContactTolerance)
                    throw Invalid("Degenerate or inverted road triangles at edge " + i + ".");
                int t = 6 * i;
                triangles[t] = 2 * i;
                triangles[t + 1] = 2 * next;
                triangles[t + 2] = 2 * i + 1;
                triangles[t + 3] = 2 * i + 1;
                triangles[t + 4] = 2 * next;
                triangles[t + 5] = 2 * next + 1;
                strips[i] = new Strip(left[i], left[next], right[next], right[i]);
            }
            for (int i = 0; i < count; i++)
                for (int j = i + 2; j < count; j++)
                {
                    if (i == 0 && j == count - 1) continue;
                    if (StripsTouch(strips[i], strips[j]))
                        throw Invalid("Road strips at edges " + i + " and " + j + " overlap or touch; increase separation or reduce width.");
                }
            return new RoadRibbonMesh(vertices, triangles);
        }

        private static bool StripsTouch(Strip first, Strip second)
        {
            if (first.MaxX < second.MinX - ContactTolerance || second.MaxX < first.MinX - ContactTolerance
                || first.MaxZ < second.MinZ - ContactTolerance || second.MaxZ < first.MinZ - ContactTolerance) return false;
            var a = first.Points;
            var b = second.Points;
            for (int k = 0; k < 4; k++)
                for (int l = 0; l < 4; l++)
                    if (SegmentsTouch(a[k], a[(k + 1) % 4], b[l], b[(l + 1) % 4])) return true;
            return InStrip(a[0], b) || InStrip(b[0], a);
        }

        private static bool InStrip(V2 p, V2[] q)
        {
            return InTriangle(p, q[0], q[1], q[3]) || InTriangle(p, q[3], q[1], q[2]);
        }

        private static bool InTriangle(V2 p, V2 a, V2 b, V2 c)
        {
            return Orientation(a, b, p) <= 0 && Orientation(b, c, p) <= 0 && Orientation(c, a, p) <= 0;
        }

        private static bool SegmentsTouch(V2 a, V2 b, V2 c, V2 d)
        {
            int abC = Orientation(a, b, c), abD = Orientation(a, b, d);
            int cdA = Orientation(c, d, a), cdB = Orientation(c, d, b);
            if (abC * abD < 0 && cdA * cdB < 0) return true;
            return (abC == 0 && InBounds(c, a, b)) || (abD == 0 && InBounds(d, a, b))
                || (cdA == 0 && InBounds(a, c, d)) || (cdB == 0 && InBounds(b, c, d));
        }

        private static int Orientation(V2 a, V2 b, V2 c)
        {
            double cross = Cross(b - a, c - a);
            double tolerance = ContactTolerance * Math.Sqrt((b - a).LengthSquared);
            return cross > tolerance ? 1 : cross < -tolerance ? -1 : 0;
        }

        private static bool InBounds(V2 p, V2 a, V2 b)
        {
            return p.X >= Math.Min(a.X, b.X) - ContactTolerance && p.X <= Math.Max(a.X, b.X) + ContactTolerance
                && p.Z >= Math.Min(a.Z, b.Z) - ContactTolerance && p.Z <= Math.Max(a.Z, b.Z) + ContactTolerance;
        }

        private static V2 LeftNormal(V2 v) { return new V2(-v.Z, v.X); }
        private static double Dot(V2 a, V2 b) { return a.X * b.X + a.Z * b.Z; }
        private static double Cross(V2 a, V2 b) { return a.X * b.Z - a.Z * b.X; }
        private static double UpArea(V2 a, V2 b, V2 c) { return -Cross(b - a, c - a); }
        private static ArgumentException Invalid(string message) { return new ArgumentException(message, "data"); }

        private sealed class Strip
        {
            public readonly V2[] Points;
            public readonly double MinX, MaxX, MinZ, MaxZ;
            public Strip(V2 a, V2 b, V2 c, V2 d)
            {
                Points = new[] { a, b, c, d };
                MinX = Math.Min(Math.Min(a.X, b.X), Math.Min(c.X, d.X));
                MaxX = Math.Max(Math.Max(a.X, b.X), Math.Max(c.X, d.X));
                MinZ = Math.Min(Math.Min(a.Z, b.Z), Math.Min(c.Z, d.Z));
                MaxZ = Math.Max(Math.Max(a.Z, b.Z), Math.Max(c.Z, d.Z));
            }
        }

        internal struct V2
        {
            public readonly double X, Z;
            public V2(double x, double z) { X = x; Z = z; }
            public double LengthSquared { get { return X * X + Z * Z; } }
            public static V2 operator +(V2 a, V2 b) { return new V2(a.X + b.X, a.Z + b.Z); }
            public static V2 operator -(V2 a, V2 b) { return new V2(a.X - b.X, a.Z - b.Z); }
            public static V2 operator *(V2 a, double scale) { return new V2(a.X * scale, a.Z * scale); }
            public static V2 operator /(V2 a, double scale) { return new V2(a.X / scale, a.Z / scale); }
        }
    }
}
